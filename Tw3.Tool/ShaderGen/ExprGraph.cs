using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// ExprGraph: the serialisable .expr.json form of a traced shader (docs/SHADERGEN.md section 5) and DAG helpers.
internal static class ExprGraph
{
	internal static IEnumerable<ExprNode> Walk( IEnumerable<ExprNode> roots )
	{
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>( roots );
		while ( st.Count > 0 ) { var n = st.Pop(); if ( !seen.Add( n ) ) continue; yield return n; foreach ( var k in n.A ) st.Push( k ); }
	}

	internal static void GenWriteNode( Utf8JsonWriter w, ExprNode n, Dictionary<ExprNode, string> defs, ShaderModel m, bool asDefBody )
	{
		if ( !asDefBody && defs.TryGetValue( n, out var dn ) )
		{
			w.WriteStartObject(); w.WriteStartObject( "ref" ); w.WriteString( "kind", "def" ); w.WriteString( "name", dn ); w.WriteString( "comp", "" ); w.WriteEndObject(); w.WriteEndObject();
			return;
		}
		switch ( n.K )
		{
			case "c":
				w.WriteStartObject();
				if ( n.T == 'f' && float.IsFinite( (float)n.V ) ) w.WriteNumber( "const", (float)n.V );
				else if ( n.T == 'f' ) w.WriteString( "const", float.IsNaN( (float)n.V ) ? "nan" : n.V > 0 ? "inf" : "-inf" );
				else w.WriteNumber( "const", n.V );
				if ( n.T != 'f' ) w.WriteString( "t", n.T.ToString() );
				w.WriteEndObject();
				return;
			case "cb":
			{
				w.WriteStartObject(); w.WriteStartObject( "ref" );
				string comp = "xyzw"[(int)n.V].ToString();
				if ( n.Cls == m.Nm.MaterialCb )
				{
					var name = m.Nm.RowNames.TryGetValue( n.R, out var pn ) ? pn : "cb4_row" + n.R;
					w.WriteString( "kind", "param" ); w.WriteString( "name", name ); w.WriteString( "comp", comp ); w.WriteNumber( "slot", n.R );
				}
				else { w.WriteString( "kind", "global" ); w.WriteString( "name", $"cb{n.Cls}[{n.R}]" ); w.WriteString( "comp", comp ); }
				if ( n.T != 'f' ) w.WriteString( "t", n.T.ToString() );
				w.WriteEndObject(); w.WriteEndObject();
				return;
			}
			case "in":
			{
				var s = m.Interp( n.S, (int)n.V );
				w.WriteStartObject(); w.WriteStartObject( "ref" );
				w.WriteString( "kind", "interp" ); w.WriteString( "name", n.S ); w.WriteString( "comp", "xyzw"[(int)n.V].ToString() );
				w.WriteString( "semantic", s.Kind ); w.WriteBoolean( "mapped", s.Mapped ); w.WriteNumber( "row", n.R );
				if ( n.T != 'f' ) w.WriteString( "t", n.T.ToString() );
				w.WriteEndObject(); w.WriteEndObject();
				return;
			}
			case "tex":
			{
				w.WriteStartObject(); w.WriteStartObject( "ref" );
				bool param = m.Nm.TexNames.TryGetValue( n.Cls, out var tn );
				w.WriteString( "kind", "tex" ); w.WriteString( "name", param ? tn! : "t" + n.Cls ); w.WriteString( "comp", "rgba"[(int)n.V].ToString() );
				w.WriteString( "mode", n.S ); w.WriteNumber( "reg", n.Cls ); w.WriteBoolean( "param", param );
				w.WriteEndObject();
				w.WriteStartArray( "children" );
				foreach ( var k in n.A ) GenWriteNode( w, k, defs, m, false );
				w.WriteEndArray(); w.WriteEndObject();
				return;
			}
			case "op":
				w.WriteStartObject(); w.WriteString( "op", n.S );
				if ( n.T != 'f' ) w.WriteString( "t", n.T.ToString() );
				w.WriteStartArray( "children" );
				foreach ( var k in n.A ) GenWriteNode( w, k, defs, m, false );
				w.WriteEndArray(); w.WriteEndObject();
				return;
			default:
				w.WriteStartObject(); w.WriteStartObject( "ref" );
				w.WriteString( "kind", "opaque" ); w.WriteString( "name", n.K == "phi" ? "phi" : n.S ); w.WriteString( "comp", "" ); w.WriteNumber( "ssa", n.R ); w.WriteNumber( "idx", (int)n.V );
				w.WriteEndObject(); w.WriteEndObject();
				return;
		}
	}

