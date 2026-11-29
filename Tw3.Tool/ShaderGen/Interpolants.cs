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
	internal static Dictionary<(string Name, int Comp), ExprNode> GenVsOut( ShaderMetaProbe.Cache c, ulong vsKey, string? tw3Root = null, bool useDiskCache = true ) => GenStageOut( c, vsKey, "vs_main", tw3Root, useDiskCache );

	/// <summary>The domain stage of a tessellated record (e.g. terrain): every output component of ds_main as a traced expression.</summary>
	internal static Dictionary<(string Name, int Comp), ExprNode> GenDsOut( ShaderMetaProbe.Cache c, ulong dsKey, string? tw3Root = null, bool useDiskCache = true ) => GenStageOut( c, dsKey, "ds_main", tw3Root, useDiskCache );

	static Dictionary<(string Name, int Comp), ExprNode> GenStageOut( ShaderMetaProbe.Cache c, ulong key, string entry, string? tw3Root, bool useDiskCache )
	{
		var stageOut = new Dictionary<(string Name, int Comp), ExprNode>();
		if ( key == 0 ) return stageOut;
		var fn = ParseIr( DisassemblePs( c, key, tw3Root, useDiskCache ), entry );
		var tr = new Tracer( fn ) { ModelMemory = true };
		foreach ( var g in fn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).GroupBy( s => int.Parse( s.A[1] ) ) )
		{
			if ( g.Key >= fn.Out.Count ) continue;
			string k = fn.Out[g.Key].Name + fn.Out[g.Key].Index;
			foreach ( var cg in g.GroupBy( s => int.Parse( s.A[3] ) ) ) { var last = cg.Last(); stageOut[(k, cg.Key)] = tr.Opnd( last.A[4], last.AT[4] ); }
		}
		return stageOut;
	}

	/// <summary>Classify one domain-shader (ds_main) output component (terrain tessellation stage).</summary>
	internal static InterpolantSemantic ClassifyDs( string psName, int comp, ExprNode n )
	{
		if ( n.K == "c" ) return new InterpolantSemantic { Kind = "const", Hlsl = n.T == 'b' ? ( n.V != 0 ? "true" : "false" ) : GenNum( n.V, n.T ), Desc = "constant " + GenNum( n.V, n.T ), Mapped = true };
		bool hasCornerX = false, hasCornerY = false, hasRsqrt = false, hasTex0 = false, hasTex3 = false, hasCb5_0 = false, hasPatchConst = false;
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>(); st.Push( n );
		while ( st.Count > 0 )
		{
			var x = st.Pop();
			if ( !seen.Add( x ) ) continue;
			if ( x.K == "in" && x.S == "TESS_BLOCK_CORNER0" ) { if ( (int)x.V == 0 ) hasCornerX = true; else if ( (int)x.V == 1 ) hasCornerY = true; }
			else if ( x.K == "op" && x.S == "rsqrt" ) hasRsqrt = true;
			else if ( x.K == "tex" && x.Cls == 0 ) hasTex0 = true;
			else if ( x.K == "tex" && x.Cls == 3 ) hasTex3 = true;
			else if ( x.K == "cb" && x.Cls == 5 && x.R == 0 ) hasCb5_0 = true;
			else if ( x.K == "leaf" && x.S.StartsWith( "LoadPatchConstant" ) ) hasPatchConst = true;
			foreach ( var k in x.A ) st.Push( k );
		}
		// Heightmap finite-difference normal: rsqrt(dx^2 + dy^2 + dz^2) * (dx, dy, dz)
		if ( hasRsqrt && hasTex0 && comp is >= 0 and <= 2 )
		{
			char c = "xyz"[comp];
			return new InterpolantSemantic { Kind = "normal", Hlsl = "vNormalIn." + c, Desc = "terrain DS world normal (RED frame) " + c, Mapped = true, Need = "normal" };
		}
		// World position Z (RED frame metres): (cb5[0].y - cb5[0].x) * heightmap(t0) + cb5[0].x
		// Checked before tile UV because the heightmap sample coordinates themselves depend on t3 and TESS_BLOCK_CORNER0.
		if ( hasCb5_0 && hasTex0 )
			return new InterpolantSemantic { Kind = "worldPos", Hlsl = "vWorldPosM.z", Desc = "terrain DS world position (metres, RED frame) z", Mapped = true, Need = "worldpos" };
		// Clipmap tile UV (control map / macro map UV): remaps TESS_BLOCK_CORNER0 via rect table t3
		if ( hasTex3 && ( hasCornerX || hasCornerY ) )
		{
			char c = hasCornerX ? 'x' : 'y';
			return new InterpolantSemantic { Kind = "uv", Hlsl = "i.vTextureCoords." + c, Desc = "terrain DS tile UV." + c, Mapped = true };
		}
		// World position X/Y (RED frame metres): TESS_BLOCK_SIZE0 * DomainLocation + TESS_BLOCK_CORNER0
		if ( !hasTex3 && hasCornerX && !hasCornerY )
			return new InterpolantSemantic { Kind = "worldPos", Hlsl = "vWorldPosM.x", Desc = "terrain DS world position (metres, RED frame) x", Mapped = true, Need = "worldpos" };
		if ( !hasTex3 && hasCornerY && !hasCornerX )
			return new InterpolantSemantic { Kind = "worldPos", Hlsl = "vWorldPosM.y", Desc = "terrain DS world position (metres, RED frame) y", Mapped = true, Need = "worldpos" };
		// Clipmap level index (TEXCOORD1.xy): always slice 0 in single-tile s&box terrain
		if ( hasPatchConst && !hasCornerX && !hasCornerY )
			return new InterpolantSemantic { Kind = "const", Hlsl = "0", Desc = "terrain DS clipmap level (0 in s&box)", Mapped = true };
		return ClassifyVs( n );
	}
}
