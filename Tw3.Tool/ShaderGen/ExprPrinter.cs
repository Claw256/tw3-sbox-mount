using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// ExprPrinter: readable text form of expression DAGs (shader-alpha / shader-dump output) and the slot namer that supplies parameter and texture names.
internal sealed class SlotNamer
{
	public Dictionary<int, string> RowNames = new();   // cb4 row -> constant parameter name
	public Dictionary<int, string> TexNames = new();   // texture register -> parameter name
	public Dictionary<int, int> RowComps = new();      // row -> bitmask of components read anywhere
	public int MaterialCb = 4;

	public string Leaf( ExprNode n )
	{
		switch ( n.K )
		{
			case "cb":
			{
				var comp = "xyzw"[(int)n.V];
				if ( n.Cls == MaterialCb && RowNames.TryGetValue( n.R, out var nm ) )
					return RowComps.GetValueOrDefault( n.R ) == 1 ? nm : nm + "." + comp;
				return $"global(cb{n.Cls}[{n.R}].{comp})";
			}
			case "in": return $"in.{n.S}.{"xyzw"[(int)n.V]}";
			case "leaf": return n.S == "loop" ? $"loop#{n.R}" : $"{n.S}#{n.R}";
		}
		return "?";
	}

	public string Tex( ExprNode n )
	{
		var tn = TexNames.TryGetValue( n.Cls, out var s ) ? s : $"global_tex(t{n.Cls})";
		string comp = "rgba"[(int)n.V].ToString();
		var k = n.S switch { "sampleCmp" => "cmp", "load" => "load", "sampleLevel" => "lod", "sampleBias" => "bias", "sampleGrad" => "grad", _ => "" };
		return tn + ( k.Length > 0 ? "[" + k + "]" : "" ) + "." + comp;
	}
}

internal sealed class ExprPrinter
{
	readonly SlotNamer nm;
	readonly Dictionary<ExprNode, string> names = new();
	public List<(string Name, ExprNode Node)> Defs = new();
	HashSet<ExprNode> named = new();
	readonly Dictionary<ExprNode, int> inl = new();
	readonly int limit;
	ExprNode? defining;

	public ExprPrinter( SlotNamer n, int limit ) { nm = n; this.limit = limit; }

	static IEnumerable<ExprNode> Kids( ExprNode n ) => n.K == "tex" || n.K == "op" || n.K == "phi" ? n.A : Enumerable.Empty<ExprNode>();

	public void Plan( IEnumerable<ExprNode> roots )
	{
		var order = new List<ExprNode>(); var seen = new HashSet<ExprNode>();
		void Visit( ExprNode n ) { if ( !seen.Add( n ) ) return; foreach ( var k in Kids( n ) ) Visit( k ); order.Add( n ); }
		foreach ( var r in roots ) Visit( r );
		var uses = new Dictionary<ExprNode, int>();
		foreach ( var n in order ) foreach ( var k in Kids( n ) ) uses[k] = uses.GetValueOrDefault( k ) + 1;
		var rootSet = roots.ToHashSet();
		foreach ( var n in order )
		{
			int size = 1;
			foreach ( var k in Kids( n ) ) size += named.Contains( k ) || k.K is "c" or "cb" or "in" or "leaf" ? 1 : inl[k];
			bool leafish = n.K is "c" or "cb" or "in" or "leaf";
			bool multi = uses.GetValueOrDefault( n ) > 1 && size > 4 && !leafish;
			if ( !leafish && ( multi || size > limit ) && !rootSet.Contains( n ) || n.K == "tex" && uses.GetValueOrDefault( n ) > 1 && n.A.Any( a => !( a.K is "c" or "in" ) ) ) { named.Add( n ); size = 1; }
			inl[n] = size;
		}
		int idx = 1;
		foreach ( var n in order ) if ( named.Contains( n ) ) { names[n] = "t" + idx++; Defs.Add( (names[n], n) ); }
	}