	/// <summary>Discards whose inputs are material data (mapped interpolants, parameter textures) are the alpha test; the rest is the LOD dither / clip sphere (docs section 7) and is dropped.
	/// Returns the kept indices into mm.Discards.</summary>
	internal static List<int> GenFilterDiscards( ShaderModel mm )
	{
		var kept = new List<int>();
		for ( int i = 0; i < mm.Discards.Count; i++ )
		{
			bool bad = false;
			foreach ( var n in Walk( new[] { mm.Discards[i] } ) )
				if ( n.K == "tex" && !mm.Nm.TexNames.ContainsKey( n.Cls ) || n.K == "in" && !mm.Interp( n.S, (int)n.V ).Mapped || n.K == "in" && mm.Interp( n.S, (int)n.V ).Kind is "clipPos" or "prevClipPos" || n.K == "leaf" ) { bad = true; break; }
			if ( !bad ) kept.Add( i );
		}
		return kept;
	}

	internal static void GenWriteJson( string path, ShaderModel m, GenResult res, List<string> features, HlslEmitter em )
	{
		var rootsOf = new List<(ExprNode Node, ShaderModel Owner)>();
		foreach ( var t in m.Targets ) foreach ( var x in t.W ) if ( x is { } node ) rootsOf.Add( (node, m) );
		foreach ( var d in m.Discards ) rootsOf.Add( (d, m) );
		if ( m.Mask is not null ) foreach ( var d in m.Mask.Discards ) rootsOf.Add( (d, m.Mask) );
		var ownerOf = new Dictionary<ExprNode, ShaderModel>();
		// shared sub-expressions become named defs (references of kind "def"), in dependency order
		var uses = new Dictionary<ExprNode, int>(); var order = new List<ExprNode>(); var seen = new HashSet<ExprNode>();
		void Visit( ExprNode n, ShaderModel owner ) { if ( !seen.Add( n ) ) return; ownerOf[n] = owner; foreach ( var k in n.A ) Visit( k, owner ); order.Add( n ); }
		foreach ( var (node, owner) in rootsOf ) Visit( node, owner );
		foreach ( var n in order ) foreach ( var k in n.A ) uses[k] = uses.GetValueOrDefault( k ) + 1;
		foreach ( var (node, _) in rootsOf ) uses[node] = uses.GetValueOrDefault( node ) + 1;
		var defs = new Dictionary<ExprNode, string>(); var defOrder = new List<ExprNode>();
		foreach ( var n in order ) if ( n.K is "op" or "tex" && uses.GetValueOrDefault( n ) > 1 ) { defs[n] = "d" + ( defs.Count + 1 ); defOrder.Add( n ); }
		res.Nodes = order.Count;
		foreach ( var n in order ) if ( n.K == "op" ) res.OpsSeen.Add( n.S );

		using var fs = File.Create( path );
		using var w = new Utf8JsonWriter( fs, new JsonWriterOptions { Indented = false, MaxDepth = 100000 } );
		w.WriteStartObject();
		w.WriteString( "graph", m.Graph ); w.WriteString( "tag", "0x" + m.Tag.ToString( "X" ) );
		w.WriteString( "psKey", Hex( m.PsKey ) ); w.WriteString( "vsKey", Hex( m.VsKey ) ); w.WriteString( "blendMode", m.Mode );
		w.WriteStartArray( "features" ); foreach ( var f in features ) w.WriteStringValue( f ); w.WriteEndArray();
		w.WriteStartArray( "defs" );
		foreach ( var n in defOrder ) { w.WriteStartObject(); w.WriteString( "name", defs[n] ); w.WritePropertyName( "expr" ); GenWriteNode( w, n, defs, ownerOf[n], true ); w.WriteEndObject(); }
		w.WriteEndArray();
		w.WriteStartObject( "targets" );
		foreach ( var t in m.Targets )
		{
			w.WriteStartObject( t.Name );
			for ( int k = 0; k < 4; k++ ) if ( t.W[k] is { } node ) { w.WritePropertyName( "xyzw"[k].ToString() ); GenWriteNode( w, node, defs, m, false ); }
			w.WriteEndObject();
		}
		w.WriteEndObject();
		w.WriteStartArray( "discards" );
		foreach ( var d in m.Discards ) GenWriteNode( w, d, defs, m, false );
		if ( m.Mask is not null ) foreach ( var d in m.Mask.Discards ) GenWriteNode( w, d, defs, m.Mask, false );
		w.WriteEndArray();
		w.WriteStartArray( "unmapped" ); foreach ( var u in em.Unmapped ) w.WriteStringValue( u ); w.WriteEndArray();
		w.WriteStartArray( "approximations" ); foreach ( var u in em.Approx ) w.WriteStringValue( u ); w.WriteEndArray();
		w.WriteEndObject();
	}
}
