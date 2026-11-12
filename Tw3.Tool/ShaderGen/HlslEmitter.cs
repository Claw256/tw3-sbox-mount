using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// HlslEmitter: expression DAG -> straight-line s&box HLSL (leaves, operations, temporaries).
internal sealed class HlslEmitter
{
	readonly ShaderModel m;
	readonly Dictionary<ExprNode, string> over = new();
	readonly Dictionary<ExprNode, int> uses = new();
	readonly Dictionary<ExprNode, string> txt = new();
	readonly Dictionary<ExprNode, int> sz = new();
	readonly Dictionary<string, string> sampleVar = new();
	readonly HashSet<ExprNode> visited = new();
	public readonly StringBuilder Body = new();
	public readonly HashSet<string> Need = new();
	public readonly SortedDictionary<string, string> InputDecls = new();    // sorted by HLSL name
	public readonly SortedDictionary<string, string> TexDecls = new();
	public readonly SortedSet<string> Approx = new();
	public readonly SortedSet<string> Unmapped = new();
	public readonly SortedSet<string> OpsSeen = new();
	public readonly SortedSet<string> InterpsUsed = new();
	public HashSet<ExprNode> Strict = new();
	public bool UsesSceneZ;
	int tmp, smp;
	readonly Dictionary<string, string> nameOwner = new();
	readonly string prefix;

	public HlslEmitter( ShaderModel model, string namePrefix = "" ) { m = model; prefix = namePrefix; }

	static bool IsOpaque( ExprNode n ) => n.K == "leaf" || n.K == "phi" || n.K == "op" && ( n.S.StartsWith( "arr:" ) || n.S.EndsWith( "row" ) && n.S.StartsWith( "cb" ) );

	static IEnumerable<ExprNode> Kids( ExprNode n, Dictionary<ExprNode, string> over ) => over.ContainsKey( n ) ? Enumerable.Empty<ExprNode>() : n.K == "tex" || n.K == "op" ? n.A : Enumerable.Empty<ExprNode>();

	static bool ContainsTex( ExprNode root, int reg )
	{
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>(); st.Push( root );
		while ( st.Count > 0 ) { var n = st.Pop(); if ( !seen.Add( n ) ) continue; if ( n.K == "tex" && n.Cls == reg ) return true; foreach ( var k in n.A ) st.Push( k ); }
		return false;
	}

	public static bool HasOpaque( IEnumerable<ExprNode> roots )
	{
		var over = new Dictionary<ExprNode, string>();
		foreach ( var n in Walk( roots ) ) if ( n.K == "op" && n.S == "fdiv" && n.A[0].K == "c" && n.A[0].V == 1 && ContainsTex( n.A[1], 15 ) ) over[n] = "";
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>( roots );
		while ( st.Count > 0 )
		{
			var n = st.Pop(); if ( !seen.Add( n ) ) continue;
			if ( over.ContainsKey( n ) ) continue;
			if ( IsOpaque( n ) ) return true;
			foreach ( var k in n.A ) st.Push( k );
		}
		return false;
	}

	/// <summary>Emit statements for the roots (in order); afterwards Text( root ) gives the expression for each.</summary>
	public void Plan( IEnumerable<ExprNode> roots )
	{
		var rl = roots.ToList();
		// scene depth: 1 / ( linearisation of a read of t15 ) is the scene's view-space z
		foreach ( var n in Walk( rl ) )
			if ( n.K == "op" && n.S == "fdiv" && n.A[0].K == "c" && n.A[0].V == 1 && ContainsTex( n.A[1], 15 ) ) { over[n] = "flSceneZ"; UsesSceneZ = true; }
		// use counts
		var order = new List<ExprNode>(); var seen = new HashSet<ExprNode>();
		void Visit( ExprNode n ) { if ( !seen.Add( n ) ) return; foreach ( var k in Kids( n, over ) ) Visit( k ); order.Add( n ); }
		foreach ( var r in rl ) Visit( r );
		foreach ( var n in order ) foreach ( var k in Kids( n, over ) ) uses[k] = uses.GetValueOrDefault( k ) + 1;
		foreach ( var r in rl ) uses[r] = uses.GetValueOrDefault( r ) + 1;
		foreach ( var n in order ) Emit( n );
	}

