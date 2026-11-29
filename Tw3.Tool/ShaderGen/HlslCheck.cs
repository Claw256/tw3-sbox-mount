using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

// Offline HLSL compile gate for generated shaders (docs\SHADERGEN_HLSLCHECK.md).
// Extracts the PS block of each .shader, wraps it in a generic stub prelude standing in for s&box's pixel.hlsl, and compiles
// it with the Windows SDK's dxc. This is dxc front-end semantics with stubs, not s&box's compiler.
//   Tw3.Tool shader-gen-hlsl-check <dir> [--keep <outdir>]
// Exit codes: 0 all pass, 1 any FAIL or no shaders found, 2 usage error, missing directory or no dxc.
static class HlslCheck
{
	const int MaxTextures = 64;

	// Stand-ins for the s&box names the generated PS block uses. Signatures follow the real s&box headers
	// (material.hlsl, Depth.hlsl, descriptor_set_support.fxc); bodies are dummies.
	const string Prelude = @"
// s&box globals the generated shaders read
float3 g_vCameraPositionWs;
float g_flTime;
float2 g_vInvViewportSize;
#define Tex2DS( t, s, uv ) t.Sample( s, ( uv ).xy )
struct Material
{
	float3 Albedo; float Metalness; float Roughness; float3 Emission; float3 Normal; float TintMask; float AmbientOcclusion;
	float3 Transmission; float Opacity;
	float3 WorldPosition; float3 WorldPositionWithOffset; float4 ScreenPosition;
	float3 TangentNormal; float3 WorldTangentU; float3 WorldTangentV; float2 LightmapUV;
	float2 TextureCoords;
	float3 GeometricNormal;
	static Material Init( float3 RelativeWorldPosition = 0.0f, float4 ScreenPosition = 0.0f ) { Material m = (Material)0; return m; }
	static Material Init( PixelInput i ) { Material m = (Material)0; return m; }
};
struct Depth
{
	static float Get( float2 screenPosition ) { return screenPosition.x; }
	static float Normalize( float depth ) { return depth; }
	static float GetNormalized( float2 screenPosition ) { return screenPosition.x; }
	static float Linearize( float depth, float2 screenPosition = -1 ) { return depth + screenPosition.x; }
	static float GetLinear( float2 screenPosition ) { return screenPosition.x; }
	static float3 WorldPosition( float depth, float3 direction ) { return direction * depth; }
	static float3 GetWorldPosition( float2 screenPosition ) { return float3( screenPosition, 0 ); }
};
struct ShadingModelStandard
{
	static float4 Shade( PixelInput i, Material m ) { return float4( m.Albedo + m.Emission, m.Opacity ); }
};
";

	// The pixel-stage PixelInput fields of s&box's pixelinput.hlsl, with their real types and (for the system ones) semantics.
	// Tangent fields exist there only under PS_INPUT_HAS_TANGENT_BASIS, flSSSCurvature under S_USE_PER_VERTEX_CURVATURE and
	// face under S_RENDER_BACKFACES; they are allowed here. Any other i.<field> read is a FAIL.
	static readonly (string Name, string Type, string? Semantic)[] PixelInputFields =
	{
		("vPositionWithOffsetWs", "float3", null), ("vNormalWs", "float3", null), ("vTextureCoords", "float4", null),
		("vVertexColor", "float4", null), ("vTangentUWs", "float3", null), ("vTangentVWs", "float3", null),
		("flSSSCurvature", "float", null), ("vLightmapUV", "float2", null),
		("vPositionSs", "float4", "SV_Position"), ("face", "bool", "SV_IsFrontFace"),
	};

	// Feature defines enumerated 0/1; the S_ define of a pair is derived from its F_ define, as the StaticCombo lines declare.
	static readonly (string Feature, string? Derived)[] FeatureDefines =
	{
		("F_ALPHA_TEST", "S_ALPHA_TEST"), ("F_TRANSLUCENT", "S_TRANSLUCENT"), ("F_ADDITIVE_BLEND", "S_ADDITIVE_BLEND"), ("F_RENDER_BACKFACES", "S_RENDER_BACKFACES"),
	};

