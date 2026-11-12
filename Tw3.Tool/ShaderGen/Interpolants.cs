using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// Interpolants: classification of the pixel shader's interpolants by tracing the vertex stage of the same record (docs/SHADERGEN.md section 3).
/// <summary>What one interpolant component (a pixel-shader input) is, as an s&amp;box expression. Mapped = identified exactly; otherwise the Hlsl is a conservative default.</summary>
internal sealed class InterpolantSemantic
{
	public string Kind = "";      // const, uv, uv1, vertexColor, worldPos, normal, tangent, bitangent, viewZ, clipPos, prevClipPos, fog, objNormal, unknown
	public string Hlsl = "0.0";
	public string Desc = "";
	public bool Mapped;
	public string Need = "";      // prologue variable required: worldpos, normal, tangent, bitangent, viewz
}

internal sealed class VsLeaves
{
	public HashSet<string> Inputs = new();                 // POSITION0, NORMAL0, ...
	public HashSet<(string Name, int Comp)> InputComps = new();
	public HashSet<(int Cls, int Row)> Cbs = new();
}

internal static class Interpolants
{
	// skipNorm: do not descend below rsqrt / sqrt (the normalisation factor mentions every component and would hide which component a value is)
	internal static VsLeaves CollectVs( ExprNode root, bool skipNorm )
	{
		var r = new VsLeaves();
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>(); st.Push( root );
		while ( st.Count > 0 )
		{
			var n = st.Pop();
			if ( !seen.Add( n ) ) continue;
			if ( n.K == "in" ) { r.Inputs.Add( n.S ); r.InputComps.Add( (n.S, (int)n.V) ); }
			else if ( n.K == "cb" ) r.Cbs.Add( (n.Cls, n.R) );
			if ( skipNorm && n.K == "op" && ( n.S == "rsqrt" || n.S == "sqrt" ) ) continue;
			foreach ( var k in n.A ) st.Push( k );
		}
		return r;
	}