	public string Text( ExprNode n ) => txt[n];

	void Emit( ExprNode n )
	{
		if ( !visited.Add( n ) ) return;
		string t;
		int size = 1;
		if ( over.TryGetValue( n, out var ov ) ) { txt[n] = ov; sz[n] = 1; return; }
		switch ( n.K )
		{
			case "c": t = GenNum( n.V, n.T ); break;
			case "cb": t = CbText( n ); break;
			case "in": t = InText( n ); break;
			case "tex": t = TexText( n ); break;
			case "leaf": case "phi":
				Approx.Add( $"opaque value '{( n.K == "phi" ? "unresolved phi" : n.S )}' replaced by 0" ); t = GenZero( n.T ); break;
			default:
			{
				var a = n.A.Select( k => txt[k] ).ToList();
				foreach ( var k in n.A ) size += sz[k];
				t = OpText( n, a );
				break;
			}
		}
		sz[n] = size;
		bool named = n.K == "op" && ( uses.GetValueOrDefault( n ) > 1 || size > 20 );
		if ( named )
		{
			var nmx = prefix + ( n.T == 'i' ? "iT" : n.T == 'b' ? "bT" : "flT" ) + ++tmp;
			Body.Append( "\t\t" ).Append( GenType( n.T ) ).Append( ' ' ).Append( nmx ).Append( " = " ).Append( t ).Append( ";\n" );
			txt[n] = nmx; sz[n] = 1;
		}
		else txt[n] = t;
	}

	// ---------------------------------------------------------------------------------------------------- leaves

	string ParamName( ExprNode n )
	{
		return m.Nm.RowNames.TryGetValue( n.R, out var nm ) ? nm : "cb4_row" + n.R;
	}

	string CbText( ExprNode n )
	{
		string comp = "xyzw"[(int)n.V].ToString();
		string e;
		if ( n.Cls == m.Nm.MaterialCb )
		{
			var name = ParamName( n );
			m.Params.TryGetValue( name, out var gp );
			int mask = m.Nm.RowComps.GetValueOrDefault( n.R );
			bool scalar = gp is not null ? gp.Kind == 's' : mask == 1;
			var san = GenSanitize( name );
			if ( nameOwner.TryGetValue( san, out var other ) && other != name ) Approx.Add( $"parameters '{other}' and '{name}' map to the same HLSL name g_*_{san}" );
			nameOwner[san] = name;
			if ( scalar )
			{
				double d = gp?.Default[0] ?? 1;
				InputDecls["g_fl_" + san] = $"float g_fl_{san} < Default( {GenPlain( d )} ); Range( -1000, 1000 ); UiGroup( \"Material\" ); >;";
				e = "g_fl_" + san;
			}
			else
			{
				var d = gp?.Default ?? new double[] { 0, 0, 0, 0 };
				InputDecls["g_v_" + san] = $"float4 g_v_{san} < Default4( {GenPlain( d[0] )}, {GenPlain( d[1] )}, {GenPlain( d[2] )}, {GenPlain( d[3] )} ); UiGroup( \"Material\" ); >;";
				e = "g_v_" + san + "." + comp;
			}
			if ( gp is null ) Approx.Add( $"parameter '{name}' is not declared by the graph (default {( scalar ? "1" : "0" )} assumed)" );
		}
		else e = GlobalText( n, comp );
		return n.T == 'i' ? "asint( " + e + " )" : e;
	}

