using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;

/// <summary>
/// Numeric acceptance gate of the shader generator: an .expr.json expression is evaluated by <see cref="GenEval"/> and compared with the game's IR
/// interpreter (Interpreter.Interpret) over the regime of TW3_DUMP_VERIFY=1 (every output component x six seeded input vectors, error
/// |a - b| / ( 1e-3 + |a| ), PASS when the worst is at most 1e-5). The interpreter and tracer are the internal modules Interpreter and Tracer.
/// Commands: shader-gen-verify, shader-gen-verify-all, shader-gen-export (details in docs\SHADERGEN_VERIFY.md).
/// </summary>
static class GenVerify
{
	internal const double Tolerance = 1e-5;
	internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
	internal static readonly BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

	static string Bundles => ShaderEnv.Bundles;

	static T OnBigStack<T>( Func<T> f )
	{
		T res = default!; Exception? ex = null;
		var th = new Thread( () => { try { res = f(); } catch ( Exception e ) { ex = e; } }, 768 * 1024 * 1024 );
		th.Start(); th.Join();
		if ( ex is not null ) throw new InvalidOperationException( ex.Message, ex );
		return res;
	}

	/// <summary>One pixel shader prepared like shader-dump: IR, tracer with memory modelling, parameter names and the output expressions.</summary>
	sealed class Shader
	{
		public string Graph = "";
		public uint Tag;
		public IrFunction Fn = null!;
		public Tracer Tracer = null!;
		public Dictionary<int, string> RowNames = new(), TexNames = new();
		public int MaterialCb = 4;
		public List<string> In = new();
		public List<string> OutNames = new();                                  // by output row
		public SortedDictionary<(int Row, int Comp), ExprNode> Roots = new();    // traced N nodes of the stored components
	}

	static Shader Prepare( ShaderMetaProbe.Cache cache, BundleIndex index, string graphSub, uint tag )
	{
		var g = cache.Recs.Where( r => r.Path.Contains( graphSub, StringComparison.OrdinalIgnoreCase ) ).GroupBy( r => r.Path ).ToList();
		if ( g.Count == 0 ) throw new InvalidDataException( "no graph matches " + graphSub );
		var grp = g.FirstOrDefault( x => x.Key.Equals( graphSub, StringComparison.OrdinalIgnoreCase ) ) ?? g[0];
		var rec = grp.Where( r => r.Tag == tag && r.Keys[1] != 0 ).OrderBy( r => r.Offset ).FirstOrDefault()
			?? throw new InvalidDataException( $"{grp.Key}: no record with tag 0x{tag:X} and a pixel shader" );
		var texParams = ReadGraph( index, grp.Key ).TexParams;
		var fn = ParseIr( DisassemblePs( cache, rec.Keys[1] ), "ps_main" );
		var tr = new Tracer( fn );
		// TW3_GEN_MODEL_MEMORY=0 selects the regime of shader-alpha-verify (no constant-array / local-array modelling); default is the shader-dump regime
		tr.ModelMemory = Environment.GetEnvironmentVariable( "TW3_GEN_MODEL_MEMORY" ) != "0";
		var sh = new Shader { Graph = grp.Key, Tag = tag, Fn = fn, Tracer = tr };
		foreach ( var (name, slot) in rec.List2 ) { if ( texParams.Contains( name ) ) sh.TexNames[slot] = name; else sh.RowNames[slot] = name; }
		sh.In = fn.In.ToList();
		foreach ( var o in fn.Out ) sh.OutNames.Add( o.Name + o.Index );
		foreach ( var ins in Stores( sh ).GroupBy( s => ( Row: int.Parse( Operands( s )[1] ), Comp: int.Parse( Operands( s )[3] ) ) ) )
		{
			var last = ins.Last();
			sh.Roots[ins.Key] = tr.Opnd( Operands( last )[4], last.AT[4] );
		}
		return sh;
	}