	internal static InterpolantSemantic ClassifyVs( ExprNode n )
	{
		char comp0 = 'x';
		if ( n.K == "c" ) return new InterpolantSemantic { Kind = "const", Hlsl = n.T == 'b' ? ( n.V != 0 ? "true" : "false" ) : GenNum( n.V, n.T ), Desc = "constant " + GenNum( n.V, n.T ), Mapped = true };
		var full = CollectVs( n, false );
		if ( n.K == "in" && n.S.StartsWith( "TEXCOORD" ) )
		{
			int ix = n.S.Length > 8 ? int.Parse( n.S[8..] ) : 0;
			int c = (int)n.V;
			return ix == 0
				? new InterpolantSemantic { Kind = "uv", Hlsl = "i.vTextureCoords." + "xyzw"[c], Desc = "UV0." + "xyzw"[c], Mapped = true }
				: new InterpolantSemantic { Kind = "uv1", Hlsl = "i.vTextureCoords." + "zwzw"[c], Desc = "UV" + ix + "." + "xyzw"[c] + " (approximated by vTextureCoords.zw)", Mapped = false };
		}
		if ( n.K == "in" && n.S.StartsWith( "COLOR" ) )
			return new InterpolantSemantic { Kind = "vertexColor", Hlsl = "i.vVertexColor." + "xyzw"[(int)n.V], Desc = "vertex colour " + "xyzw"[(int)n.V], Mapped = true };
		if ( full.Cbs.Any( c => c.Cls == 1 && c.Row >= 45 && c.Row <= 48 ) ) return new InterpolantSemantic { Kind = "clipPos", Desc = "current clip position (not needed; velocity / clip-sphere only)", Mapped = true };
		if ( full.Cbs.Any( c => c.Cls == 1 && c.Row >= 49 && c.Row <= 53 ) ) return new InterpolantSemantic { Kind = "prevClipPos", Desc = "previous clip position (velocity only)", Mapped = true };
		if ( full.Cbs.Any( c => c.Cls == 1 && c.Row == 10 ) ) return new InterpolantSemantic { Kind = "viewZ", Hlsl = "flViewZ", Desc = "view-space depth", Mapped = true, Need = "viewz" };
		if ( full.Cbs.Any( c => c.Cls >= 3 ) ) return new InterpolantSemantic { Kind = "fog", Desc = "fog (in-scatter colour / amount) from frame constants: default 0", Mapped = false };

		var sk = CollectVs( n, true );
		var rows = sk.Cbs.Where( c => c.Cls == 2 && c.Row <= 2 ).Select( c => c.Row ).Distinct().ToList();
		bool onlyWorld = sk.Cbs.All( c => c.Cls == 2 && ( c.Row <= 2 || c.Row == 8 || c.Row == 9 ) );
		var inNames = sk.Inputs;
		if ( onlyWorld && rows.Count == 1 )
		{
			comp0 = "xyz"[rows[0]];
			if ( inNames.SetEquals( new[] { "POSITION0" } ) ) return new InterpolantSemantic { Kind = "worldPos", Hlsl = "vWorldPosM." + comp0, Desc = "world position (metres, RED frame) " + comp0, Mapped = true, Need = "worldpos" };
			if ( inNames.Contains( "POSITION0" ) && !inNames.Contains( "NORMAL0" ) && !inNames.Contains( "TANGENT0" ) ) return new InterpolantSemantic { Kind = "worldPos", Hlsl = "vWorldPosM." + comp0, Desc = "world position " + comp0 + " of a vertex-displaced position (displacement from " + string.Join( "/", inNames.Where( x => x != "POSITION0" ) ) + " not reproduced)", Mapped = false, Need = "worldpos" };
			if ( inNames.SetEquals( new[] { "NORMAL0" } ) ) return new InterpolantSemantic { Kind = "normal", Hlsl = "vNormalIn." + comp0, Desc = "world normal " + comp0, Mapped = true, Need = "normal" };
			if ( inNames.SetEquals( new[] { "TANGENT0" } ) ) return new InterpolantSemantic { Kind = "tangent", Hlsl = "vTangentRed." + comp0, Desc = "world tangent " + comp0, Mapped = true, Need = "tangent" };
			if ( inNames.SetEquals( new[] { "NORMAL0", "TANGENT0" } ) ) return new InterpolantSemantic { Kind = "bitangent", Hlsl = "vBitangentRed." + comp0, Desc = "world bitangent " + comp0, Mapped = true, Need = "bitangent" };
		}
		if ( sk.Cbs.Count == 0 && inNames.SetEquals( new[] { "NORMAL0" } ) && sk.InputComps.Count == 1 )
		{
			comp0 = "xyzw"[sk.InputComps.First().Comp];
			return new InterpolantSemantic { Kind = "objNormal", Hlsl = "vNormalIn." + comp0, Desc = "object-space normal " + comp0 + " (approximated by the WORLD normal)", Mapped = false, Need = "normal" };
		}
		return new InterpolantSemantic { Kind = "unknown", Desc = "unclassified vertex output (inputs " + string.Join( "/", inNames ) + ", cbs " + string.Join( "/", sk.Cbs.Select( c => $"cb{c.Cls}[{c.Row}]" ) ) + "): default 0", Mapped = false };
	}

	/// <summary>The vertex stage of one record: every output component as a traced expression, for interpolant classification.</summary>
	internal static Dictionary<(string Name, int Comp), ExprNode> GenVsOut( ShaderMetaProbe.Cache c, ulong vsKey )
	{
		var vsOut = new Dictionary<(string Name, int Comp), ExprNode>();
		if ( vsKey == 0 ) return vsOut;
		var vsFn = ParseIr( DisassemblePs( c, vsKey ), "vs_main" );
		var vs = new Tracer( vsFn ) { ModelMemory = true };
		foreach ( var g in vsFn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).GroupBy( s => int.Parse( s.A[1] ) ) )
		{
			if ( g.Key >= vsFn.Out.Count ) continue;
			string key = vsFn.Out[g.Key].Name + vsFn.Out[g.Key].Index;
			foreach ( var cg in g.GroupBy( s => int.Parse( s.A[3] ) ) ) { var last = cg.Last(); vsOut[(key, cg.Key)] = vs.Opnd( last.A[4], last.AT[4] ); }
		}
		return vsOut;
	}
}