	string GlobalText( ExprNode n, string comp )
	{
		int cls = n.Cls, row = n.R;
		var g = ConstantMap.Find( cls, row, comp[0] );
		if ( g is not null )
		{
			if ( g.DeclName is not null ) InputDecls[g.DeclName] = g.Decl!;
			if ( g.Need.Length > 0 ) Need.Add( g.Need );
			return g.Expr.Replace( "{c}", comp );
		}
		var gn = $"g_vTw3_cb{cls}_{row}";
		var def = ConstantMap.UnmappedDefaults.GetValueOrDefault( (cls, row), ConstantMap.ZeroDefault );
		InputDecls[gn] = $"float4 {gn} < Default4( {def} ); UiGroup( \"Tw3 unmapped globals\" ); >;";
		Unmapped.Add( $"global cb{cls}[{row}] (input {gn}, default {def})" );
		Approx.Add( $"global cb{cls}[{row}].{comp} is not mapped to an s&box value (input {gn})" );
		return gn + "." + comp;
	}

	string InText( ExprNode n )
	{
		int comp = (int)n.V;
		var s = m.Interp( n.S, comp );
		InterpsUsed.Add( $"{n.S}.{"xyzw"[comp]} = {s.Desc}" );
		if ( s.Need.Length > 0 ) Need.Add( s.Need );
		if ( !s.Mapped ) { Unmapped.Add( $"{n.S}.{"xyzw"[comp]}: {s.Desc}" ); Approx.Add( $"interpolant {n.S}.{"xyzw"[comp]} unmapped: {s.Desc}" ); }
		if ( s.Kind == "frontFace" ) return n.T == 'i' ? "1" : "1.0";
		string e = s.Hlsl;
		if ( n.T == 'i' && ( s.Kind == "const" ) ) return e;
		return e;
	}

	string TexText( ExprNode n )
	{
		string comp = "rgba"[(int)n.V].ToString();
		if ( !m.Nm.TexNames.TryGetValue( n.Cls, out var tname ) )
		{
			// textures that are not material parameters (best-fit normal LUT, dither, shadow maps ...)
			if ( Strict.Contains( n ) ) Approx.Add( $"global texture t{n.Cls} ({n.S}) replaced by 1.0" );
			return "1.0";
		}
		m.Params.TryGetValue( tname, out var gp );
		var san = GenSanitize( tname );
		if ( gp is not null && gp.Kind != 't' ) { Approx.Add( $"texture parameter '{tname}' is a {( gp.Kind == 'x' ? "cube map" : "texture array" )}: not supported, replaced by 0.5" ); return "0.5"; }
		string key = $"{n.Cls}|{n.S}|{string.Join( ",", n.A.Select( a => a.Id ) )}";
		if ( !sampleVar.TryGetValue( key, out var sv ) )
		{
			var a = n.A.Select( k => txt[k] ).ToList();
			string call;
			bool ok = true;
			switch ( n.S )
			{
				case "sample":
					if ( a.Count == 2 ) call = $"Tex2DS( g_t_{san}, g_sSampler0, float2( {a[0]}, {a[1]} ) )";
					else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
					break;
				case "sampleLevel":
					if ( a.Count == 3 ) call = $"g_t_{san}.SampleLevel( g_sSampler0, float2( {a[0]}, {a[1]} ), {a[2]} )";
					else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
					break;
				case "sampleBias":
					if ( a.Count == 3 ) call = $"g_t_{san}.SampleBias( g_sSampler0, float2( {a[0]}, {a[1]} ), {a[2]} )";
					else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
					break;
				case "sampleGrad":
					if ( a.Count == 6 ) call = $"g_t_{san}.SampleGrad( g_sSampler0, float2( {a[0]}, {a[1]} ), float2( {a[2]}, {a[3]} ), float2( {a[4]}, {a[5]} ) )";
					else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
					break;
				default:
					call = "float4( 1, 1, 1, 1 )"; ok = false; break;
			}
			if ( !ok ) { Approx.Add( $"texture '{tname}' access '{n.S}' with {a.Count} coordinates is not supported: replaced by 1.0" ); sv = null!; sampleVar[key] = ""; return "1.0"; }
			sv = prefix + "vS" + ++smp;
			Body.Append( "\t\tfloat4 " ).Append( sv ).Append( " = " ).Append( call ).Append( ";\n" );
			sampleVar[key] = sv;
			bool normalish = tname.Contains( "normal", StringComparison.OrdinalIgnoreCase );
			TexDecls["g_t_" + san] = $"CreateInputTexture2D( Tw3_{san}, Linear, 8, \"None\", \"{( normalish ? "_normal" : "_color" )}\", \",0/,0/0\", Default4( {( normalish ? "0.50, 0.50, 1.00, 0.50" : "0.50, 0.50, 0.50, 1.00" )} ) );\n\tTexture2D g_t_{san} < Channel( RGBA, Box( Tw3_{san} ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;";
		}
		if ( sv.Length == 0 ) return "1.0";
		return sv + "." + comp;
	}

