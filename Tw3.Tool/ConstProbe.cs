using System.Text;
using System.Text.RegularExpressions;
using Tw3.Archive;

/// <summary>
/// const-probe &lt;exprDir&gt; [outDir]: constant-buffer survey of the generated colour graphs (docs/SHADER_CONSTANTS.md).
/// For every *.expr.json in exprDir (graph and tag from its header) it reads the pixel shader and the vertex shader of the same metadata record:
/// every cbufferLoadLegacy (register, row, components) and, for the traced expressions, the roots each constant reaches and the shape of each consumer.
/// Writes const_usage.tsv (per graph) and const_summary.tsv (per cb row over all graphs) to outDir (default TW3_SCRATCH\const).
/// Nothing derived from shader disassembly belongs in the repo; the tables are scratch, only conclusions go to the docs.
/// It is a partial of ShaderAlphaProbe because it reuses the private tracer.
/// </summary>
static partial class ShaderAlphaProbe
{
	sealed class ConstUse
	{
		public string Graph = "", Stage = "";
		public int Cb, Row;         // Row -1 = dynamic index
		public int Comp;
		public char Type = 'f';
		public bool Reached;
		public SortedSet<string> Roots = new();
		public SortedDictionary<string, int> Patterns = new();
		public int Occurrences;
		public string Name = "";
	}

	static string ConstDesc( ExprNode n )
	{
		switch ( n.K )
		{
			case "c": return GenNum( n.V, n.T ).Replace( " ", "" );
			case "cb": return $"cb{n.Cls}[{n.R}].{"xyzw"[(int)n.V]}";
			case "tex": return "tex";
			case "in": return "in:" + n.S + "." + "xyzw"[(int)n.V];
			case "op": return n.S + "()";
			default: return n.K;
		}
	}

	static bool ConstIsLeaf( ExprNode n, out int cb, out int row, out int comp )
	{
		cb = n.Cls; row = n.R; comp = (int)n.V;
		if ( n.K == "cb" ) return true;
		if ( n.K == "op" && n.S.StartsWith( "cb" ) && n.S.EndsWith( "row" ) && int.TryParse( n.S[2..^3], out cb ) )
		{
			row = -1;
			comp = n.A.Length > 1 && n.A[1].K == "c" ? (int)n.A[1].V : 0;
			return true;
		}
		return false;
	}

	/// <summary>Walks the DAG below each root; records for each constant leaf the roots it reaches and the shape of each consumer.</summary>
	static void ConstWalk( string graph, string stage, List<(string Name, ExprNode Node)> roots, Func<int, int, string> nameOf, Dictionary<(int, int, int, char), ConstUse> uses )
	{
		foreach ( var (rname, root) in roots )
		{
			var seen = new HashSet<ExprNode>( ReferenceEqualityComparer.Instance ); var st = new Stack<ExprNode>(); st.Push( root );
			if ( ConstIsLeaf( root, out var rc, out var rr, out var rk ) ) { var u0 = ConstSlot( uses, graph, stage, rc, rr, rk, root.T, nameOf ); u0.Reached = true; u0.Roots.Add( rname ); }
			while ( st.Count > 0 )
			{
				var n = st.Pop();
				if ( !seen.Add( n ) ) continue;
				for ( int i = 0; i < n.A.Length; i++ )
				{
					var k = n.A[i];
					if ( ConstIsLeaf( k, out var cb, out var row, out var comp ) )
					{
						var u = ConstSlot( uses, graph, stage, cb, row, comp, k.T, nameOf );
						u.Reached = true; u.Roots.Add( rname );
						var sb = new StringBuilder( n.K == "op" ? n.S : n.K ).Append( '(' );
						for ( int j = 0; j < n.A.Length; j++ ) { if ( j > 0 ) sb.Append( ',' ); sb.Append( j == i ? "*" : ConstDesc( n.A[j] ) ); }
						sb.Append( ')' );
						var p = sb.ToString();
						u.Patterns[p] = u.Patterns.GetValueOrDefault( p ) + 1;
						u.Occurrences++;
						if ( k.K == "op" ) foreach ( var kk in k.A.Skip( 1 ).Where( x => x.K != "c" ) ) st.Push( kk );   // dynamic row: the index expression
						continue;
					}
					st.Push( k );
				}
			}
		}
	}