	static int Prec( ExprNode n ) => n.K != "op" ? 9 : n.S switch
	{
		"select" => 1,
		"olt" or "ogt" or "oge" or "ole" or "oeq" or "one" or "ult" or "ugt" or "uge" or "ule" or "ueq" or "une" or "i:eq" or "i:ne" or "i:slt" or "i:sle" or "i:sgt" or "i:sge" or "i:ult" or "i:ule" or "i:ugt" or "i:uge" => 2,
		"fadd" or "fsub" or "add" or "sub" => 3,
		"fmul" or "fdiv" or "mul" or "and" or "or" or "xor" or "shl" or "lshr" or "ashr" or "sdiv" or "udiv" => 4,
		"neg" => 5,
		_ => 9,
	};

	public string Define( string name ) { var n = Defs.First( d => d.Name == name ).Node; defining = n; var s = E( n, 0 ); defining = null; return s; }
	public string Root( ExprNode n ) { defining = n; var s = E( n, 0 ); defining = null; return s; }

	string E( ExprNode n, int ctx )
	{
		if ( n != defining && names.TryGetValue( n, out var nn ) ) return nn;
		var save = defining; defining = null; // children of the node being defined may be named
		string s;
		int p = Prec( n );
		switch ( n.K )
		{
			case "c": s = n.T == 'b' ? ( n.V != 0 ? "true" : "false" ) : Num( n.V ); if ( n.V < 0 ) p = 5; break;
			case "cb": case "in": case "leaf": s = nm.Leaf( n ); break;
			case "tex":
			{
				var coords = n.A.Length == 0 ? "" : "@(" + string.Join( ", ", n.A.Select( a => E( a, 0 ) ) ) + ")";
				s = nm.Tex( n ) + coords; break;
			}
			case "phi": s = "phi{" + string.Join( " | ", n.S.Split( ',' ).Select( ( b, i ) => b + ":" + E( n.A[i], 0 ) ) ) + "}"; break;
			default:
				if ( n.S == "select" ) s = $"{E( n.A[0], 2 )} ? {E( n.A[1], 1 )} : {E( n.A[2], 1 )}";
				else if ( n.S is "fadd" or "add" ) s = $"{E( n.A[0], 3 )} + {E( n.A[1], 3 )}";
				else if ( n.S is "fsub" or "sub" ) s = $"{E( n.A[0], 3 )} - {E( n.A[1], 4 )}";
				else if ( n.S is "fmul" or "mul" ) s = $"{E( n.A[0], 4 )} * {E( n.A[1], 4 )}";
				else if ( n.S is "fdiv" or "sdiv" or "udiv" ) s = $"{E( n.A[0], 4 )} / {E( n.A[1], 5 )}";
				else if ( n.S == "neg" ) s = "-" + E( n.A[0], 5 );
				else if ( n.S is "and" or "or" or "xor" or "shl" or "lshr" or "ashr" ) s = $"{E( n.A[0], 4 )} {n.S} {E( n.A[1], 5 )}";
				else if ( Prec( n ) == 2 ) { var sym = n.S.Replace( "i:", "" ) switch { "olt" or "ult" or "slt" => "<", "ogt" or "ugt" or "sgt" => ">", "oge" or "uge" or "sge" => ">=", "ole" or "ule" or "sle" => "<=", "oeq" or "ueq" or "eq" => "==", _ => "!=" }; s = $"{E( n.A[0], 3 )} {sym} {E( n.A[1], 3 )}"; }
				else s = n.S + "(" + string.Join( ", ", n.A.Select( a => E( a, 0 ) ) ) + ")";
				break;
		}
		defining = save;
		return p < ctx ? "(" + s + ")" : s;
	}
}

internal static class ExprText
{
	internal static string Num( double v )
	{
		var f = (float)v;
		if ( float.IsInfinity( f ) ) return f > 0 ? "inf" : "-inf";
		if ( float.IsNaN( f ) ) return "nan";
		return f.ToString( "0.#######", Inv );
	}
}
