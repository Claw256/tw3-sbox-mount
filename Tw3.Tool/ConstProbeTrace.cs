using System.Text;
using Tw3.Archive;

/// <summary>
/// const-trace &lt;graph substring&gt; &lt;tagHex&gt; &lt;ps|vs&gt; &lt;cb&gt; &lt;row&gt; [comp] [levels] [depth]: prints, for each consumer chain of one constant leaf, the enclosing expressions
/// (levels of parents upwards, each rendered to the given depth; cb4 rows are shown with the material parameter name). Output goes to the console only (derived from shader disassembly: do not paste it into the repo).
/// </summary>
static partial class ShaderAlphaProbe
{
	static string ConstExprText( ExprNode n, int depth, Func<int, int, string> nameOf, Func<int, string> texOf, ExprNode? mark )
	{
		if ( ReferenceEquals( n, mark ) ) return "<<" + ConstExprText( n, depth, nameOf, texOf, null ) + ">>";
		switch ( n.K )
		{
			case "c": return GenNum( n.V, n.T ).Replace( " ", "" );
			case "cb":
			{
				var nm = nameOf( n.Cls, n.R );
				return nm.Length > 0 ? $"{nm}.{"xyzw"[(int)n.V]}" : $"cb{n.Cls}[{n.R}].{"xyzw"[(int)n.V]}";
			}
			case "tex": return $"{n.S}{n.Cls}({texOf( n.Cls )}).{"xyzw"[(int)n.V]}";
			case "in": return $"{n.S}.{"xyzw"[(int)n.V]}";
		}
		if ( depth <= 0 ) return n.K == "op" ? n.S + "(..)" : n.K;
		var sb = new StringBuilder( n.K == "op" ? n.S : n.K ).Append( '(' );
		for ( int i = 0; i < n.A.Length; i++ ) { if ( i > 0 ) sb.Append( ", " ); sb.Append( ConstExprText( n.A[i], depth - 1, nameOf, texOf, mark ) ); }
		return sb.Append( ')' ).ToString();
	}

	public static int ConstTraceRun( string graphSub, string tagHex, string stage, int cbWanted, int rowWanted, int compWanted, int levels, int depth ) => WithStack( () =>
	{
		var c = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var path = c.Recs.Select( r => r.Path ).Distinct().Where( p => NormPath( p ) == NormPath( graphSub ) || NormPath( p ) == NormPath( graphSub ) + ".w2mg" ).FirstOrDefault()
			?? c.Recs.Select( r => r.Path ).Distinct().First( p => p.Contains( graphSub, StringComparison.OrdinalIgnoreCase ) );
		var tag = Convert.ToUInt32( tagHex, 16 );
		var recs = c.Recs.Where( r => NormPath( r.Path ) == NormPath( path ) ).ToList();
		var rec = FindRecord( recs, tag ) ?? throw new InvalidDataException( "no record" );
		genIndex = index;
		var gi = ReadGraph( index, recs[0].Path );
		var key = stage == "ps" ? rec.Keys[1] : rec.Keys[0];
		var fn = ParseIr( DisassemblePs( c, key ), stage == "ps" ? "ps_main" : "vs_main" );
		var tr = new Tracer( fn ) { ModelMemory = true };
		var rowNames = new Dictionary<int, string>(); var texNames = new Dictionary<int, string>();
		foreach ( var (name, slot) in stage == "ps" ? rec.List2 : rec.List1 ) { if ( gi.TexParams.Contains( name ) ) texNames[slot] = name; else rowNames[slot] = name; }
		string NameOf( int cb, int row ) => cb == 4 && rowNames.TryGetValue( row, out var s ) ? s : "";
		string TexOf( int reg ) => texNames.GetValueOrDefault( reg, "?" );
		var roots = new List<(string, ExprNode)>();
		foreach ( var g in fn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).GroupBy( s => int.Parse( s.A[1] ) ).OrderBy( g => g.Key ) )
		{
			var oname = g.Key < fn.Out.Count ? fn.Out[g.Key].Name + fn.Out[g.Key].Index : "out" + g.Key;
			foreach ( var cg in g.GroupBy( s => int.Parse( s.A[3] ) ) ) { var last = cg.Last(); roots.Add( ( oname + "." + "xyzw"[cg.Key], tr.Opnd( last.A[4], last.AT[4] ) ) ); }
		}
		if ( stage == "ps" ) foreach ( var d in fn.All.Where( i => i.Callee.StartsWith( "dx.op.discard" ) ) ) roots.Add( ( "discard", tr.Opnd( d.A[1], d.AT[1] ) ) );
		var parents = new Dictionary<ExprNode, List<ExprNode>>( ReferenceEqualityComparer.Instance );
		var seen = new HashSet<ExprNode>( ReferenceEqualityComparer.Instance ); var st = new Stack<ExprNode>();
		foreach ( var (_, r) in roots ) st.Push( r );
		var leaves = new List<ExprNode>();
		var rootsOf = new Dictionary<ExprNode, string>( ReferenceEqualityComparer.Instance );
		foreach ( var (nm, r) in roots ) if ( !rootsOf.ContainsKey( r ) ) rootsOf[r] = nm; else rootsOf[r] += "," + nm;
		while ( st.Count > 0 )
		{
			var n = st.Pop();
			if ( !seen.Add( n ) ) continue;
			foreach ( var k in n.A )
			{
				if ( !parents.TryGetValue( k, out var l ) ) parents[k] = l = new();
				l.Add( n );
				if ( ( cbWanted == -1 ? k.K == "in" && ( rowWanted < 0 ? k.S.StartsWith( "SV_IsFrontFace" ) : k.S == "TEXCOORD" + rowWanted && ( compWanted < 0 || (int)k.V == compWanted ) ) : ConstIsLeaf( k, out var cb, out var row, out var comp ) && cb == cbWanted && row == rowWanted && ( compWanted < 0 || comp == compWanted ) ) && !leaves.Contains( k ) ) leaves.Add( k );
				st.Push( k );
			}
		}
		Console.WriteLine( $"{path} 0x{tag:X} {stage}: {leaves.Count} leaf node(s) for cb{cbWanted}[{rowWanted}]" );
		foreach ( var leaf in leaves )
		{
			Console.WriteLine( "leaf " + ConstExprText( leaf, 0, NameOf, TexOf, null ) );
			var frontier = new List<ExprNode> { leaf }; var shown = new HashSet<ExprNode>( ReferenceEqualityComparer.Instance );
			for ( int lv = 1; lv <= levels; lv++ )
			{
				var next = new List<ExprNode>();
				foreach ( var f in frontier ) foreach ( var p in parents.GetValueOrDefault( f ) ?? new() ) if ( shown.Add( p ) ) next.Add( p );
				foreach ( var p in next.Take( 6 ) ) Console.WriteLine( $"  L{lv}: " + ConstExprText( p, depth, NameOf, TexOf, leaf ) + ( rootsOf.TryGetValue( p, out var rn ) ? "   => ROOT " + rn : "" ) );
				if ( next.Count > 6 ) Console.WriteLine( $"  L{lv}: ... {next.Count - 6} more" );
				frontier = next;
			}
		}
		return 0;
	} );
}