	static List<string> Operands( IrInstruction ins ) => ins.A;
	static IEnumerable<IrInstruction> AllIns( Shader sh ) => sh.Fn.All;
	static IEnumerable<IrInstruction> Stores( Shader sh ) => AllIns( sh ).Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) );

	// ====================================================================================================== exporter (tracer tree -> expr.json)

	static string Sanitize( string s ) => Regex.Replace( s, "[^A-Za-z0-9]", "_" );

	internal static readonly Dictionary<(int Cls, int Row), string> GlobalNames = new()
	{
		[(2, 2)] = "g_vFxTint", [(2, 0)] = "g_vFxParams", [(0, 9)] = "g_flDayNight", [(0, 0)] = "g_flTime",
	};

	/// <summary>
	/// The tracer's DAG written as the spec's expression tree. Sub-expressions used more than once are written once with an "id" and referred to
	/// as { "use": id } afterwards (sharing extension; without it some graphs expand to 1e10 tree nodes). Fails on opaque leaves.
	/// </summary>
	static string ExportOutputs( Shader sh )
	{
		var sb = new StringBuilder();
		sb.Append( "{\"graph\":" ).Append( JsonSerializer.Serialize( sh.Graph ) ).Append( ",\"tag\":" ).Append( sh.Tag ).Append( ",\"outputs\":{" );
		var parents = new Dictionary<ExprNode, int>( ReferenceEqualityComparer.Instance );
		var seen = new HashSet<ExprNode>( ReferenceEqualityComparer.Instance );
		void Count( ExprNode n )
		{
			parents[n] = parents.GetValueOrDefault( n ) + 1;
			if ( !seen.Add( n ) ) return;
			foreach ( var k in n.A ) Count( k );
		}
		foreach ( var node in sh.Roots.Values ) Count( node );
		var ids = new Dictionary<ExprNode, int>( ReferenceEqualityComparer.Instance );
		bool first = true;
		foreach ( var ( (row, comp), node ) in sh.Roots )
		{
			if ( !first ) sb.Append( ',' );
			first = false;
			var name = row < sh.OutNames.Count ? sh.OutNames[row] : "out" + row;
			sb.Append( '"' ).Append( name ).Append( '.' ).Append( "xyzw"[comp] ).Append( "\":" );
			WriteNode( sh, node, sb, parents, ids );
		}
		return sb.Append( "}}" ).ToString();
	}

	static void WriteNode( Shader sh, ExprNode n, StringBuilder sb, Dictionary<ExprNode, int> parents, Dictionary<ExprNode, int> ids )
	{
		var k = n.K;
		var kids = n.A.ToList();
		int comp = (int)n.V;
		string idp = "";
		if ( k is "op" or "tex" or "phi" && parents[n] > 1 )
		{
			if ( ids.TryGetValue( n, out var known ) ) { sb.Append( "{\"use\":" ).Append( known ).Append( '}' ); return; }
			ids[n] = ids.Count + 1;
			idp = "\"id\":" + ids[n] + ",";
		}
		switch ( k )
		{
			case "c":
			{
				var dv = n.V;
				var v = (float)dv;
				if ( n.T != 'f' && double.IsFinite( dv ) ) sb.Append( "{\"const\":" ).Append( dv.ToString( "R", Inv ) ).Append( '}' );
				else if ( float.IsNaN( v ) ) sb.Append( "{\"const\":\"nan\"}" );
				else if ( float.IsInfinity( v ) ) sb.Append( v > 0 ? "{\"const\":\"inf\"}" : "{\"const\":\"-inf\"}" );
				else sb.Append( "{\"const\":" ).Append( v.ToString( "R", Inv ) ).Append( '}' );
				return;
			}
			case "cb":
			{
				int cls = n.Cls, row = n.R;
				string name, c = "xyzw"[comp].ToString(), kind = "param";
				if ( cls == sh.MaterialCb && sh.RowNames.TryGetValue( row, out var pn ) ) name = pn;
				else if ( GlobalNames.TryGetValue( (cls, row), out var gn ) ) { name = gn; kind = "global"; }
				else { name = $"cb{cls}[{row}]"; kind = "global"; }
				sb.Append( "{\"ref\":{\"kind\":\"" ).Append( kind ).Append( "\",\"name\":" ).Append( JsonSerializer.Serialize( name ) ).Append( ",\"comp\":\"" ).Append( c ).Append( "\",\"t\":\"" ).Append( n.T ).Append( "\"}}" );
				return;
			}
			case "in":
			{
				sb.Append( "{\"ref\":{\"kind\":\"interp\",\"name\":" ).Append( JsonSerializer.Serialize( n.S ) ).Append( ",\"comp\":\"" ).Append( "xyzw"[comp] ).Append( "\",\"t\":\"" ).Append( n.T ).Append( "\"}}" );
				return;
			}
			case "tex":
			{
				int reg = n.Cls;
				var name = sh.TexNames.TryGetValue( reg, out var tn ) ? tn : "t" + reg;
				sb.Append( '{' ).Append( idp ).Append( "\"ref\":{\"kind\":\"tex\",\"name\":" ).Append( JsonSerializer.Serialize( name ) ).Append( ",\"comp\":\"" ).Append( "rgba"[comp] ).Append( "\"},\"children\":[" );
				for ( int i = 0; i < kids.Count; i++ ) { if ( i > 0 ) sb.Append( ',' ); WriteNode( sh, kids[i], sb, parents, ids ); }
				sb.Append( "]}" );
				return;
			}
			case "op":
			{
				sb.Append( '{' ).Append( idp ).Append( "\"op\":" ).Append( JsonSerializer.Serialize( n.S ) ).Append( ",\"children\":[" );
				for ( int i = 0; i < kids.Count; i++ ) { if ( i > 0 ) sb.Append( ',' ); WriteNode( sh, kids[i], sb, parents, ids ); }
				sb.Append( "]}" );
				return;
			}
		}
		if ( k == "leaf" )
		{
			sb.Append( "{\"ref\":{\"kind\":\"leaf\",\"name\":" ).Append( JsonSerializer.Serialize( n.S ) ).Append( ",\"ssa\":" ).Append( n.R ).Append( ",\"comp\":\"" ).Append( "xyzw"[Math.Min( comp, 3 )] ).Append( "\"}}" );
			return;
		}
		if ( k == "phi" )
		{
			sb.Append( '{' ).Append( idp ).Append( "\"op\":\"phi\",\"ssa\":" ).Append( n.R ).Append( ",\"blocks\":" ).Append( JsonSerializer.Serialize( ( n.S ).Split( ',' ) ) ).Append( ",\"children\":[" );
			for ( int i = 0; i < kids.Count; i++ ) { if ( i > 0 ) sb.Append( ',' ); WriteNode( sh, kids[i], sb, parents, ids ); }
			sb.Append( "]}" );
			return;
		}
		throw new InvalidDataException( $"cannot export a '{k}' node ({n.S}): opaque leaf or phi" );
	}

	// ====================================================================================================== input resolution (IRefResolver over the interpreter's Env)

	sealed class EnvResolver : IRefResolver
	{
		readonly InterpEnv env;
		readonly Shader sh;
		public Dictionary<int, double[]> Vals = new();
		public Dictionary<int, string> Taken = new();
		readonly Dictionary<string, int> rows = new( StringComparer.OrdinalIgnoreCase ), texRegs = new( StringComparer.OrdinalIgnoreCase ), inputs = new( StringComparer.OrdinalIgnoreCase );
		readonly HashSet<(int, int, int)> intCb; readonly HashSet<(int, int)> intIn;

		public EnvResolver( Shader sh, InterpEnv env, HashSet<(int, int, int)> intCb, HashSet<(int, int)> intIn )
		{
			this.sh = sh; this.env = env; this.intCb = intCb; this.intIn = intIn;
			foreach ( var (slot, nm) in sh.RowNames ) { rows[nm] = slot; rows[Sanitize( nm )] = slot; }
			foreach ( var (reg, nm) in sh.TexNames ) { texRegs[nm] = reg; texRegs[Sanitize( nm )] = reg; }
			for ( int i = 0; i < sh.In.Count; i++ ) { inputs.TryAdd( sh.In[i], i ); inputs.TryAdd( Sanitize( sh.In[i] ), i ); }
		}

		static int CompIndex( string comp, int dflt )
		{
			if ( comp.Length == 0 ) return dflt;
			if ( comp.Length > 1 ) throw new InvalidDataException( $"scalar node reads the multi-component swizzle '{comp}'" );
			int i = "xyzw".IndexOf( comp[0] ); if ( i < 0 ) i = "rgba".IndexOf( comp[0] );
			return i >= 0 ? i : throw new InvalidDataException( "bad component '" + comp + "'" );
		}

		static string StripPrefix( string name )
		{
			foreach ( var p in new[] { "g_fl_", "g_v_", "g_t_" } ) if ( name.StartsWith( p, StringComparison.Ordinal ) ) return name[p.Length..];
			return name;
		}

		double Cb( int reg, int row, int comp, char hint ) => env.Cb( reg, row, comp, hint != ' ' ? hint : intCb.Contains( (reg, row, comp) ) ? 'i' : 'f' );
		public double Leaf( int ssa, int comp ) => Vals.TryGetValue( ssa, out var v ) ? v[Math.Min( comp, v.Length - 1 )] : double.NaN;
		public int PhiIndex( int ssa, string[] preds ) => Taken.TryGetValue( ssa, out var t ) ? Array.IndexOf( preds, t ) : -1;
		public double CbRow( int reg, int row, int comp ) => env.Cb( reg, row, comp, 'f' );

		public double Resolve( string kind, string name, string comp, char hint, double[] args )
		{
			switch ( kind )
			{
				case "param":
				{
					if ( !rows.TryGetValue( name, out var row ) && !rows.TryGetValue( StripPrefix( name ), out row ) )
					{
						var m = Regex.Match( name, @"^cb(\d+)\[(\d+)\]$" );
						if ( m.Success && int.Parse( m.Groups[1].Value ) == sh.MaterialCb ) row = int.Parse( m.Groups[2].Value );
						else throw new InvalidDataException( $"unknown material parameter '{name}'" );
					}
					return Cb( sh.MaterialCb, row, CompIndex( comp, 0 ), hint );
				}
				case "global":
				{
					var n = name.Replace( "global(", "" ).TrimEnd( ')' );
					var m = Regex.Match( n, @"^cb(\d+)\[(\d+)\](?:\.([xyzw]))?$" );
					int reg, row, dflt = 0;
					if ( m.Success ) { reg = int.Parse( m.Groups[1].Value ); row = int.Parse( m.Groups[2].Value ); if ( m.Groups[3].Success && comp.Length == 0 ) comp = m.Groups[3].Value; }
					else
					{
						switch ( n.ToLowerInvariant() )
						{
							case "g_vfxtint": reg = 2; row = 2; break;
							case "g_vfxparams": reg = 2; row = 0; break;
							case "g_fldaynight": reg = 0; row = 9; dflt = 3; break;
							case "g_fltime": reg = 0; row = 0; break;
							default: throw new InvalidDataException( $"unknown global '{name}'" );
						}
					}
					int c = CompIndex( comp, dflt );
					return Cb( reg, row, c, hint );
				}
				case "interp":
				{
					int row;
					var n = name.StartsWith( "in.", StringComparison.OrdinalIgnoreCase ) ? name[3..] : name;
					var m = Regex.Match( n, @"^in(\d+)$" );
					if ( inputs.TryGetValue( n, out var r1 ) ) row = r1;
					else if ( m.Success ) row = int.Parse( m.Groups[1].Value );
					else throw new InvalidDataException( $"unknown interpolant '{name}'" );
					int c = CompIndex( comp, 0 );
					return env.In( row, c, hint != ' ' ? hint : intIn.Contains( (row, c) ) ? 'i' : 'f' );
				}
				case "tex":
				{
					int reg;
					var m = Regex.Match( name.Replace( "global_tex(", "" ).TrimEnd( ')' ), @"^t(\d+)$" );
					if ( texRegs.TryGetValue( name, out var r1 ) || texRegs.TryGetValue( StripPrefix( name ), out r1 ) ) reg = r1;
					else if ( m.Success ) reg = int.Parse( m.Groups[1].Value );
					else if ( name.Contains( "depth", StringComparison.OrdinalIgnoreCase ) ) reg = 15;
					else throw new InvalidDataException( $"unknown texture '{name}'" );
					return env.Tex( reg, CompIndex( comp, 0 ), args );
				}
			}
			throw new InvalidDataException( "unknown ref kind '" + kind + "'" );
		}
	}

	/// <summary>Integer-typed constant-buffer lanes and interpolant lanes, from the IR (the injected values differ for i32 reads).</summary>
	static (HashSet<(int, int, int)>, HashSet<(int, int)>) IntLanes( Shader sh )
	{
		var cbs = new HashSet<(int, int, int)>(); var ins = new HashSet<(int, int)>();
		foreach ( var i in AllIns( sh ) )
		{
			var callee = i.Callee;
			if ( callee.StartsWith( "dx.op.loadInput" ) && callee.EndsWith( "i32" ) ) ins.Add( (int.Parse( Operands( i )[1] ), int.Parse( Operands( i )[3] )) );
			if ( callee.StartsWith( "dx.op.cbufferLoadLegacy" ) && callee.EndsWith( "i32" ) )
			{
				var h = HandleOf( sh.Fn, Operands( i )[1] );
				if ( !int.TryParse( Operands( i )[2], out var row ) ) continue;
				foreach ( var e in AllIns( sh ).Where( e => e.Op == "extractvalue" && Operands( e )[0] == "%" + i.Id ) ) cbs.Add( (h, row, e.Idx) );
			}
		}
		return (cbs, ins);
	}

	// ====================================================================================================== the gate

	sealed class Result
	{
		public string Name = "";
		public double Worst;
		public int Comparisons, Components, Leaves, Phis;
		public bool Pass;
		public List<string> Lines = new();
	}

	static Result Compare( Shader sh, Dictionary<string, GNode> outputs )
	{
		var res = new Result { Name = $"{sh.Graph} tag 0x{sh.Tag:X}" };
		var (intCb, intIn) = IntLanes( sh );
		// map expression keys to (row, comp)
		var byKey = new Dictionary<(int, int), GNode>();
		foreach ( var (key, node) in outputs )
		{
			var m = Regex.Match( key, @"^(.*)\.([xyzwrgba])$", RegexOptions.IgnoreCase );
			if ( !m.Success ) { res.Lines.Add( $"  FAIL: output key '{key}' has no .component suffix" ); res.Worst = 1e9; continue; }
			int row = sh.OutNames.FindIndex( n => n.Equals( m.Groups[1].Value, StringComparison.OrdinalIgnoreCase ) );
			if ( row < 0 && Regex.Match( m.Groups[1].Value, @"^out(\d+)$" ) is { Success: true } om ) row = int.Parse( om.Groups[1].Value );
			if ( row < 0 ) { res.Lines.Add( $"  FAIL: output '{m.Groups[1].Value}' is not an output of the shader ({string.Join( ",", sh.OutNames )})" ); res.Worst = 1e9; continue; }
			var c = m.Groups[2].Value.ToLowerInvariant()[0];
			int comp = "xyzw".IndexOf( c ); if ( comp < 0 ) comp = "rgba".IndexOf( c );
			byKey[(row, comp)] = node;
		}
		foreach ( var rc in sh.Roots.Keys.Where( k => !byKey.ContainsKey( k ) ) ) { res.Lines.Add( $"  FAIL: no expression for {Label( sh, rc )} (the shader stores it)" ); res.Worst = 1e9; }
		foreach ( var rc in byKey.Keys.Where( k => !sh.Roots.ContainsKey( k ) ) ) { res.Lines.Add( $"  FAIL: expression for {Label( sh, rc )} but the shader never stores it" ); res.Worst = 1e9; }

		{
			var seenN = new HashSet<GNode>(); int leaves = 0, phis = 0;
			void Count( GNode n ) { if ( !seenN.Add( n ) ) return; if ( n.Kind == "ref" && n.RefKind == "leaf" ) leaves++; if ( n.Kind == "op" && n.Op == "phi" ) phis++; foreach ( var k in n.Kids ) Count( k ); }
			foreach ( var n in byKey.Values ) Count( n );
			res.Leaves = leaves; res.Phis = phis;
		}
		var worstOf = new SortedDictionary<(int, int), double>();
		var tr = sh.Tracer;
		var errors = new SortedSet<string>();
		for ( int seed = 1; seed <= 6; seed++ )
		{
			var env = new InterpEnv { Seed = seed };
			var rr = Interpret( sh.Fn, env, tr );
			if ( rr.Aborted != "" ) continue;
			var truthMap = rr.Outputs;
			var resolver = new EnvResolver( sh, env, intCb, intIn )
			{
				Vals = rr.Vals,
				Taken = rr.Taken,
			};
			var memo = new Dictionary<GNode, double>();
			if ( Environment.GetEnvironmentVariable( "TW3_GEN_DEBUG" ) == "2" && seed == 3 ) Bisect( sh, env, rr, resolver );
			foreach ( var (rc, node) in byKey )
			{
				if ( !truthMap.TryGetValue( rc, out var truth ) ) continue;
				double got;
				try { got = GenEval.Eval( node, resolver, memo ); }
				catch ( Exception ex ) when ( ex is InvalidDataException or NotSupportedException or TargetInvocationException ) { errors.Add( $"{Label( sh, rc )}: {( ex.InnerException ?? ex ).Message}" ); got = double.NaN; res.Worst = 1e9; continue; }
				double err = double.IsNaN( truth ) && double.IsNaN( got ) || truth == got ? 0 : Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) );
				if ( double.IsNaN( err ) ) err = 1e9;
				if ( err > Tolerance && Environment.GetEnvironmentVariable( "TW3_GEN_DEBUG" ) == "1" ) Console.WriteLine( $"    seed {seed} {Label( sh, rc )}: interpreter {truth:R} expression {got:R}" );
				worstOf[rc] = Math.Max( worstOf.GetValueOrDefault( rc ), err );
				res.Comparisons++;
			}
		}
		foreach ( var e in errors ) res.Lines.Add( "  FAIL: " + e );
		foreach ( var (rc, w) in worstOf ) { res.Lines.Add( $"  {Label( sh, rc )}: max rel err {w:E2} {( w <= Tolerance ? "PASS" : "FAIL" )}" ); res.Worst = Math.Max( res.Worst, w ); }
		res.Components = worstOf.Count;
		if ( res.Comparisons == 0 ) { res.Lines.Add( "  FAIL: nothing compared (interpreter aborted on every seed or no outputs)" ); res.Worst = 1e9; }
		res.Pass = res.Worst <= Tolerance;
		return res;
	}

	// debug: smallest traced sub-expression whose exported tree evaluates differently from the tracer's DagEval
	static void Bisect( Shader sh, InterpEnv env, InterpResult rr, EnvResolver resolver )
	{
		var ev = new DagEvaluator( env, rr );
		var order = new List<ExprNode>(); var seen = new HashSet<ExprNode>( ReferenceEqualityComparer.Instance );
		void Visit( ExprNode n ) { if ( !seen.Add( n ) ) return; foreach ( var k in n.A ) Visit( k ); order.Add( n ); }
		foreach ( var r in sh.Roots.Values ) Visit( r );
		int bad = 0, checkedCount = 0;
		var parentsAll = new Dictionary<ExprNode, int>( ReferenceEqualityComparer.Instance );
		foreach ( var n in order ) foreach ( var k in n.A ) parentsAll[k] = parentsAll.GetValueOrDefault( k ) + 1;
		foreach ( var n in order ) parentsAll.TryAdd( n, 1 );
		foreach ( var (rc, root) in sh.Roots ) Console.WriteLine( $"    bisect root {Label( sh, rc )}: dag {ev.Eval( root ):R}" );
		foreach ( var n in order )
		{
			if ( n.K is "c" ) continue;
			string json;
			try { var sb = new StringBuilder(); WriteNode( sh, n, sb, parentsAll, new Dictionary<ExprNode, int>( ReferenceEqualityComparer.Instance ) ); json = sb.ToString(); } catch ( Exception ex ) { if ( ex is not InvalidDataException ) Console.WriteLine( "    bisect export: " + ex.Message ); continue; }
			using var doc = GenEval.ParseJson( json );
			var g = GenEval.ParseNode( doc.RootElement, new GenEval.Pool() );
			double a = ev.Eval( n ), b;
			try { b = GenEval.Eval( g, resolver, new Dictionary<GNode, double>() ); } catch ( Exception ex ) { Console.WriteLine( "    bisect: " + ex.Message ); continue; }
			checkedCount++;
			if ( double.IsNaN( a ) && double.IsNaN( b ) || a == b ) continue;
			if ( Math.Abs( a - b ) / ( 1e-3 + Math.Abs( a ) ) < 1e-6 ) continue;
			Console.WriteLine( $"    bisect: {n.K} {n.S} size {n.Size}: dag {a:R} gen {b:R}  {json[..Math.Min( 400, json.Length )]}" );
			if ( ++bad >= 3 ) break;
		}
		Console.WriteLine( $"    bisect: {checkedCount} of {order.Count} nodes compared" );
	}

	static string Label( Shader sh, (int Row, int Comp) rc ) => ( rc.Row < sh.OutNames.Count ? sh.OutNames[rc.Row] : "out" + rc.Row ) + "." + "xyzw"[rc.Comp];

	static void Print( Result r )
	{
		foreach ( var l in r.Lines ) Console.WriteLine( l );
		if ( r.Leaves > 0 || r.Phis > 0 ) Console.WriteLine( $"  note: {r.Leaves} opaque leaf refs and {r.Phis} phi nodes take their values from the interpreter run (not expressible as generated shader code)" );
		Console.WriteLine( $"{( r.Pass ? "PASS" : "FAIL" )} {r.Name}: {r.Components} output components, {r.Comparisons} comparisons against the IR interpreter, max rel err {r.Worst:E2} (limit {Tolerance:E0})" );
	}

	static Dictionary<string, GNode> Load( string text, out string? graph, out uint? tag )
	{
		graph = null; tag = null;
		using var doc = GenEval.ParseJson( text );
		if ( doc.RootElement.ValueKind == JsonValueKind.Object )
		{
			if ( doc.RootElement.TryGetProperty( "graph", out var g ) && g.ValueKind == JsonValueKind.String ) graph = g.GetString();
			if ( doc.RootElement.TryGetProperty( "tag", out var t ) ) tag = t.ValueKind == JsonValueKind.Number ? t.GetUInt32() : Convert.ToUInt32( ( t.GetString() ?? "0" ).Replace( "0x", "" ), 16 );
		}
		return GenEval.ParseOutputs( doc.RootElement, new GenEval.Pool() );
	}

	
	// Tw3.Tool shader-gen-verify <graph path or substring> <tagHex> [expr.json]
	// Without a file the tracer's own tree is exported and re-parsed (the end-to-end self test of the gate).
	public static int Run( string graph, string tagHex, string? exprFile ) => Guard( () => OnBigStack( () =>
	{
		var cache = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var sh = Prepare( cache, index, graph, Convert.ToUInt32( tagHex, 16 ) );
		var text = exprFile is null ? ExportOutputs( sh ) : File.ReadAllText( exprFile );
		if ( exprFile is null ) Console.WriteLine( $"self test: exported the tracer tree ({text.Length:N0} bytes of json) and re-parsed it" );
		var r = Compare( sh, Load( text, out _, out _ ) );
		Print( r );
		return r.Pass ? 0 : 1;
	} ) );

	// Tw3.Tool shader-gen-verify-all <dir>: every *.expr.json (graph and tag from its "graph"/"tag" fields, else from the tw3_gen_<slug>_<tag> file name)
	public static int RunAll( string dir ) => Guard( () => OnBigStack( () =>
	{
		var cache = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var files = Directory.GetFiles( dir, "*.expr.json" ).OrderBy( f => f, StringComparer.OrdinalIgnoreCase ).ToList();
		var slugs = new Dictionary<string, string>();
		foreach ( var p in cache.Recs.Select( r => r.Path ).Distinct() ) { slugs.TryAdd( Slug( p ), p ); slugs.TryAdd( Slug( Path.ChangeExtension( p, null ) ), p ); }
		int pass = 0, fail = 0;
		foreach ( var f in files )
		{
			try
			{
				var outputs = Load( File.ReadAllText( f ), out var graph, out var tag );
				if ( graph is null || tag is null )
				{
					var m = Regex.Match( Path.GetFileName( f ), @"^tw3_gen_(.+)_([0-9a-fA-F]+)\.expr\.json$" );
					if ( !m.Success || !slugs.TryGetValue( m.Groups[1].Value, out var path ) ) throw new InvalidDataException( "cannot tell graph and tag from the file name" );
					graph ??= path; tag ??= Convert.ToUInt32( m.Groups[2].Value, 16 );
				}
				var sh = Prepare( cache, index, graph, tag.Value );
				var r = Compare( sh, outputs );
				Console.WriteLine( Path.GetFileName( f ) );
				Print( r );
				if ( r.Pass ) pass++; else fail++;
			}
			catch ( Exception ex ) { Console.WriteLine( $"FAIL {Path.GetFileName( f )}: {( ex.InnerException ?? ex ).Message}" ); fail++; }
		}
		Console.WriteLine( $"shader-gen-verify-all: {files.Count} files, {pass} PASS, {fail} FAIL" );
		return fail == 0 && files.Count > 0 ? 0 : 1;
	} ) );

	// Tw3.Tool shader-gen-export <graph> <tagHex> <out.expr.json>: the tracer's own tree in the spec's serialization (test fixture; keep it in the scratchpad).
	public static int Export( string graph, string tagHex, string outFile ) => Guard( () => OnBigStack( () =>
	{
		var cache = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var sh = Prepare( cache, index, graph, Convert.ToUInt32( tagHex, 16 ) );
		var text = ExportOutputs( sh );
		Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( outFile ) )! );
		File.WriteAllText( outFile, text );
		Console.WriteLine( $"wrote {outFile}: {sh.Roots.Count} output components, {text.Length:N0} bytes" );
		return 0;
	} ) );

	static int Guard( Func<int> f )
	{
		try { return f(); }
		catch ( Exception ex ) { Console.WriteLine( "FAILED: " + ( ex.InnerException ?? ex ) ); return 1; }
	}

	static string Slug( string path ) => Regex.Replace( path.ToLowerInvariant(), "[^a-z0-9]", "_" ).TrimEnd( '_' );
}