	// ---------------------------------------------------------------------------------------------------- operations

	string OpText( ExprNode n, List<string> a )
	{
		OpsSeen.Add( n.S );
		string A0() => a[0];
		string A1() => a[1];
		var s = n.S;
		char t0 = n.A.Length > 0 ? n.A[0].T : 'f';
		switch ( s )
		{
			case "fadd": return $"( {A0()} + {A1()} )";
			case "fsub": return $"( {A0()} - {A1()} )";
			case "fmul": return $"( {A0()} * {A1()} )";
			case "fdiv": return $"( {A0()} / {A1()} )";
			case "frem": return $"fmod( {A0()}, {A1()} )";
			case "neg": return $"( -{A0()} )";
			case "pow": return $"pow( {A0()}, {A1()} )";
			case "sat": return $"saturate( {A0()} )";
			case "abs": case "sqrt": case "rsqrt": case "exp2": case "log2": case "floor": case "ceil": case "round":
			case "sin": case "cos": case "tan": case "asin": case "acos": case "atan": case "sinh": case "cosh": case "tanh":
			case "max": case "min":
				return $"{s}( {string.Join( ", ", a )} )";
			case "frac": return $"frac( {A0()} )";
			case "ftrunc": return $"trunc( {A0()} )";
			case "ddx": case "ddy": return $"{s}( {A0()} )";
			case "select": return $"( {a[0]} ? {a[1]} : {a[2]} )";
			case "olt": return $"( {A0()} < {A1()} )";
			case "ogt": return $"( {A0()} > {A1()} )";
			case "oge": return $"( {A0()} >= {A1()} )";
			case "ole": return $"( {A0()} <= {A1()} )";
			case "oeq": return $"( {A0()} == {A1()} )";
			case "one": return $"( {A0()} != {A1()} )";
			case "une": return $"( {A0()} != {A1()} )";
			case "ueq": return $"( {A0()} == {A1()} )";
			case "ord": return $"( !isnan( {A0()} ) && !isnan( {A1()} ) )";
			case "uno": return $"( isnan( {A0()} ) || isnan( {A1()} ) )";
			case "ult": return $"( !( {A0()} >= {A1()} ) )";
			case "ugt": return $"( !( {A0()} <= {A1()} ) )";
			case "uge": return $"( !( {A0()} < {A1()} ) )";
			case "ule": return $"( !( {A0()} > {A1()} ) )";
			case "i:eq": return $"( {A0()} == {A1()} )";
			case "i:ne": return $"( {A0()} != {A1()} )";
			case "i:slt": return $"( {A0()} < {A1()} )";
			case "i:sle": return $"( {A0()} <= {A1()} )";
			case "i:sgt": return $"( {A0()} > {A1()} )";
			case "i:sge": return $"( {A0()} >= {A1()} )";
			case "i:ult": return $"( (uint){A0()} < (uint){A1()} )";
			case "i:ule": return $"( (uint){A0()} <= (uint){A1()} )";
			case "i:ugt": return $"( (uint){A0()} > (uint){A1()} )";
			case "i:uge": return $"( (uint){A0()} >= (uint){A1()} )";
			case "add": return $"( {A0()} + {A1()} )";
			case "sub": return $"( {A0()} - {A1()} )";
			case "mul": return $"( {A0()} * {A1()} )";
			case "sdiv": return $"( {A0()} / {A1()} )";
			case "srem": return $"( {A0()} % {A1()} )";
			case "udiv": return $"(int)( (uint){A0()} / (uint){A1()} )";
			case "urem": return $"(int)( (uint){A0()} % (uint){A1()} )";
			case "and": return n.T == 'b' ? $"( {A0()} && {A1()} )" : $"( {A0()} & {A1()} )";
			case "or": return n.T == 'b' ? $"( {A0()} || {A1()} )" : $"( {A0()} | {A1()} )";
			case "xor": return n.T == 'b' ? $"( {A0()} != {A1()} )" : $"( {A0()} ^ {A1()} )";
			case "shl": return $"( {A0()} << {A1()} )";
			case "lshr": return $"(int)( (uint){A0()} >> {A1()} )";
			case "ashr": return $"( {A0()} >> {A1()} )";
			case "imax": return $"max( {A0()}, {A1()} )";
			case "imin": return $"min( {A0()}, {A1()} )";
			case "umax": return $"(int)max( (uint){A0()}, (uint){A1()} )";
			case "umin": return $"(int)min( (uint){A0()}, (uint){A1()} )";
			case "imad": return $"( {a[0]} * {a[1]} + {a[2]} )";
			case "umad": return $"(int)( (uint){a[0]} * (uint){a[1]} + (uint){a[2]} )";
			case "countbits": return $"(int)countbits( (uint){A0()} )";
			case "firstbitlo": return $"(int)firstbitlow( (uint){A0()} )";
			case "firstbithi": return $"(int)firstbithigh( (uint){A0()} )";
			case "uitofp": return t0 == 'b' ? $"( {A0()} ? 1.0 : 0.0 )" : $"( (float)(uint){A0()} )";
			case "sitofp": return t0 == 'b' ? $"( {A0()} ? 1.0 : 0.0 )" : $"( (float){A0()} )";
			case "fptosi": return $"(int)( {A0()} )";
			case "fptoui": return $"(int)(uint)( {A0()} )";
			case "f2bits": return $"asint( {A0()} )";
			case "bits2f": return $"asfloat( {A0()} )";
			case "zext": return t0 == 'b' ? $"( {A0()} ? 1 : 0 )" : A0();
			case "sext": return t0 == 'b' ? $"( {A0()} ? -1 : 0 )" : A0();
			case "trunc": return n.T == 'b' ? $"( ( {A0()} & 1 ) != 0 )" : A0();
			case "mov": return A0();
		}
		Approx.Add( $"operation '{s}' is not supported by the generator: replaced by 0" );
		return GenZero( n.T );
	}
}

