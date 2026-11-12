using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

/// <summary>
/// Recovers the alpha (and a colour term) a forward pixel shader writes, as an algebraic expression in material parameter names,
/// texture samples, interpolants and engine globals. Pipeline: material graph -> metadata record (tag 1 forward pass) -> pixel shader
/// key -> DXBC from shaderdx12_0.cache -> dxc -dumpbin (LLVM IR text) -> small IR parser -> symbolic backward trace with constant folding.
/// Commands: shader-alpha, shader-alpha-sweep, shader-alpha-verify. Temporary files live in the scratchpad, never in the repo.
/// </summary>
static partial class ShaderAlphaProbe
{

	sealed class OutInfo { public string Name = ""; public ExprNode[] W = new ExprNode[4]; public bool[] Has = new bool[4]; public int MultiStores; public int Row; }

	sealed class Analysis
	{
		public string Graph = "", Why = "", Mode = "";
		public uint Tag; public ulong PsKey;
		public IrFunction Fn = null!; public Tracer Tr = null!; public SlotNamer Nm = null!;
		public List<OutInfo> Outs = new();
		public string Error = "";
		public OutInfo? Primary;
		public List<(string Name, byte Slot)> List2 = new();
	}

	static Analysis Analyze( ShaderMetaProbe.Cache c, List<ShaderMetaProbe.Rec> recs, MaterialGraphInfo gi, uint? tag )
	{
		var a = new Analysis { Graph = gi.Path, Mode = gi.Mode };
		var rec = PickRecord( recs, tag, out a.Why );
		if ( rec is null ) { a.Error = "no forward record (" + a.Why + ")"; return a; }
		a.Tag = rec.Tag; a.PsKey = rec.Keys[1]; a.List2 = rec.List2;
		string text;
		try { text = DisassemblePs( c, rec.Keys[1] ); } catch ( Exception ex ) { a.Error = ex.Message; return a; }
		a.Fn = ParseIr( text );
		a.Tr = new Tracer( a.Fn );
		var nm = new SlotNamer();
		foreach ( var (name, slot) in rec.List2 ) { if ( gi.TexParams.Contains( name ) ) nm.TexNames[slot] = name; else nm.RowNames[slot] = name; }
		foreach ( var ins in a.Fn.All.Where( i => i.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) )
		{
			var h = HandleOf( a.Fn, ins.A[1] );
			if ( h != nm.MaterialCb || !int.TryParse( ins.A[2], out var row ) ) continue;
			foreach ( var ev in a.Fn.All.Where( e => e.Op == "extractvalue" && e.A[0] == "%" + ins.Id ) ) nm.RowComps[row] = nm.RowComps.GetValueOrDefault( row ) | 1 << ev.Idx;
		}
		a.Nm = nm;
		// outputs
		var stores = a.Fn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).ToList();
		foreach ( var g in stores.GroupBy( s => int.Parse( s.A[1] ) ).OrderBy( g => g.Key ) )
		{
			var o = new OutInfo { Row = g.Key, Name = g.Key < a.Fn.Out.Count ? $"{a.Fn.Out[g.Key].Name}{a.Fn.Out[g.Key].Index}" : "out" + g.Key };
			foreach ( var cg in g.GroupBy( s => int.Parse( s.A[3] ) ) )
			{
				var last = cg.Last();
				o.MultiStores += cg.Count() - 1;
				o.W[cg.Key] = a.Tr.Opnd( last.A[4], last.AT[4] ); o.Has[cg.Key] = true;
			}
			a.Outs.Add( o );
		}
		a.Primary = a.Outs.FirstOrDefault( o => o.Has[3] && o.W[3].K != "c" && o.Name.StartsWith( "SV_Target" ) ) ?? a.Outs.FirstOrDefault( o => o.Name.StartsWith( "SV_Target" ) );
		return a;
	}

	// Leaf identity strings used to compare the expression with plain graph reachability on the IR
	static string LeafKey( ExprNode n ) => n.K switch
	{
		"cb" => $"cb{n.Cls}[{n.R}]",
		"in" => $"in{n.R}",
		"tex" => $"t{n.Cls}",
		_ => "",
	};

	static HashSet<string> IrReach( IrFunction f, int rootId )
	{
		var res = new HashSet<string>(); var seen = new HashSet<int>(); var st = new Stack<int>(); st.Push( rootId );
		while ( st.Count > 0 )
		{
			var id = st.Pop();
			if ( !seen.Add( id ) || !f.ById.TryGetValue( id, out var ins ) ) continue;
			if ( ins.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) { res.Add( $"cb{HandleOf( f, ins.A[1] )}[{( int.TryParse( ins.A[2], out var r ) ? r : -1 )}]" ); continue; }
			if ( ins.Callee.StartsWith( "dx.op.loadInput" ) ) { res.Add( "in" + ins.A[1] ); continue; }
			if ( Tracer.IsTexCall( ins ) ) { res.Add( "t" + HandleOf( f, ins.A[1] ) ); foreach ( var k in Tracer.TexArgs( ins ) ) if ( IsRef( ins.A[k], out var x ) ) st.Push( x ); continue; }
			if ( ins.Callee.StartsWith( "dx.op.rawBufferLoad" ) || ins.Callee.StartsWith( "dx.op.bufferLoad" ) ) { res.Add( "t" + HandleOf( f, ins.A[1] ) + "(buf)" ); continue; }
			if ( ins.Callee.Contains( "Handle" ) ) continue;
			foreach ( var t in ins.A ) if ( IsRef( t, out var x ) ) st.Push( x );
			foreach ( var p in ins.Phi ) if ( IsRef( p.V, out var x ) ) st.Push( x );
			if ( ins.Op == "phi" )
				foreach ( var (bk, lst) in f.Blocks )
				{
					if ( !f.Succ.TryGetValue( bk, out var sc2 ) || sc2.Count != 2 ) continue;
					var seenB = new HashSet<string>(); var stB = new Stack<string>(); stB.Push( bk );
					while ( stB.Count > 0 ) { var q = stB.Pop(); if ( !seenB.Add( q ) ) continue; if ( f.Succ.TryGetValue( q, out var nx ) ) foreach ( var y in nx ) stB.Push( y ); }
					if ( !seenB.Contains( ins.Blk ) ) continue;
					var mm = Regex.Match( lst[^1].Raw, @"^br i1 (%\d+)," );
					if ( mm.Success && IsRef( mm.Groups[1].Value, out var cx ) ) st.Push( cx );
				}
		}
		return res;
	}

	static string Describe( ExprNode n, SlotNamer nm ) => n.K switch { "cb" => nm.Leaf( n ), "tex" => nm.Tex( n ).Split( '[', '.' )[0], "in" => nm.Leaf( n ).Replace( "in.", "" ).Split( '.' )[0], _ => "" };

	// One-line (or multi-line with definitions) rendering of a set of root nodes
	static string Render( SlotNamer nm, ExprNode root, int limit, bool oneLine, out List<(string, string)> defs )
	{
		var pr = new ExprPrinter( nm, limit );
		pr.Plan( new[] { root } );
		defs = pr.Defs.Select( d => ( d.Name, pr.Define( d.Name ) ) ).ToList();
		return pr.Root( root );
	}

	static string Summary( Analysis a, IEnumerable<ExprNode> roots )
	{
		var leaves = Walk( roots ).Where( n => n.K is "cb" or "tex" or "in" or "leaf" ).ToList();
		var pars = leaves.Where( n => n.K == "cb" && n.Cls == a.Nm.MaterialCb ).Select( n => a.Nm.Leaf( n ) ).Distinct().OrderBy( x => x ).ToList();
		var tex = leaves.Where( n => n.K == "tex" ).Select( n => a.Nm.Tex( n ).Split( '.' )[0] ).Distinct().OrderBy( x => x ).ToList();
		var glob = leaves.Where( n => n.K == "cb" && n.Cls != a.Nm.MaterialCb ).Select( n => a.Nm.Leaf( n ) ).Distinct().OrderBy( x => x ).ToList();
		var inp = leaves.Where( n => n.K == "in" ).Select( n => a.Nm.Leaf( n ) ).Distinct().OrderBy( x => x ).ToList();
		var lp = leaves.Where( n => n.K == "leaf" ).Select( n => a.Nm.Leaf( n ) ).Distinct().ToList();
		return $"params[{string.Join( ",", pars )}] tex[{string.Join( ",", tex )}] globals[{string.Join( ",", glob )}] inputs[{string.Join( ",", inp )}]" + ( lp.Count > 0 ? $" other[{string.Join( ",", lp )}]" : "" );
	}

	static string Describe( Analysis a, OutInfo o, int comp, int limit, bool oneLine )
	{
		var n = o.W[comp];
		var s = Render( a.Nm, n, limit, oneLine, out var defs );
		if ( defs.Count == 0 ) return s;
		return s + ( oneLine ? "   where " + string.Join( "; ", defs.Select( d => d.Item1 + " = " + d.Item2 ) ) : "\n" + string.Join( "\n", defs.Select( d => "      " + d.Item1 + " = " + d.Item2 ) ) );
	}

	static string Colour( Analysis a, OutInfo o, int limit, bool oneLine )
	{
		if ( !( o.Has[0] && o.Has[1] && o.Has[2] ) ) return "(rgb not written)";
		var roots = new[] { o.W[0], o.W[1], o.W[2] };
		long sz = Walk( roots ).Count();
		if ( roots[0] == roots[1] && roots[1] == roots[2] ) { var s = Describe( a, o, 0, limit, oneLine ); return "grey: " + ( sz > 400 ? "("+ sz + " distinct nodes) " + Summary( a, roots ) : s ); }
		if ( sz > 600 ) return $"(large: {sz} distinct nodes) " + Summary( a, roots );
		return string.Join( oneLine ? " ; " : "\n", Enumerable.Range( 0, 3 ).Select( k => "rgb"[k] + " = " + Describe( a, o, k, limit, oneLine ) ) );
	}

	// Tw3.Tool shader-alpha <graph path substring> [tagHex]
	public static int Run( string sub, string? tagHex ) => WithStack( () =>
	{
		var c = LoadCache();
		var graphs = c.Recs.Where( r => r.Path.Contains( sub, StringComparison.OrdinalIgnoreCase ) ).GroupBy( r => r.Path ).ToList();
		if ( graphs.Count == 0 ) { Console.WriteLine( "no graph matches " + sub ); return 1; }
		var g = graphs.FirstOrDefault( x => x.Key.Equals( sub, StringComparison.OrdinalIgnoreCase ) ) ?? graphs[0];
		if ( graphs.Count > 1 ) Console.WriteLine( $"{graphs.Count} graphs match; using {g.Key}. Others: {string.Join( ", ", graphs.Skip( 1 ).Take( 6 ).Select( x => x.Key ) )}" );
		using var index = BundleIndex.Open( Bundles );
		var gi = ReadGraph( index, g.Key );
		var a = Analyze( c, g.ToList(), gi, tagHex is null ? null : Convert.ToUInt32( tagHex, 16 ) );
		Print( a, false );
		return a.Error == "" ? 0 : 1;
	} );

	static void Print( Analysis a, bool oneLine )
	{
		Console.WriteLine( $"graph {a.Graph}  blendMode {a.Mode}" );
		Console.WriteLine( $"  selection: {a.Why}" );
		if ( a.Error != "" ) { Console.WriteLine( "  ERROR " + a.Error ); return; }
		Console.WriteLine( $"  tag 0x{a.Tag:X} pixel shader {Hex( a.PsKey )}; targets: {string.Join( ", ", a.Outs.Select( o => o.Name + "(" + string.Concat( Enumerable.Range( 0, 4 ).Where( k => o.Has[k] ).Select( k => "xyzw"[k] ) ) + ")" ) )}" );
		Console.WriteLine( "  pixel parameters: " + string.Join( ", ", a.List2.Select( l => a.Nm.TexNames.GetValueOrDefault( l.Slot ) == l.Name ? "tex t" + l.Slot + " " + l.Name : "cb4[" + l.Slot + "] " + l.Name ) ) );
		foreach ( var o in a.Outs )
		{
			Console.WriteLine( $"  {o.Name}{( o == a.Primary ? "   <- primary alpha target" : "" )}" );
			for ( int k = 3; k >= 0; k-- ) if ( o.Has[k] && ( k == 3 || o == a.Primary ) )
				{
					if ( k < 3 ) { Console.WriteLine( "    colour: " + Colour( a, o, 60, false ).Replace( "\n", "\n    " ) ); break; }
					Console.WriteLine( $"    alpha = {Describe( a, o, 3, 60, false )}" );
					if ( o.MultiStores > 0 ) Console.WriteLine( $"    note: {o.MultiStores} repeated stores to this target, the last one in program order is shown" );
					if ( o.W[3].K != "c" ) Console.WriteLine( "    deps: " + Summary( a, new[] { o.W[3] } ) );
					if ( o != a.Primary ) break;
				}
		}
		if ( a.Tr.UsedMemory ) Console.WriteLine( "  note: shader uses instructions the tracer treats as opaque leaves (memory/other)" );
	}

	static string OneLine( string s, int max ) { s = s.Replace( "\r", "" ).Replace( "\n", " " ); return s.Length > max ? s[..max] + " ...[+" + ( s.Length - max ) + " chars]" : s; }

	// Tw3.Tool shader-alpha-sweep: all blended graphs used by at least one mesh; report in the scratchpad
	public static int Sweep() => WithStack( () =>
	{
		var sw = Stopwatch.StartNew();
		var c = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var graphs = BlendedGraphs( index );
		Console.WriteLine( $"{graphs.Count} blended graphs ({graphs.Values.Count( g => g.Mode == "RBM_AlphaBlend" )} alpha, {graphs.Values.Count( g => g.Mode == "RBM_Addtive" )} additive); {sw.Elapsed.TotalSeconds:F0}s" );
		var counts = GraphMeshCounts( index, graphs );
		Console.WriteLine( $"{counts.Count} of them are imported by at least one mesh; {sw.Elapsed.TotalSeconds:F0}s" );
		var byPath = c.Recs.GroupBy( r => BundleIndex.NormalizePath( r.Path ).ToLowerInvariant() ).ToDictionary( g => g.Key, g => g.ToList() );
		var lines = new List<(int Meshes, string Line)>();
		var detail = new StringBuilder();
		int ok = 0, fail = 0;
		foreach ( var (path, (meshes, mode)) in counts.OrderByDescending( kv => kv.Value.Meshes ) )
		{
			var key = path.ToLowerInvariant();
			string line;
			if ( !byPath.TryGetValue( key, out var recs ) ) { lines.Add( (meshes, $"{path}\t{meshes}\t{mode}\tNO SHADER RECORDS" ) ); fail++; continue; }
			try
			{
				var a = Analyze( c, recs, graphs[path], null );
				{ var old = Console.Out; var w2 = new StringWriter(); Console.SetOut( w2 ); try { Print( a, false ); } finally { Console.SetOut( old ); } detail.AppendLine( $"=== {meshes} meshes ===" ); detail.Append( w2 ); }
				if ( a.Error != "" || a.Primary is null ) { line = $"{path}\t{meshes}\t{mode}\tERROR {a.Error}"; fail++; }
				else
				{
					var o = a.Primary;
					string alpha = o.Has[3] ? OneLine( Describe( a, o, 3, 40, true ), 700 ) : "(no alpha written)";
					string col = OneLine( Colour( a, o, 40, true ), 1500 );
					string others = string.Join( " | ", a.Outs.Where( x => x != o ).Select( x => x.Name + ".w=" + ( x.Has[3] ? OneLine( Describe( a, x, 3, 40, true ), 160 ) : "-" ) ) );
					var deps = o.Has[3] ? Summary( a, new[] { o.W[3] } ) : "";
					line = $"{path}\t{meshes}\t{mode}\ttag 0x{a.Tag:X}\t{o.Name}.w = {alpha}\tcolour: {col}\talphaDeps: {deps}" + ( others.Length > 0 ? $"\tother targets: {others}" : "" );
					ok++;
				}
			}
			catch ( Exception ex ) { line = $"{path}\t{meshes}\t{mode}\tEXCEPTION {ex.GetType().Name}: {ex.Message}"; fail++; }
			lines.Add( (meshes, line) );
		}
		var outPath = Path.Combine( Scratch, "alpha_sweep.txt" );
		File.WriteAllLines( outPath, new[] { "graph\tmeshes\tmode\ttag\talpha expression\tcolour term\talpha deps\t[other targets]" }.Concat( lines.OrderByDescending( l => l.Meshes ).Select( l => l.Line ) ) );
		File.WriteAllText( Path.Combine( Scratch, "alpha_sweep_full.txt" ), detail.ToString() );
		Console.WriteLine( $"{ok} analysed, {fail} failed; report: {outPath}; {sw.Elapsed.TotalSeconds:F0}s" );
		return 0;
	} );

	// Tw3.Tool shader-alpha-verify <graph substring>...: interpreter vs simplified expression on 6 pseudo-random inputs, plus dependency cross-check
	public static int Verify( string[] subs ) => WithStack( () =>
	{
		var c = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		int bad = 0;
		foreach ( var sub in subs )
		{
			var g = c.Recs.Where( r => r.Path.Contains( sub, StringComparison.OrdinalIgnoreCase ) ).GroupBy( r => r.Path ).FirstOrDefault();
			if ( g is null ) { Console.WriteLine( sub + ": no graph" ); bad++; continue; }
			var a = Analyze( c, g.ToList(), ReadGraph( index, g.Key ), null );
			if ( a.Error != "" || a.Primary is null ) { Console.WriteLine( $"{g.Key}: {a.Error}" ); bad++; continue; }
			Console.WriteLine( $"{g.Key}: tag 0x{a.Tag:X} ps {Hex( a.PsKey )} {a.Fn.All.Count} instructions, {a.Fn.Blocks.Count} blocks, {a.Fn.All.Count( i => i.Op == "phi" )} phis" );
			{
				// every traced SSA value (not only the outputs): DAG value vs the interpreter's value of that instruction
				double worstAll = 0; long compared = 0, bigNodes = 0; int runsOk = 0;
				for ( int seed = 11; seed <= 16; seed++ )
				{
					var env = new InterpEnv { Seed = seed };
					var rr = Interpret( a.Fn, env, a.Tr );
					if ( rr.Aborted != "" ) continue;
					runsOk++;
					var ev = new DagEvaluator( env, rr );
					foreach ( var (ssa, node) in a.Tr.Memo.ToList() )
					{
						if ( node.K == "leaf" || !rr.Vals.TryGetValue( ssa, out var tv ) || tv.Length != 1 ) continue;
						var got = ev.Eval( node ); var truth = tv[0];
						if ( double.IsNaN( truth ) || double.IsNaN( got ) || double.IsInfinity( truth ) || double.IsInfinity( got ) ) continue;
						compared++; if ( Math.Abs( truth ) > 1e-3 ) bigNodes++;
						worstAll = Math.Max( worstAll, Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) ) );
					}
				}
				Console.WriteLine( $"  all traced values: {compared} comparisons over {runsOk} interpreter runs ({bigNodes} with |value| > 1e-3), max rel err {worstAll:E2}" );
				if ( worstAll > 1e-3 ) bad++;
			}
			foreach ( var o in a.Outs )
				for ( int k = 0; k < 4; k++ )
				{
					if ( !o.Has[k] ) continue;
					double worst = 0; int runs = 0, skipped = 0; string note = ""; int nans = 0; string vals = "";
					for ( int seed = 1; seed <= 6; seed++ )
					{
						var env = new InterpEnv { Seed = seed };
						var rr = Interpret( a.Fn, env, a.Tr );
						if ( rr.Aborted != "" ) { skipped++; note = rr.Aborted; continue; }
						// the interpreter's stored output for (row, comp)
						int row = o.Row;
						double truth = rr.Outputs[( row, k )];
						double got = new DagEvaluator( env, rr ).Eval( o.W[k] );
						double err = double.IsNaN( truth ) && double.IsNaN( got ) || truth == got ? 0 : Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) );
						if ( double.IsNaN( err ) ) err = 1e9;
						worst = Math.Max( worst, err ); runs++; if ( double.IsNaN( truth ) ) nans++; vals += ( vals.Length > 0 ? "," : "" ) + Num( truth );
					}
					string dep = "";
					if ( k == 3 && o.W[3].K != "c" )
					{
						var last = a.Fn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) && int.Parse( i.A[1] ) == o.Row && int.Parse( i.A[3] ) == 3 ).Last();
						IsRef( last.A[4], out var rid );
						var ir = IrReach( a.Fn, rid );
						var ex = Walk( new[] { o.W[3] } ).Select( LeafKey ).Where( s => s.Length > 0 ).ToHashSet();
						var loopLeaves = Walk( new[] { o.W[3] } ).Count( n => n.K == "leaf" );
						bool subset = ex.IsSubsetOf( ir );
						dep = $" deps: expr {ex.Count} leaves, reachability {ir.Count}, expr subset of reach {subset}, reach-not-in-expr [{string.Join( ",", ir.Except( ex ).OrderBy( x => x ) )}] expr-not-in-reach [{string.Join( ",", ex.Except( ir ).OrderBy( x => x ) )}]" + ( loopLeaves > 0 ? $" ({loopLeaves} opaque leaves)" : "" );
						if ( !subset ) bad++;
					}
					Console.WriteLine( $"  {o.Name}.{"xyzw"[k]}: {runs} runs max rel err {worst:E2} (NaN results {nans}; interpreter values {vals}){( skipped > 0 ? $" ({skipped} interpreter runs aborted: {note})" : "" )}{dep}" );
					if ( worst > 1e-3 ) bad++;
				}
		}
		Console.WriteLine( bad == 0 ? "VERIFY OK" : $"VERIFY: {bad} problem(s)" );
		return bad == 0 ? 0 : 1;
	} );

	// Tw3.Tool shader-dump <graph path or substring> <tagHex> <ps|vs> [maxNodes] [inline limit]
	// Every output element and component of one stage of one technique as an expression (parameter names from the metadata lists).
	// Outputs larger than maxNodes distinct nodes are summarised by their leaves only.
	public static int Dump( string sub, string tagHex, string stage, int maxNodes, int limit, int trip = 0 ) => WithStack( () =>
	{
		var c = LoadCache();
		var graphs = c.Recs.Where( r => r.Path.Contains( sub, StringComparison.OrdinalIgnoreCase ) ).GroupBy( r => r.Path ).ToList();
		if ( graphs.Count == 0 ) { Console.WriteLine( "no graph matches " + sub ); return 1; }
		var g = graphs.FirstOrDefault( x => x.Key.Equals( sub, StringComparison.OrdinalIgnoreCase ) ) ?? graphs[0];
		int keyIndex = stage switch { "vs" => 0, "ps" => 1, "gs" => 2, "hs" => 3, "ds" => 4, _ => 1 };
		bool vs = stage != "ps";
		uint tag = Convert.ToUInt32( tagHex, 16 );
		var rec = g.Where( r => r.Tag == tag && r.Keys[keyIndex] != 0 ).OrderBy( r => r.Offset ).FirstOrDefault();
		if ( rec is null ) { Console.WriteLine( $"{g.Key}: no record with tag 0x{tag:X} and a {stage} shader; tags: " + string.Join( ",", g.Select( r => "0x" + r.Tag.ToString( "X" ) ) ) ); return 1; }
		ulong key = rec.Keys[keyIndex];
		using var index = BundleIndex.Open( Bundles );
		var gi = ReadGraph( index, g.Key );
		var text = DisassemblePs( c, key );
		var f = ParseIr( text, stage + "_main" );
		var tr = new Tracer( f ) { ModelMemory = true };
		if ( trip > 0 ) tr.SetupLoop( trip );
		var nm = new SlotNamer();
		foreach ( var (name, slot) in vs ? rec.List1 : rec.List2 ) { if ( gi.TexParams.Contains( name ) ) nm.TexNames[slot] = name; else nm.RowNames[slot] = name; }
		foreach ( var ins in f.All.Where( i => i.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) )
		{
			var h = HandleOf( f, ins.A[1] );
			if ( h != nm.MaterialCb || !int.TryParse( ins.A[2], out var row ) ) continue;
			foreach ( var ev in f.All.Where( e => e.Op == "extractvalue" && e.A[0] == "%" + ins.Id ) ) nm.RowComps[row] = nm.RowComps.GetValueOrDefault( row ) | 1 << ev.Idx;
		}
		var a = new Analysis { Graph = g.Key, Fn = f, Tr = tr, Nm = nm };
		Console.WriteLine( $"graph {g.Key} blendMode {gi.Mode} tag 0x{tag:X} {stage} shader {Hex( key )} ({f.All.Count} instructions)" );
		Console.WriteLine( "  parameters: " + string.Join( ", ", ( vs ? rec.List1 : rec.List2 ).Select( l => nm.TexNames.GetValueOrDefault( l.Slot ) == l.Name ? "tex t" + l.Slot + " " + l.Name : "cb4[" + l.Slot + "] " + l.Name ) ) );
		Console.WriteLine( "  input elements: " + string.Join( ", ", f.In.Select( ( n, i ) => i + ":" + n ) ) );
		var stores = f.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).ToList();
		foreach ( var grp in stores.GroupBy( s => int.Parse( s.A[1] ) ).OrderBy( x => x.Key ) )
		{
			string oname = grp.Key < f.Out.Count ? $"{f.Out[grp.Key].Name}{f.Out[grp.Key].Index}" : "out" + grp.Key;
			Console.WriteLine( $"  output row {grp.Key} {oname}" );
			foreach ( var cg in grp.GroupBy( s => int.Parse( s.A[3] ) ).OrderBy( x => x.Key ) )
			{
				var last = cg.Last();
				var node = tr.Opnd( last.A[4], last.AT[4] );
				var o = new OutInfo { Name = oname, Row = grp.Key };
				o.W[cg.Key] = node; o.Has[cg.Key] = true;
				long size = Walk( new[] { node } ).Count();
				string head = $"    .{"xyzw"[cg.Key]} ({size} nodes) = ";
				if ( size > maxNodes ) Console.WriteLine( head + "(too large) " + Summary( a, new[] { node } ) );
				else Console.WriteLine( head + Describe( a, o, cg.Key, limit, false ) );
			}
		}
		if ( Environment.GetEnvironmentVariable( "TW3_DUMP_VERIFY" ) == "1" && trip == 0 )
		{
			// the expressions printed above against the IR interpreter on six pseudo-random inputs (same check as shader-alpha-verify)
			double worst = 0; int runs = 0, compared = 0;
			foreach ( var grp in stores.GroupBy( x => int.Parse( x.A[1] ) ) )
				foreach ( var cg in grp.GroupBy( x => int.Parse( x.A[3] ) ) )
				{
					var last = cg.Last(); var node = tr.Opnd( last.A[4], last.AT[4] );
					for ( int seed = 1; seed <= 6; seed++ )
					{
						var env = new InterpEnv { Seed = seed };
						InterpResult rr;
						try { rr = Interpret( f, env, tr ); } catch ( Exception ex ) { Console.WriteLine( "  verify: interpreter failed: " + ex.Message ); goto done; }
						if ( rr.Aborted != "" ) continue;
						double truth = rr.Outputs[( grp.Key, cg.Key )], got;
						try { got = new DagEvaluator( env, rr ).Eval( node ); } catch ( Exception ex ) { Console.WriteLine( "  verify: expression evaluation failed: " + ex.Message ); goto done; }
						double err = double.IsNaN( truth ) && double.IsNaN( got ) || truth == got ? 0 : Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) );
						if ( double.IsNaN( err ) ) err = 1e9;
						worst = Math.Max( worst, err ); compared++; if ( seed == 1 ) runs++;
					}
				}
			done:
			Console.WriteLine( $"  verify: {runs} output components, {compared} comparisons against the IR interpreter, max rel err {worst:E2}" );
		}
		foreach ( var d in f.All.Where( i => i.Callee.StartsWith( "dx.op.discard" ) ) )
		{
			var node = tr.Opnd( d.A[1], d.AT[1] );
			var o = new OutInfo { Name = "discard", Row = -1 };
			o.W[0] = node; o.Has[0] = true;
			Console.WriteLine( "  discard when " + Describe( a, o, 0, limit, false ) );
		}
		if ( tr.UsedMemory ) Console.WriteLine( "  note: opaque leaves present" );
		return 0;
	} );

	// Tw3.Tool shader-mask-sweep [tagHex, default 4023]: for every graph with a pixel shader at that tag, the discard conditions of the shader
	// (the alpha test of masked materials), grouped by identical expression. The dither / fade / clip-sphere discards are listed too.
	public static int MaskSweep( string tagHex ) => WithStack( () =>
	{
		var c = LoadCache();
		uint tag = Convert.ToUInt32( tagHex, 16 );
		using var index = BundleIndex.Open( Bundles );
		var groups = new Dictionary<string, List<string>>();
		var table = new List<string>();
		int n = 0, fail = 0;
		foreach ( var g in c.Recs.GroupBy( r => r.Path ) )
		{
			var rec = g.Where( r => r.Tag == tag && r.Keys[1] != 0 ).OrderBy( r => r.Offset ).FirstOrDefault();
			if ( rec is null ) continue;
			n++;
			try
			{
				var gi = ReadGraph( index, g.Key );
				var f = ParseIr( DisassemblePs( c, rec.Keys[1] ) );
				var tr = new Tracer( f );
				var nm = new SlotNamer();
				foreach ( var (name, slot) in rec.List2 ) { if ( gi.TexParams.Contains( name ) ) nm.TexNames[slot] = name; else nm.RowNames[slot] = name; }
				foreach ( var ins in f.All.Where( i => i.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) )
				{
					var h = HandleOf( f, ins.A[1] );
					if ( h != nm.MaterialCb || !int.TryParse( ins.A[2], out var row ) ) continue;
					foreach ( var ev in f.All.Where( e => e.Op == "extractvalue" && e.A[0] == "%" + ins.Id ) ) nm.RowComps[row] = nm.RowComps.GetValueOrDefault( row ) | 1 << ev.Idx;
				}
				var a = new Analysis { Graph = g.Key, Fn = f, Tr = tr, Nm = nm };
				var parts = new List<string>();
				foreach ( var d in f.All.Where( i => i.Callee.StartsWith( "dx.op.discard" ) ) )
				{
					var o = new OutInfo(); o.W[0] = tr.Opnd( d.A[1], d.AT[1] ); o.Has[0] = true;
					parts.Add( OneLine( Describe( a, o, 0, 60, true ), 300 ) );
				}
				var key = string.Join( " || ", parts );
				var own = parts.Where( x => !x.Contains( "global_tex(t18)" ) && !x.Contains( "global_tex(t12)" ) && !x.Contains( "in.TEXCOORD0.x * in.TEXCOORD0.x" ) && !x.Contains( "in.TEXCOORD0.y * in.TEXCOORD0.y" ) ).ToList();
				table.Add( $"{g.Key}	{( own.Count == 0 ? "-" : string.Join( " || ", own ) )}" );
				if ( !groups.TryGetValue( key, out var l ) ) groups[key] = l = new();
				l.Add( g.Key );
			}
			catch ( Exception ex ) { fail++; Console.WriteLine( $"{g.Key}: {ex.Message}" ); }
		}
		File.WriteAllLines( Path.Combine( Scratch, "mask_table.tsv" ), table.OrderBy( x => x ) );
		Console.WriteLine( $"{n} graphs with a pixel shader at tag 0x{tag:X}, {fail} failed, {groups.Count} distinct discard sets" );
		foreach ( var (k, l) in groups.OrderByDescending( x => x.Value.Count ) )
			Console.WriteLine( $"{l.Count} graphs: {k}" + Environment.NewLine + $"      e.g. {string.Join( ", ", l.Take( 4 ) )}" );
		return 0;
	} );
}
