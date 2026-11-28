using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>One weather type of a world's weather csv (<c>engine\environments\weather_*.csv</c>): its own .env (null = the world's) and its effect particle systems (cloud layers, rain).</summary>
public sealed record EnvWeather( string Name, double Probability, double WindScale, double BlendTime, string? EnvPath, string[] Effects );

/// <summary>
/// One mesh-drawn emitter of a weather effect (.w2p): the material graph, the mesh it draws (cloud_dome.w2mesh for the cloud layers) and the material parameters, graph defaults
/// overridden by the emitter's material instance. <see cref="Values"/> holds scalars as [v], vectors as [x, y, z, w] and colours as [r, g, b, a] in 0..1 (raw bytes / 255);
/// <see cref="Textures"/> holds texture parameters as depot paths.
/// </summary>
public sealed record EnvCloudLayer( string Effect, string Emitter, string Graph, string? Mesh, Dictionary<string, double[]> Values, Dictionary<string, string> Textures );

/// <summary>
/// The sky part of the environment export (docs\ENVIRONMENT.md, "Sky"). The channel list is the set of .env curves the sky dome shader (<c>sky_layered.w2mg</c>), the sun and moon discs
/// and the sky fog read, by the role each constant plays in the game's pixel shader (the cb12 row mapping is inferred, see the doc).
/// </summary>
public static class EnvSkyExport
{
	/// <summary>Curves sampled into <see cref="EnvKey.Sky"/>, keyed by their name below <c>envParams.</c>. Colour curves export [r, g, b, W] (r, g, b = raw byte / 255, W = the stored scale), scalar curves [v].</summary>
	public static readonly string[] Channels =
	[
		"m_sky.skyColor", "m_sky.skyColorHorizon", "m_sky.horizonVerticalAttenuation",
		"m_sky.sunColorSky", "m_sky.sunColorSkyBrightness", "m_sky.sunAreaSkySize", "m_sky.sunColorHorizon", "m_sky.sunColorHorizonHorizontalScale", "m_sky.sunBackHorizonColor", "m_sky.sunInfluence",
		"m_sky.moonColorSky", "m_sky.moonColorSkyBrightness", "m_sky.moonAreaSkySize", "m_sky.moonColorHorizon", "m_sky.moonColorHorizonHorizontalScale", "m_sky.moonBackHorizonColor", "m_sky.moonInfluence",
		"m_sky.globalSkyBrightness",
		"m_sunAndMoonParams.sunSize", "m_sunAndMoonParams.sunColor", "m_sunAndMoonParams.moonSize", "m_sunAndMoonParams.moonColor",
		"m_globalFog.fogAppearDistance", "m_globalFog.fogAppearRange", "m_globalFog.fogColorFront", "m_globalFog.fogColorMiddle", "m_globalFog.fogColorBack",
		"m_globalFog.fogDensity", "m_globalFog.fogFinalExp", "m_globalFog.fogDistClamp", "m_globalFog.fogVertOffset", "m_globalFog.fogVertDensity",
		"m_globalFog.fogVertDensityLightFront", "m_globalFog.fogVertDensityLightBack", "m_globalFog.fogSkyDensityScale",
		"m_globalFog.fogSkyVertDensityLightFrontScale", "m_globalFog.fogSkyVertDensityLightBackScale", "m_globalFog.fogVertDensityRimRange",
		"m_globalFog.fogCustomColor", "m_globalFog.fogCustomColorStart", "m_globalFog.fogCustomColorRange",
		"m_globalFog.fogCustomAmountScale", "m_globalFog.fogCustomAmountScaleStart", "m_globalFog.fogCustomAmountScaleRange",
	];

	/// <summary>Samples every channel that has a curve with points at day fraction <paramref name="t"/>. Channels without points are left out (the reader keeps its default).</summary>
	public static Dictionary<string, double[]> Sample( Func<string, DayCurve?> curve, double t )
	{
		var r = new Dictionary<string, double[]>( StringComparer.Ordinal );
		foreach ( var name in Channels )
		{
			if ( curve( name ) is not { } c ) continue;
			var v = c.Eval( t );
			if ( v.Length == 0 ) continue;
			r[name] = c.IsColor && v.Length >= 4 ? [Round( v[0] / 255.0 ), Round( v[1] / 255.0 ), Round( v[2] / 255.0 ), Round( v[3] )] : [Round( v[0] )];
		}

		return r;
	}