	public static int Run( string[] args )
	{
		const string usage = "usage: shader-gen-hlsl-check <dir> [--keep <outdir>]";
		if ( args.Length < 2 ) { Console.WriteLine( usage ); return 2; }
		string? keep = null;
		for ( int a = 2; a < args.Length; a++ )
		{
			if ( args[a] == "--keep" && a + 1 < args.Length ) keep = args[++a];
			else { Console.WriteLine( usage ); return 2; }
		}
		var dxc = FindDxc();
		if ( dxc == null ) { Console.WriteLine( "dxc not found (set TW3_DXC or install the Windows SDK)" ); return 2; }
		if ( !Directory.Exists( args[1] ) ) { Console.WriteLine( $"directory not found: {args[1]}" ); return 2; }
		var files = Directory.GetFiles( args[1], "*.shader" ).OrderBy( f => f, StringComparer.Ordinal ).ToArray();
		if ( files.Length == 0 ) { Console.WriteLine( $"no *.shader files in {args[1]}" ); return 1; }

		var work = Path.Combine( Path.GetTempPath(), "tw3_hlslcheck_" + Environment.ProcessId );
		try
		{
			if ( keep != null ) Directory.CreateDirectory( keep );
			Directory.CreateDirectory( work );
			var lines = new string[files.Length];
			var failed = new bool[files.Length];
			var tooMany = new bool[files.Length];
			Parallel.For( 0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, n =>
			{
				var r = CheckFile( dxc, files[n], keep ?? work );
				failed[n] = !r.Pass;
				tooMany[n] = r.Textures > MaxTextures;
				lines[n] = $"{( r.Pass ? "PASS" : "FAIL" )} tex={r.Textures} combos={r.Combos} {Path.GetFileNameWithoutExtension( files[n] )}" + ( r.Pass ? "" : $"\n     {r.Error}" );
			} );
			foreach ( var l in lines ) Console.WriteLine( l );

			int fail = failed.Count( f => f );
			Console.WriteLine( $"hlsl-check: {files.Length - fail} PASS / {fail} FAIL of {files.Length}, {tooMany.Count( t => t )} with more than {MaxTextures} textures" );
			return fail > 0 ? 1 : 0;
		}
		finally
		{
			try { Directory.Delete( work, true ); } catch { }
		}
	}

	// TW3_DXC overrides; otherwise the newest installed Windows SDK's x64 dxc.exe.
	static string? FindDxc()
	{
		var env = Environment.GetEnvironmentVariable( "TW3_DXC" );
		if ( !string.IsNullOrEmpty( env ) ) return File.Exists( env ) ? env : null;
		var bin = @"C:\Program Files (x86)\Windows Kits\10\bin";
		if ( !Directory.Exists( bin ) ) return null;
		return Directory.GetDirectories( bin )
			.Select( d => (Dir: d, Ok: Version.TryParse( Path.GetFileName( d ), out var v ), V: v) )
			.Where( x => x.Ok && File.Exists( Path.Combine( x.Dir, "x64", "dxc.exe" ) ) )
			.OrderByDescending( x => x.V )
			.Select( x => Path.Combine( x.Dir, "x64", "dxc.exe" ) )
			.FirstOrDefault();
	}

	record Result( bool Pass, int Textures, string Combos, string Error );

