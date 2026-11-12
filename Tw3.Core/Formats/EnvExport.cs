namespace Tw3.Formats;

/// <summary>One time-of-day keyframe of the exported environment (docs\ENVIRONMENT.md). Colours are 0..1 per channel as stored (not gamma converted), directions are unit vectors in engine axes.</summary>
public sealed record EnvKey( double Hour, double[] SunDir, double[] SunColor, double SunColorScale, double[] MoonDir, double[] MoonColor, double MoonColorScale, double[] Ambient, double AmbientScale,
	double[] SkyTop, double[] SkyHorizon, double[] FogColor, double FogColorScale, double FogDensity, double FogFinalExp, double Exposure, double SkyDayAmount );

/// <summary>Sky resources by game depot path (the mount serves them as mount://witcher3/&lt;path&gt;).</summary>
public sealed record EnvSky( string? StarsCube, string[] CloudTextures, string? SunTexture, string? MoonNormal, string? SkyboxMesh, string? SunMesh, string? MoonMesh );

/// <summary>The exported environment of a world.</summary>
public sealed record EnvDoc( int Version, string World, string EnvDefinition, string Units, double SunYawDegrees, double SunCurveShiftFactor, EnvSky Sky, string[] WeatherEnvs, EnvKey[] Keys );

/// <summary>Builds the environment JSON model from a world file and its default .env (see docs\ENVIRONMENT.md for what is verified and what is assumed).</summary>
public static class EnvExport
{
	public const double InchesPerMetre = 39.37007874;

	/// <summary>Game (x east, y north, z up) to engine axes (y, -x, z) for a direction.</summary>
	public static double[] Dir( double gx, double gy, double gz ) => [gy, -gx, gz];

	public static EnvDoc Build( string world, byte[] w2w, Func<string, byte[]?> read, int keysPerDay = 48 )
	{
		var wd = W2World.Parse( w2w );
		var traj = W2WorldTrajectory.Parse( w2w );
		var envPath = wd.Environment.EnvironmentDefinition ?? throw new InvalidDataException( "world has no environment definition" );
		var env = W2Environment.Parse( read( envPath ) ?? throw new FileNotFoundException( envPath ) );
		DayCurve? C( string name ) => env.Params.Where( p => p.Kind == EnvParamKind.Curve && p.Name == "envParams." + name ).Select( DayCurve.FromParam ).FirstOrDefault( c => c.Count > 0 );
		DayCurve? T( string name ) => traj.Curves.GetValueOrDefault( name );

		double S( DayCurve? c, double t, double dflt ) => c is null ? dflt : c.Scalar( t );
		double[] Col( DayCurve? c, double t, out double scale )
		{
			scale = 1;
			if ( c is null ) return [0, 0, 0];
			var v = c.Eval( t );
			scale = v.Length > 3 ? v[3] : 1;
			return [v[0] / 255.0, v[1] / 255.0, v[2] / 255.0];
		}

		var sunC = C( "m_globalLight.sunColor" ); var moonC = C( "m_sunAndMoonParams.moonColor" );
		var amb = C( "m_globalLight.envProbeBaseLightingAmbient.colorAmbient" );
		var top = C( "m_sky.skyColor" ); var hor = C( "m_sky.skyColorHorizon" );
		var fog = C( "m_globalFog.fogColorMiddle" ); var dens = C( "m_globalFog.fogDensity" ); var fexp = C( "m_globalFog.fogFinalExp" );
		var expo = C( "m_toneMapping.exposureScale" );
		var sunH = T( "sunHeight" ); var moonH = T( "moonHeight" ); var dayAmt = T( "skyDayAmount" );
		var yaw = traj.YawDegrees * Math.PI / 180;

		// ASSUMED: height curve = sine of elevation, azimuth sweeps 360 degrees per day starting at the yaw at noon. Moon is opposite the sun in azimuth.
		double[] Direction( double height, double azimuth )
		{
			var z = Math.Clamp( height, -1, 1 );
			var r = Math.Sqrt( 1 - z * z );
			return Dir( r * Math.Cos( azimuth ), r * Math.Sin( azimuth ), z );
		}

		var keys = new List<EnvKey>();
		for ( var i = 0; i < keysPerDay; i++ )
		{
			var t = (double)i / keysPerDay;
			var az = yaw + (t - 0.5) * 2 * Math.PI;
			var sc = Col( sunC, t, out var sS ); var mc = Col( moonC, t, out var mS ); var ac = Col( amb, t, out var aS ); var fc = Col( fog, t, out var fS );
			keys.Add( new EnvKey( t * 24, Direction( S( sunH, t, 0.4 ), az ), sc, sS, Direction( S( moonH, t, -0.4 ), az + Math.PI ), mc, mS, ac, aS,
				Col( top, t, out _ ), Col( hor, t, out _ ), fc, fS, S( dens, t, 0 ), S( fexp, t, 1 ), S( expo, t, 1 ), S( dayAmt, t, 1 ) ) );
		}

		// Weather: engine\environments\weather_*.csv lists the .env of each weather type; here only the names that exist.
		var weather = new List<string>();
		var wcsv = wd.Environment.WeatherTemplate;
		if ( wcsv is not null && read( wcsv ) is { } bytes )
			foreach ( var line in System.Text.Encoding.UTF8.GetString( bytes ).Split( '\n' ).Skip( 1 ) )
				foreach ( var cell in line.Split( ';' ) )
					if ( cell.EndsWith( ".env", StringComparison.OrdinalIgnoreCase ) && !weather.Contains( cell.Replace( (char)92, (char)47 ) ) ) weather.Add( cell.Replace( (char)92, (char)47 ) );

		string? N( string? p ) => p?.Replace( (char)92, (char)47 );
		var sky = new EnvSky( "fx/textures/cloud/stars_cubemap/stars2.w2cube", ["environment/skyboxes/textures/clouds_noise_m.xbm", "environment/skyboxes/textures/fakecloudshadow.xbm"], null,
			"environment/skyboxes/sun/moon_n.xbm", N( wd.Environment.SkyboxMesh ), N( wd.Environment.SunMesh ), N( wd.Environment.MoonMesh ) );
		return new EnvDoc( 1, world, N( envPath )!, "directions are unit vectors in engine axes (engine = game y, -x, z); colours 0..1 raw; hours 0..24", traj.YawDegrees, traj.SunCurveShiftFactor, sky, [.. weather], [.. keys] );
	}
}