	static double Round( double v ) => Math.Round( v, 6 );

	/// <summary>The first import of a class in a CR2W file, with forward slashes; null when the file is missing, not CR2W or has none.</summary>
	public static string? FirstImport( Func<string, byte[]?> read, string? path, string className )
	{
		if ( path is null || read( path ) is not { } bytes || !Cr2wFile.IsCr2w( bytes ) ) return null;
		var file = Cr2wFile.Parse( bytes );
		return file.Imports.FirstOrDefault( i => i.ClassName == className )?.Path.Replace( '\\', '/' );
	}

	/// <summary>Parses a weather csv (header row, then one row per weather; columns by header name; effects are the <c>N_effect</c> columns that name a file).</summary>
	public static EnvWeather[] Weather( string csv )
	{
		var lines = csv.Replace( "\r", "" ).Split( '\n', StringSplitOptions.RemoveEmptyEntries );
		if ( lines.Length < 2 ) return [];
		var head = lines[0].Split( ';' );
		int Col( string n ) => Array.FindIndex( head, h => h.Trim().Equals( n, StringComparison.OrdinalIgnoreCase ) );
		int cName = Col( "name" ), cProb = Col( "probability" ), cWind = Col( "windScale" ), cBlend = Col( "blendTime" ), cEnv = Col( "envPath" );
		var effectCols = Enumerable.Range( 0, head.Length ).Where( i => head[i].Trim().EndsWith( "_effect", StringComparison.OrdinalIgnoreCase ) ).ToArray();
		var list = new List<EnvWeather>();
		foreach ( var line in lines.Skip( 1 ) )
		{
			var c = line.Split( ';' );
			string Cell( int i ) => i >= 0 && i < c.Length ? c[i].Trim() : "";
			double Num( int i ) => double.TryParse( Cell( i ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v ) ? v : 0;
			if ( Cell( cName ).Length == 0 ) continue;
			var env = Cell( cEnv );
			list.Add( new EnvWeather( Cell( cName ), Num( cProb ), Num( cWind ), Num( cBlend ), env.Length == 0 ? null : env.Replace( '\\', '/' ),
				[.. effectCols.Select( Cell ).Where( e => e.Length > 0 ).Select( e => e.Replace( '\\', '/' ) )] ) );
		}

		return [.. list];
	}

	/// <summary>
	/// The mesh-drawn emitters of a particle system (.w2p): emitter <c>material</c> (a CMaterialInstance chunk handle) and <c>particleDrawer</c> (a CParticleDrawerMesh with
	/// <c>meshes</c>); parameters = the graph's CMaterialParameter* defaults (an omitted scalar is 1.0, SHADER_FORMULAS.md section 1), then the instance's own values.
	/// Layout checked on fx\environment\cloud\clear_layer_mesh.w2p and storm_layer_mesh_softer.w2p (Tw3.Tool cr2w-dump, mat-dump).
	/// </summary>
	public static List<EnvCloudLayer> MeshLayers( string effect, Func<string, byte[]?> read )
	{
		var result = new List<EnvCloudLayer>();
		if ( read( effect ) is not { } bytes || !Cr2wFile.IsCr2w( bytes ) ) return result;
		var file = Cr2wFile.Parse( bytes );
		string? Import( long handle ) => handle < 0 && -handle <= file.Imports.Count ? file.Imports[(int)(-handle - 1)].Path.Replace( '\\', '/' ) : null;

		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			if ( file.Chunks[i].TypeName != "CParticleEmitter" ) continue;
			var emitter = Cr2wReader.ReadChunk( file, file.Chunks[i], out _ );
			var mat = emitter.Get<Cr2wScalar>( "material" )?.Integer ?? 0;
			var drawer = emitter.Get<Cr2wScalar>( "particleDrawer" )?.Integer ?? 0;
			if ( mat <= 0 || mat > file.Chunks.Count || drawer <= 0 || drawer > file.Chunks.Count ) continue;
			if ( file.Chunks[(int)drawer - 1].TypeName != "CParticleDrawerMesh" || file.Chunks[(int)mat - 1].TypeName != "CMaterialInstance" ) continue;

			var drawerTree = Cr2wReader.ReadChunk( file, file.Chunks[(int)drawer - 1], out _ );
			var mesh = drawerTree.Get<Cr2wArray>( "meshes" )?.Items.OfType<Cr2wScalar>().Select( h => Import( h.Integer ) ).FirstOrDefault( p => p is not null );

			var instChunk = file.Chunks[(int)mat - 1];
			var inst = Cr2wReader.ReadChunk( file, instChunk, out var end );
			var graph = Import( inst.Get<Cr2wScalar>( "baseMaterial" )?.Integer ?? 0 );
			if ( graph is null ) continue;

			var values = new Dictionary<string, double[]>( StringComparer.Ordinal );
			var textures = new Dictionary<string, string>( StringComparer.Ordinal );
			GraphDefaults( graph, read, values, textures );
			foreach ( var p in file.ReadParameters( instChunk, end ) )
				Put( p.Name, p.TypeName, p.Value, Import, values, textures );

			result.Add( new EnvCloudLayer( effect, emitter.Get<Cr2wScalar>( "editorName" )?.Text ?? $"emitter {i}", graph, mesh, values, textures ) );
		}

		return result;
	}