	static Result CheckFile( string dxc, string path, string outDir )
	{
		var name = Path.GetFileNameWithoutExtension( path );
		var ps = ExtractPs( File.ReadAllText( path ) );
		if ( ps == null ) return new Result( false, 0, "-", "no PS block found" );

		var body = new StringBuilder();
		int textures = 0;
		foreach ( var raw in ps.Split( '\n' ) )
		{
			var line = raw.TrimEnd( '\r' );
			var t = line.TrimStart();
			if ( t.StartsWith( "StaticCombo(" ) || t.StartsWith( "CreateInputTexture2D(" ) || t.StartsWith( "CreateInputTextureCube(" ) || t.StartsWith( "RenderState(" ) || t.StartsWith( "BoolAttribute(" ) || t.StartsWith( "#include" ) )
				continue;
			// Attribute block of a global declaration: "float g_x < Default( 1 ); ... >;" -> "float g_x;"
			line = Regex.Replace( line, @"^(\s*(?:Texture2DArray|Texture2D|TextureCube|SamplerState|float[1-4]?|int|uint|bool)\s+g_\w+)\s*<.*>\s*;", "$1;" );
			if ( Regex.IsMatch( line, @"^\s*(Texture2DArray|Texture2D|TextureCube)\s+\w+" ) ) textures++;
			body.AppendLine( line );
		}
		var text = body.ToString();

		var allowed = PixelInputFields.Select( f => f.Name ).ToHashSet();
		foreach ( Match m in Regex.Matches( text, @"\bi\.(\w+)" ) )
			if ( !allowed.Contains( m.Groups[1].Value ) ) return new Result( false, textures, "-", $"unknown PixelInput field i.{m.Groups[1].Value}" );
		var pixelInput = new StringBuilder( "struct PixelInput\n{\n" );
		int slot = 0;
		foreach ( var f in PixelInputFields ) pixelInput.AppendLine( $"\t{f.Type} {f.Name} : {f.Semantic ?? $"TEXCOORD{slot++}"};" );
		pixelInput.AppendLine( "};" );
		var source = pixelInput + Prelude + text;

		if ( textures > MaxTextures ) return new Result( false, textures, "-", $"{textures} textures declared, limit {MaxTextures}" );

		// A feature is enumerated when the body mentions it or its derived S_ define.
		var used = FeatureDefines.Where( d => Regex.IsMatch( text, $@"\b{d.Feature}\b" ) || ( d.Derived != null && Regex.IsMatch( text, $@"\b{d.Derived}\b" ) ) ).ToArray();
		var combos = new List<string[]>();
		for ( int mask = 0; mask < 1 << used.Length; mask++ )
			combos.Add( used.Where( ( _, b ) => ( mask >> b & 1 ) != 0 ).Select( d => d.Feature ).ToArray() );

		string? error = null;
		for ( int c = 0; c < combos.Count; c++ )
		{
			var tag = combos[c].Length == 0 ? "none" : string.Join( "+", combos[c] );
			var file = Path.Combine( outDir, $"{name}.{c}.hlsl" );
			var defs = new StringBuilder();
			foreach ( var d in FeatureDefines )
			{
				int on = combos[c].Contains( d.Feature ) ? 1 : 0;
				defs.Append( $"#define {d.Feature} {on}\n" );
				if ( d.Derived != null ) defs.Append( $"#define {d.Derived} {on}\n" );
			}
			File.WriteAllText( file, defs + source );
			var err = Dxc( dxc, file );
			if ( err != null ) { error ??= $"[{tag}] {err}"; break; }
		}
		return new Result( error == null, textures, used.Length == 0 ? "1(none)" : $"{combos.Count}({string.Join( ",", used.Select( d => d.Feature ) )})", error ?? "" );
	}

	// Returns null on success, else the first error line.
	static string? Dxc( string dxc, string file )
	{
		var psi = new ProcessStartInfo( dxc, $"-T ps_6_0 -E MainPs -HV 2021 -Wno-unused-value \"{file}\"" )
		{
			RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
		};
		using var p = Process.Start( psi )!;
		var stdout = p.StandardOutput.ReadToEndAsync();
		var stderr = p.StandardError.ReadToEnd();
		p.WaitForExit();
		if ( p.ExitCode == 0 ) return null;
		var all = stderr + stdout.Result;
		var first = all.Split( '\n' ).FirstOrDefault( l => l.Contains( "error" ) ) ?? all.Trim();
		return first.Trim();
	}

	// The text inside the braces of the top-level "PS" block.
	static string? ExtractPs( string src )
	{
		var m = Regex.Match( src, @"^PS\s*\r?\n\{", RegexOptions.Multiline );
		if ( !m.Success ) return null;
		int depth = 1, i = m.Index + m.Length;
		int start = i;
		for ( ; i < src.Length && depth > 0; i++ )
		{
			if ( src[i] == '{' ) depth++;
			else if ( src[i] == '}' ) depth--;
		}
		return depth == 0 ? src.Substring( start, i - start - 1 ) : null;
	}
}