internal static class ExprApproximation
{
	/// <summary>True when the expression reaches something the generator replaces by a default: opaque values, unmapped interpolants or globals, non-parameter textures other than scene depth.</summary>
	internal static bool GenLeavesApproximate( ShaderModel m, IEnumerable<ExprNode> roots )
	{
		var skip = new HashSet<ExprNode>();
		foreach ( var n in Walk( roots ) ) if ( n.K == "op" && n.S == "fdiv" && n.A[0].K == "c" && n.A[0].V == 1 && Walk( new[] { n.A[1] } ).Any( x => x.K == "tex" && x.Cls == 15 ) ) skip.Add( n );
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>( roots );
		while ( st.Count > 0 )
		{
			var n = st.Pop();
			if ( !seen.Add( n ) || skip.Contains( n ) ) continue;
			if ( n.K == "leaf" || n.K == "phi" || n.K == "op" && ( n.S.StartsWith( "arr:" ) || n.S.StartsWith( "cb" ) && n.S.EndsWith( "row" ) ) ) return true;
			if ( n.K == "in" && !m.Interp( n.S, (int)n.V ).Mapped ) return true;
			if ( n.K == "cb" && n.Cls != m.Nm.MaterialCb && !ConstantMap.IsKnown( n.Cls, n.R, (int)n.V ) ) return true;
			if ( n.K == "tex" && !m.Nm.TexNames.ContainsKey( n.Cls ) ) return true;
			if ( n.K == "tex" && m.Params.TryGetValue( m.Nm.TexNames[n.Cls], out var gp ) && gp.Kind != 't' ) return true;
			foreach ( var k in n.A ) st.Push( k );
		}
		return false;
	}
}