	static void GraphDefaults( string graph, Func<string, byte[]?> read, Dictionary<string, double[]> values, Dictionary<string, string> textures )
	{
		if ( read( graph ) is not { } bytes || !Cr2wFile.IsCr2w( bytes ) ) return;
		var file = Cr2wFile.Parse( bytes );
		string? Import( long handle ) => handle < 0 && -handle <= file.Imports.Count ? file.Imports[(int)(-handle - 1)].Path.Replace( '\\', '/' ) : null;
		foreach ( var chunk in file.Chunks )
		{
			if ( !chunk.TypeName.StartsWith( "CMaterialParameter", StringComparison.Ordinal ) ) continue;
			var s = Cr2wReader.ReadChunk( file, chunk, out _ );
			var name = s.Get<Cr2wScalar>( "parameterName" )?.Text;
			if ( name is null ) continue;
			switch ( chunk.TypeName )
			{
				case "CMaterialParameterScalar":
					values[name] = [s.Get<Cr2wScalar>( "scalar" )?.Real ?? 1.0];
					break;
				default:
					foreach ( var f in s.Fields.Where( f => f.Name != "parameterName" ) )
						Put( name, f.TypeName, f.Value, Import, values, textures );
					break;
			}
		}
	}

	static void Put( string name, string type, Cr2wValue value, Func<long, string?> import, Dictionary<string, double[]> values, Dictionary<string, string> textures )
	{
		// Float fields carry Real; Uint8 colour bytes carry Integer (Real is 0 for integer types).
		double F( Cr2wStruct s, string n ) => s.Get<Cr2wScalar>( n ) is { } x ? (x.Real != 0 ? x.Real : x.Integer) : 0;
		switch ( value )
		{
			case Cr2wScalar h when type.StartsWith( "handle:", StringComparison.Ordinal ):
				if ( import( h.Integer ) is { } path ) textures[name] = path;
				break;
			case Cr2wScalar v when type is "Float" or "Double":
				values[name] = [v.Real];
				break;
			case Cr2wStruct s when type == "Vector":
				values[name] = [F( s, "X" ), F( s, "Y" ), F( s, "Z" ), F( s, "W" )];
				break;
			case Cr2wStruct s when type == "Color":
				values[name] = [F( s, "Red" ) / 255.0, F( s, "Green" ) / 255.0, F( s, "Blue" ) / 255.0, s.Get( "Alpha" ) is null ? 1 : F( s, "Alpha" ) / 255.0];
				break;
		}
	}
}
