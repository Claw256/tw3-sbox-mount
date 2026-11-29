using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// ShaderModel: everything the generator knows about one traced shader (graph, parameters, targets, discards, vertex outputs).
internal sealed class GenResult
{
	public string Graph = "", Slug = "", TagHex = "", Status = "", ShaderPath = "", ExprPath = "", Error = "";
	public List<string> Notes = new();
	public List<string> Unmapped = new();
	public List<string> Approximations = new();
	public SortedSet<string> OpsSeen = new();
	public string Check = "";
	public double CheckErr = 0;
	public bool AlphaExact, ColourExact;
	public int Nodes;
}

internal sealed class GenTarget { public string Name = ""; public int Row; public ExprNode?[] W = new ExprNode?[4]; }

internal sealed class ShaderModel
{
	public string Graph = "", Mode = "";
	public uint Tag; public ulong PsKey, VsKey, DsKey;
	public bool HasDs => DsKey != 0;
	public Dictionary<string, GraphParam> Params = new();
	public SlotNamer Nm = null!;
	public IrFunction Ps = null!;
	public Tracer PsTracer = null!;
	public List<GenTarget> Targets = new();
	public List<ExprNode> Discards = new();
	public List<int> DiscardIds = new();               // interpreter SSA id of each discard condition (-1 when a constant), for the numeric self-check
	public ShaderModel? Mask;                             // the masked pass (tag 0x4023): its material alpha-test discards are folded into this shader behind F_ALPHA_TEST
	public Dictionary<(string Name, int Comp), ExprNode> VsOut = new();
	readonly Dictionary<(string, int), InterpolantSemantic> cache = new();

	public InterpolantSemantic Interp( string psName, int comp )
	{
		if ( cache.TryGetValue( (psName, comp), out var s ) ) return s;
		if ( psName.StartsWith( "SV_Position" ) )
			s = new InterpolantSemantic { Kind = "svPosition", Hlsl = "i.vPositionSs." + "xyzw"[comp], Desc = "SV_Position " + "xyzw"[comp], Mapped = true };
		else if ( psName.StartsWith( "SV_IsFrontFace" ) )
			s = new InterpolantSemantic { Kind = "frontFace", Hlsl = "( bIsFrontFace ? 1 : 0 )", Desc = "SV_IsFrontFace (i.face when S_RENDER_BACKFACES, else true)", Mapped = true, Need = "frontface" };
		else if ( VsOut.TryGetValue( (psName, comp), out var n ) ) s = HasDs ? ClassifyDs( psName, comp, n ) : ClassifyVs( n );
		else s = new InterpolantSemantic { Kind = "unknown", Desc = "no vertex output " + psName + "." + "xyzw"[comp] + ": default 0", Mapped = false };
		return cache[(psName, comp)] = s;
	}
}