	static ConstUse ConstSlot( Dictionary<(int, int, int, char), ConstUse> uses, string graph, string stage, int cb, int row, int comp, char t, Func<int, int, string> nameOf )
	{
		if ( !uses.TryGetValue( (cb, row, comp, t), out var u ) )
			uses[(cb, row, comp, t)] = u = new ConstUse { Graph = graph, Stage = stage, Cb = cb, Row = row, Comp = comp, Type = t, Name = nameOf( cb, row ) };
		return u;
	}

	static string ConstRootClass( string root ) => root.StartsWith( "SV_Target" ) ? root : Regex.Replace( root, @"\.[xyzw]$", "" );

	public static int ConstProbeRun( string exprDir, string? outDir ) => WithStack( () =>
	{
		outDir ??= Path.Combine( Scratch, "const" );
		Directory.CreateDirectory( outDir );
		var c = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var all = new List<ConstUse>();
		int done = 0, failed = 0;
		var inputs = new StringBuilder();
		var files = Directory.GetFiles( exprDir, "*.expr.json" ).OrderBy( f => f, StringComparer.OrdinalIgnoreCase ).ToList();
		foreach ( var f in files )
		{
			string head;
			using ( var sr = new StreamReader( f ) ) { var buf = new char[400]; var n = sr.Read( buf, 0, buf.Length ); head = new string( buf, 0, n ); }
			var m = Regex.Match( head, @"""graph"":""((?:[^""\\]|\\.)*)"",""tag"":""0x([0-9A-Fa-f]+)""" );
			if ( !m.Success ) { Console.WriteLine( "no header in " + f ); failed++; continue; }
			var graph = m.Groups[1].Value.Replace( "\\\\", "\\" );
			var tag = Convert.ToUInt32( m.Groups[2].Value, 16 );
			try
			{
				var recs = c.Recs.Where( r => NormPath( r.Path ) == NormPath( graph ) ).ToList();
				var rec = FindRecord( recs, tag ) ?? throw new InvalidDataException( "no record" );
				genIndex = index;
				var gi = ReadGraph( index, recs[0].Path );
				foreach ( var stage in new[] { "ps", "vs" } )
				{
					var uses = new Dictionary<(int, int, int, char), ConstUse>();
					ulong key = stage == "ps" ? rec.Keys[1] : rec.Keys[0];
					if ( key == 0 ) continue;
					var fn = ParseIr( DisassemblePs( c, key ), stage == "ps" ? "ps_main" : "vs_main" );
					var tr = new Tracer( fn ) { ModelMemory = true };
					var rowNames = new Dictionary<int, string>();
					foreach ( var (name, slot) in stage == "ps" ? rec.List2 : rec.List1 ) if ( !gi.TexParams.Contains( name ) ) rowNames[slot] = name;
					string NameOf( int cb, int row ) => cb == 4 && rowNames.TryGetValue( row, out var s ) ? s : "";
					var roots = new List<(string, ExprNode)>();
					foreach ( var g in fn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).GroupBy( s => int.Parse( s.A[1] ) ).OrderBy( g => g.Key ) )
					{
						var oname = g.Key < fn.Out.Count ? fn.Out[g.Key].Name + fn.Out[g.Key].Index : "out" + g.Key;
						foreach ( var cg in g.GroupBy( s => int.Parse( s.A[3] ) ) ) { var last = cg.Last(); roots.Add( ( oname + "." + "xyzw"[cg.Key], tr.Opnd( last.A[4], last.AT[4] ) ) ); }
					}
					if ( stage == "ps" ) foreach ( var d in fn.All.Where( i => i.Callee.StartsWith( "dx.op.discard" ) ) ) roots.Add( ( "discard", tr.Opnd( d.A[1], d.AT[1] ) ) );
					// static reads: every cbufferLoadLegacy in the IR (also those no output reaches)
					foreach ( var ins in fn.All.Where( i => i.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) )
					{
						var cb = HandleOf( fn, ins.A[1] );
						int row = int.TryParse( ins.A[2], out var rr ) ? rr : -1;
						foreach ( var ev in fn.All.Where( e => e.Op == "extractvalue" && e.A[0] == "%" + ins.Id ) )
							ConstSlot( uses, graph, stage, cb, row, ev.Idx, ins.Callee.EndsWith( "i32" ) ? 'i' : 'f', NameOf );
					}
					ConstWalk( graph, stage, roots, NameOf, uses );
					{
						var ins = new Dictionary<string, int>(); var seenIn = new HashSet<ExprNode>( ReferenceEqualityComparer.Instance ); var stIn = new Stack<ExprNode>();
						foreach ( var (_, r) in roots ) stIn.Push( r );
						while ( stIn.Count > 0 ) { var n = stIn.Pop(); if ( !seenIn.Add( n ) ) continue; if ( n.K == "in" ) ins[n.S] = ins.GetValueOrDefault( n.S ) | 1 << (int)n.V; foreach ( var k in n.A ) stIn.Push( k ); }
						foreach ( var (s, mask) in ins.OrderBy( x => x.Key, StringComparer.Ordinal ) ) inputs.Append( $"{graph}\t{stage}\t{s}\t{string.Concat( Enumerable.Range( 0, 4 ).Where( b => ( mask >> b & 1 ) != 0 ).Select( b => "xyzw"[b] ) )}\n" );
					}
					all.AddRange( uses.Values.OrderBy( u => u.Cb ).ThenBy( u => u.Row ).ThenBy( u => u.Comp ) );
				}
				done++;
			}
			catch ( Exception ex ) { Console.WriteLine( $"FAIL {graph} 0x{tag:X}: {ex.Message}" ); failed++; }
		}
		File.WriteAllText( Path.Combine( outDir, "const_inputs.tsv" ), "graph\tstage\tinput\tcomps\n" + inputs );
		var sb = new StringBuilder( "graph\tstage\tcb\trow\tcomp\ttype\tname\treached\toccurrences\troots\tpatterns\n" );
		foreach ( var u in all )
			sb.Append( string.Join( "\t", u.Graph, u.Stage, u.Cb, u.Row, "xyzw"[u.Comp], u.Type, u.Name, u.Reached ? 1 : 0, u.Occurrences, string.Join( ",", u.Roots.Select( ConstRootClass ).Distinct() ), string.Join( " | ", u.Patterns.OrderByDescending( p => p.Value ).Take( 8 ).Select( p => $"{p.Value}x {p.Key}" ) ) ) ).Append( '\n' );
		File.WriteAllText( Path.Combine( outDir, "const_usage.tsv" ), sb.ToString() );
		var ss = new StringBuilder( "stage\tcb\trow\tcomp\ttype\tgraphsRead\tgraphsReached\toccurrences\troots\ttopPatterns\tnames\n" );
		foreach ( var g in all.GroupBy( u => (u.Stage, u.Cb, u.Row, u.Comp) ).OrderBy( g => g.Key.Stage, StringComparer.Ordinal ).ThenBy( g => g.Key.Cb ).ThenBy( g => g.Key.Row ).ThenBy( g => g.Key.Comp ) )
		{
			var pats = new Dictionary<string, int>();
			foreach ( var u in g ) foreach ( var (p, n) in u.Patterns ) pats[p] = pats.GetValueOrDefault( p ) + n;
			ss.Append( string.Join( "\t", g.Key.Stage, g.Key.Cb, g.Key.Row, "xyzw"[g.Key.Comp], string.Concat( g.Select( u => u.Type ).Distinct() ), g.Select( u => u.Graph ).Distinct().Count(), g.Where( u => u.Reached ).Select( u => u.Graph ).Distinct().Count(),
				g.Sum( u => u.Occurrences ), string.Join( ",", g.SelectMany( u => u.Roots ).Select( ConstRootClass ).Distinct().OrderBy( x => x, StringComparer.Ordinal ) ),
				string.Join( " | ", pats.OrderByDescending( p => p.Value ).Take( 6 ).Select( p => $"{p.Value}x {p.Key}" ) ), string.Join( ",", g.Select( u => u.Name ).Where( s => s != "" ).Distinct().Take( 4 ) ) ) ).Append( '\n' );
		}
		File.WriteAllText( Path.Combine( outDir, "const_summary.tsv" ), ss.ToString() );
		Console.WriteLine( $"const-probe: {done} graphs ok, {failed} failed, {all.Count} (graph, stage, cb, row, comp) rows -> {outDir}" );
		return failed == 0 ? 0 : 1;
	} );
}
