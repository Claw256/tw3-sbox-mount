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
	public readonly SortedDictionary<string, string> ConstArrayDecls = new();
	public readonly SortedDictionary<string, string> HelperDecls = new();
	public readonly SortedSet<int> TexDimRegs = new();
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

	static bool IsOpaque( ExprNode n, IrFunction? ps = null )
	{
		if ( n.K == "leaf" || n.K == "phi" ) return true;
		if ( n.K == "op" && n.S.StartsWith( "arr:" ) ) return ps is null || !ps.ConstArrays.ContainsKey( n.S[4..] );
		return false;
	}

	static IEnumerable<ExprNode> Kids( ExprNode n, Dictionary<ExprNode, string> over ) => over.ContainsKey( n ) ? Enumerable.Empty<ExprNode>() : n.K == "tex" || n.K == "op" ? n.A : Enumerable.Empty<ExprNode>();

	static bool ContainsTex( ExprNode root, int reg )
	{
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>(); st.Push( root );
		while ( st.Count > 0 ) { var n = st.Pop(); if ( !seen.Add( n ) ) continue; if ( n.K == "tex" && n.Cls == reg ) return true; foreach ( var k in n.A ) st.Push( k ); }
		return false;
	}

	public static bool HasOpaque( IEnumerable<ExprNode> roots, IrFunction? ps = null )
	{
		var over = new Dictionary<ExprNode, string>();
		foreach ( var n in Walk( roots ) ) if ( n.K == "op" && n.S == "fdiv" && n.A[0].K == "c" && n.A[0].V == 1 && ContainsTex( n.A[1], 15 ) ) over[n] = "";
		var seen = new HashSet<ExprNode>(); var st = new Stack<ExprNode>( roots );
		while ( st.Count > 0 )
		{
			var n = st.Pop(); if ( !seen.Add( n ) ) continue;
			if ( over.ContainsKey( n ) ) continue;
			if ( IsOpaque( n, ps ) ) return true;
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
		if ( s.Kind == "frontFace" ) return n.T == 'i' ? "( bIsFrontFace ? 1 : 0 )" : "( bIsFrontFace ? 1.0 : 0.0 )";
		string e = s.Hlsl;
		if ( n.T == 'i' && ( s.Kind == "const" ) ) return e;
		return e;
	}

	void EnsureTerrainControlDecl()
	{
		TexDecls["g_tControl"] = "CreateInputTexture2D( Control, Linear, 8, \"None\", \"_control\", \",0/,0/0\", Default4( 0.0, 0.0, 0.0, 1.0 ) );\n\tTexture2D g_tControl < Channel( RGBA, Box( Control ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;";
	}

	void EnsureTerrainMacroDecl()
	{
		TexDecls["g_tMacro"] = "CreateInputTexture2D( Macro, Linear, 8, \"None\", \"_macro\", \",0/,0/0\", Default4( 0.5, 0.5, 0.5, 1.0 ) );\n\tTexture2D g_tMacro < Channel( RGBA, Box( Macro ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;";
	}

	void EnsureArrayDecls( string san, string tname, string opKind )
	{
		bool normalish = tname.Contains( "normal", StringComparison.OrdinalIgnoreCase );
		string suf = normalish ? "_normal" : "_color";
		string def = normalish ? "0.50, 0.50, 1.00, 0.50" : "0.50, 0.50, 0.50, 1.00";
		for ( int slot = 0; slot < 15; slot++ )
			TexDecls[$"g_t_{san}{slot:D2}"] = $"CreateInputTexture2D( Tw3_{san}{slot}, Linear, 8, \"None\", \"{suf}{slot}\", \",0/,0/0\", Default4( {def} ) );\n\tTexture2D g_t_{san}{slot} < Channel( RGBA, Box( Tw3_{san}{slot} ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;";
		string hKey = $"arr_{opKind}_{san}";
		if ( HelperDecls.ContainsKey( hKey ) ) return;
		var h = new StringBuilder();
		if ( opKind == "sampleGrad" )
		{
			h.Append( $"\tfloat4 Tw3SampleArrGrad_{san}( float2 uv, int idx, float2 ddxUv, float2 ddyUv )\n\t{{\n\t\tswitch ( clamp( idx, 0, 14 ) )\n\t\t{{\n" );
			for ( int slot = 0; slot < 15; slot++ ) h.Append( $"\t\t\tcase {slot}: return g_t_{san}{slot}.SampleGrad( g_sSampler0, uv, ddxUv, ddyUv );\n" );
			h.Append( $"\t\t\tdefault: return g_t_{san}0.SampleGrad( g_sSampler0, uv, ddxUv, ddyUv );\n\t\t}}\n\t}}" );
		}
		else if ( opKind == "sampleLevel" )
		{
			h.Append( $"\tfloat4 Tw3SampleArrLevel_{san}( float2 uv, int idx, float lod )\n\t{{\n\t\tswitch ( clamp( idx, 0, 14 ) )\n\t\t{{\n" );
			for ( int slot = 0; slot < 15; slot++ ) h.Append( $"\t\t\tcase {slot}: return g_t_{san}{slot}.SampleLevel( g_sSampler0, uv, lod );\n" );
			h.Append( $"\t\t\tdefault: return g_t_{san}0.SampleLevel( g_sSampler0, uv, lod );\n\t\t}}\n\t}}" );
		}
		else if ( opKind == "sampleBias" )
		{
			h.Append( $"\tfloat4 Tw3SampleArrBias_{san}( float2 uv, int idx, float bias )\n\t{{\n\t\tswitch ( clamp( idx, 0, 14 ) )\n\t\t{{\n" );
			for ( int slot = 0; slot < 15; slot++ ) h.Append( $"\t\t\tcase {slot}: return g_t_{san}{slot}.SampleBias( g_sSampler0, uv, bias );\n" );
			h.Append( $"\t\t\tdefault: return g_t_{san}0.SampleBias( g_sSampler0, uv, bias );\n\t\t}}\n\t}}" );
		}
		else
		{
			h.Append( $"\tfloat4 Tw3SampleArr_{san}( float2 uv, int idx )\n\t{{\n\t\tswitch ( clamp( idx, 0, 14 ) )\n\t\t{{\n" );
			for ( int slot = 0; slot < 15; slot++ ) h.Append( $"\t\t\tcase {slot}: return Tex2DS( g_t_{san}{slot}, g_sSampler0, uv );\n" );
			h.Append( $"\t\t\tdefault: return Tex2DS( g_t_{san}0, g_sSampler0, uv );\n\t\t}}\n\t}}" );
		}
		HelperDecls[hKey] = h.ToString();
	}

	string TexText( ExprNode n )
	{
		string comp = "rgba"[(int)n.V].ToString();
		if ( !m.Nm.TexNames.TryGetValue( n.Cls, out var tname ) )
		{
			// Terrain global textures: t5 = control map (U32 load), t3 = macro colour map (2D sample)
			if ( m.HasDs && n.Cls == 5 && n.S == "load" )
			{
				string key5 = $"t5|load|{string.Join( ",", n.A.Select( a => a.Id ) )}";
				if ( !sampleVar.TryGetValue( key5, out var sv5 ) )
				{
					var a = n.A.Select( k => txt[k] ).ToList();
					if ( a.Count >= 3 )
					{
						EnsureTerrainControlDecl();
						sv5 = prefix + "iCtrl" + ++smp;
						Body.Append( $"\t\tfloat4 {sv5}_raw = g_tControl.Load( int3( {a[1]}, {a[2]}, {a[0]} ) );\n" );
						Body.Append( $"\t\tint {sv5} = (int)round( {sv5}_raw.r * 255.0 ) | ( (int)round( {sv5}_raw.g * 255.0 ) << 8 );\n" );
						sampleVar[key5] = sv5;
					}
					else { sampleVar[key5] = ""; return "0"; }
				}
				return sv5.Length == 0 ? "0" : sv5;
			}
			if ( m.HasDs && n.Cls == 3 && n.S == "sample" )
			{
				string key3 = $"t3|sample|{string.Join( ",", n.A.Select( a => a.Id ) )}";
				if ( !sampleVar.TryGetValue( key3, out var sv3 ) )
				{
					var a = n.A.Select( k => txt[k] ).ToList();
					if ( a.Count >= 2 )
					{
						EnsureTerrainMacroDecl();
						sv3 = prefix + "vS" + ++smp;
						Body.Append( $"\t\tfloat4 {sv3} = Tex2DS( g_tMacro, g_sSampler0, float2( {a[0]}, {a[1]} ) );\n" );
						sampleVar[key3] = sv3;
					}
					else { sampleVar[key3] = ""; return "1.0"; }
				}
				return sv3.Length == 0 ? "1.0" : sv3 + "." + comp;
			}
			// textures that are not material parameters (best-fit normal LUT, dither, shadow maps ...)
			if ( Strict.Contains( n ) ) Approx.Add( $"global texture t{n.Cls} ({n.S}) replaced by 1.0" );
			return "1.0";
		}
		m.Params.TryGetValue( tname, out var gp );
		var san = GenSanitize( tname );
		bool isCube = gp is not null && gp.Kind == 'x';
		bool isArr = gp is not null && gp.Kind == 'a';
		string key = $"{n.Cls}|{n.S}|{string.Join( ",", n.A.Select( a => a.Id ) )}";
		if ( !sampleVar.TryGetValue( key, out var sv ) )
		{
			var a = n.A.Select( k => txt[k] ).ToList();
			string call;
			bool ok = true;
			if ( isCube )
			{
				switch ( n.S )
				{
					case "sample":
						if ( a.Count == 3 ) call = $"g_t_{san}.Sample( g_sSampler0, float3( {a[0]}, {a[1]}, {a[2]} ) )";
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					case "sampleLevel":
						if ( a.Count == 4 ) call = $"g_t_{san}.SampleLevel( g_sSampler0, float3( {a[0]}, {a[1]}, {a[2]} ), {a[3]} )";
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					case "sampleBias":
						if ( a.Count == 4 ) call = $"g_t_{san}.SampleBias( g_sSampler0, float3( {a[0]}, {a[1]}, {a[2]} ), {a[3]} )";
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					case "sampleGrad":
						if ( a.Count == 9 ) call = $"g_t_{san}.SampleGrad( g_sSampler0, float3( {a[0]}, {a[1]}, {a[2]} ), float3( {a[3]}, {a[4]}, {a[5]} ), float3( {a[6]}, {a[7]}, {a[8]} ) )";
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					default:
						call = "float4( 1, 1, 1, 1 )"; ok = false; break;
				}
				if ( !ok ) { Approx.Add( $"cube texture '{tname}' access '{n.S}' with {a.Count} coordinates is not supported: replaced by 1.0" ); sampleVar[key] = ""; return "1.0"; }
				sv = prefix + "vS" + ++smp;
				Body.Append( "\t\tfloat4 " ).Append( sv ).Append( " = " ).Append( call ).Append( ";\n" );
				sampleVar[key] = sv;
				TexDecls["g_t_" + san] = $"CreateInputTextureCube( Tw3_{san}, Linear, 8, \"None\", \"_cube\", \",0/,0/0\", Default4( 0.50, 0.50, 0.50, 1.00 ) );\n\tTextureCube g_t_{san} < Channel( RGBA, Box( Tw3_{san} ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;";
			}
			else if ( isArr )
			{
				switch ( n.S )
				{
					case "sampleGrad":
						if ( a.Count == 7 ) { EnsureArrayDecls( san, tname, "sampleGrad" ); call = $"Tw3SampleArrGrad_{san}( float2( {a[0]}, {a[1]} ), (int)round( {a[2]} ), float2( {a[3]}, {a[4]} ), float2( {a[5]}, {a[6]} ) )"; }
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					case "sample":
						if ( a.Count == 3 ) { EnsureArrayDecls( san, tname, "sample" ); call = $"Tw3SampleArr_{san}( float2( {a[0]}, {a[1]} ), (int)round( {a[2]} ) )"; }
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					case "sampleLevel":
						if ( a.Count == 4 ) { EnsureArrayDecls( san, tname, "sampleLevel" ); call = $"Tw3SampleArrLevel_{san}( float2( {a[0]}, {a[1]} ), (int)round( {a[2]} ), {a[3]} )"; }
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					case "sampleBias":
						if ( a.Count == 4 ) { EnsureArrayDecls( san, tname, "sampleBias" ); call = $"Tw3SampleArrBias_{san}( float2( {a[0]}, {a[1]} ), (int)round( {a[2]} ), {a[3]} )"; }
						else { call = "float4( 1, 1, 1, 1 )"; ok = false; }
						break;
					default:
						call = "float4( 1, 1, 1, 1 )"; ok = false; break;
				}
				if ( !ok ) { Approx.Add( $"texture array '{tname}' access '{n.S}' with {a.Count} coordinates is not supported: replaced by 1.0" ); sampleVar[key] = ""; return "1.0"; }
				sv = prefix + "vS" + ++smp;
				Body.Append( "\t\tfloat4 " ).Append( sv ).Append( " = " ).Append( call ).Append( ";\n" );
				sampleVar[key] = sv;
			}
			else
			{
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
					case "load":
						if ( a.Count >= 3 ) call = $"g_t_{san}.Load( int3( {a[1]}, {a[2]}, {a[0]} ) )";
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
			case "bfrev": return $"(int)reversebits( (uint){A0()} )";
			case "texdim":
			{
				int reg = n.Cls, comp = (int)n.V;
				if ( m.HasDs && reg == 5 )
				{
					EnsureTerrainControlDecl();
					TexDimRegs.Add( reg );
					return comp == 0 ? "(int)uDimW_t5" : "(int)uDimH_t5";
				}
				if ( m.Nm.TexNames.ContainsKey( reg ) )
				{
					TexDimRegs.Add( reg );
					return comp == 0 ? $"(int)uDimW_t{reg}" : $"(int)uDimH_t{reg}";
				}
				Approx.Add( $"texture dimension query on unmapped t{reg} replaced by 256" );
				return "256";
			}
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
		if ( s.StartsWith( "arr:" ) )
		{
			var aname = s[4..];
			if ( m.Ps.ConstArrays.TryGetValue( aname, out var vals ) )
			{
				var san = GenSanitize( aname );
				ConstArrayDecls[san] = $"static const float g_arr_{san}[{vals.Length}] = {{ {string.Join( ", ", vals.Select( v => GenPlain( v ) ) )} }};";
				return $"g_arr_{san}[ clamp( {A0()}, 0, {vals.Length - 1} ) ]";
			}
		}
		if ( s.StartsWith( "cb" ) && s.EndsWith( "row" ) && int.TryParse( s[2..^3], out var cbCls ) && n.A.Length >= 2 )
		{
			var gn = $"g_vTw3_cb{cbCls}";
			InputDecls[gn] = $"float4 {gn}[64];";
			string comp = "xyzw"[(int)n.A[1].V].ToString();
			return $"{gn}[ clamp( {A0()}, 0, 63 ) ].{comp}";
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
			if ( n.K == "leaf" || n.K == "phi" ) return true;
			if ( n.K == "op" && n.S.StartsWith( "arr:" ) && !m.Ps.ConstArrays.ContainsKey( n.S[4..] ) ) return true;
			if ( n.K == "in" && !m.Interp( n.S, (int)n.V ).Mapped ) return true;
			if ( n.K == "cb" && n.Cls != m.Nm.MaterialCb && !ConstantMap.IsKnown( n.Cls, n.R, (int)n.V ) ) return true;
			if ( n.K == "tex" && !m.Nm.TexNames.ContainsKey( n.Cls ) && !( m.HasDs && ( n.Cls == 3 || n.Cls == 5 ) ) ) return true;
			if ( n.K == "tex" && m.Nm.TexNames.TryGetValue( n.Cls, out var tn ) && m.Params.TryGetValue( tn, out var gp ) && gp.Kind != 't' && gp.Kind != 'x' && gp.Kind != 'a' ) return true;
			foreach ( var k in n.A ) st.Push( k );
		}
		return false;
	}
}
