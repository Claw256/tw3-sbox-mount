using System.Text.Json;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>
/// Offline checks for the sky (docs\ENVIRONMENT.md, "Sky"):
/// <c>sky-ref-check &lt;sky_layered expr.json&gt; [cases]</c> compares <see cref="SkyModel"/> (a line-by-line C# copy of tw3_sky.shader's Tw3SkyFog / Tw3SkyDome) with the game's traced
/// sky_layered.w2mg pixel shader (the .expr.json of <c>shader-gen "environment\shaders\special\sky_layered" 21</c>, evaluated by <see cref="GenEval"/>) on random frame constants,
/// using the input-to-cb12-row mapping of the doc. It checks the transcription and the row roles, not which env curve feeds a row.
/// <c>sky-eval &lt;world&gt; [hours...]</c> evaluates the sky with the exported keys and the game-side mapping (Tw3Sky.Apply in thewitcher3 Code\Tw3Sky.cs) and prints colours.
/// <c>sky-dome-uv &lt;mesh&gt;</c> prints how a mesh's UV0 relates to its x, y (used for the cloud dome UV assumption).
/// </summary>
static class SkyProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "sky-ref-check": return RefCheck( args[1], args.Length > 2 ? int.Parse( args[2] ) : 2000 );
			case "sky-eval": return SkyEval( args[1], args.Skip( 2 ).Select( a => double.Parse( a, System.Globalization.CultureInfo.InvariantCulture ) ).ToArray() );
			case "sky-dome-uv": return DomeUv( args[1] );
			default: Console.Error.WriteLine( $"unknown sky command {args[0]}" ); return 2;
		}
	}

	// ------------------------------------------------------------------------------------------------ the C# copy of tw3_sky.shader

	/// <summary>Material inputs of tw3_sky.shader (same names without the g_vTw3 prefix), each a float4.</summary>
	public sealed class SkyInputs
	{
		public float[] SkyZenith = new float[4], SkyHorizon = new float[4], SunHorizon = new float[4], SunBackHorizon = new float[4], SunSky = new float[4];
		public float[] MoonHorizon = new float[4], MoonBackHorizon = new float[4], MoonSky = new float[4], SkyParams = new float[4], SunDir = new float[4], MoonDir = new float[4], Night = new float[4];
		public float[] FogDir = new float[4], FogFront = new float[4], FogMiddle = new float[4], FogBack = new float[4], FogA = new float[4], FogB = new float[4], FogC = new float[4];
		public float[] FogCustom = new float[4], FogCustomRange = new float[4];
	}

	static float Sat( float x ) => float.IsNaN( x ) ? 0 : Math.Clamp( x, 0f, 1f );
	static float Dot3( float[] a, float[] b ) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
	static float[] Lerp3( float[] a, float[] b, float t ) => [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t];
	static (float X, float Y) SafeNormalize2( float x, float y ) { var l = MathF.Sqrt( x * x + y * y ); return l > 1e-6f ? (x / l, y / l) : (1, 0); }

	public static class SkyModel
	{
		/// <summary>Tw3SkyFog: rgb = fog colour, [3] = amount.</summary>
		public static float[] Fog( SkyInputs s, float[] d, float camZ )
		{
			var t3 = Dot3( s.FogDir, d );
			var dist = s.FogA[2];
			var side = t3 > 0 ? s.FogFront : s.FogBack;
			var fog = new float[3];
			for ( var c = 0; c < 3; c++ ) fog[c] = (side[c] - s.FogMiddle[c]) * (t3 * t3) * Sat( dist * 0.002f - 0.3f ) + s.FogMiddle[c];

			var t5 = dist * 0.0625f * s.FogB[0];
			var t6 = Sat( (t3 + s.FogA[0]) / (s.FogA[0] + 1) ) * (s.FogB[1] - s.FogB[2]) + s.FogB[2];
			var t7 = d[2] * dist * 0.0625f;
			var t8 = s.FogA[1] + camZ + d[2] * s.FogB[3];
			var keep = 1f;
			for ( var k = 1; k <= 16; k++ ) keep *= 1 - Sat( t5 / (MathF.Max( 0, t6 * (t8 + t7 * k) ) + 1) );

			var t13 = dist < s.FogC[0] ? 0 : MathF.Pow( MathF.Abs( 1 - keep ), s.FogA[3] ) * Sat( (dist - s.FogC[0]) * s.FogC[1] );
			var r = new float[4];
			var shift = Sat( s.FogCustomRange[0] * t13 + s.FogCustomRange[1] );
			for ( var c = 0; c < 3; c++ ) r[c] = (s.FogCustom[c] - fog[c]) * shift + fog[c];
			var t63 = Sat( ((s.FogCustom[3] - 1) * Sat( s.FogCustomRange[2] * t13 + s.FogCustomRange[3] ) + 1) * t13 );
			r[3] = s.FogC[2] > 0.5f ? t63 : 0;
			return r;
		}

		/// <summary>Tw3StarDir.</summary>
		public static float[] StarDir( float[] v, float[] m )
		{
			var r = new[] { -m[2] * (m[0] * v[0] + m[1] * v[1]) + v[2] * (m[0] * m[0] + m[1] * m[1]), v[0] * m[1] - v[1] * m[0], Dot3( v, m ) };
			var l = MathF.Sqrt( Dot3( r, r ) );
			return [r[0] / l, r[1] / l, r[2] / l];
		}

		/// <summary>Tw3SkyDome. starsA = the star sample at the twinkle-offset direction, starsB = at the star direction itself.</summary>
		public static float[] Dome( SkyInputs s, float[] d, float camZ, float[] starsA, float[] starsB )
		{
			var sun = s.SunDir;
			var moon = s.MoonDir;
			var h = SafeNormalize2( d[0], d[1] );
			var t50 = 1 - d[2] * d[2];

			var mh = SafeNormalize2( moon[0], moon[1] );
			var moonSide = (mh.X * h.X + mh.Y * h.Y) * 0.5f + 0.5f;
			var mixMoon = Lerp3( s.MoonBackHorizon, s.MoonHorizon, moonSide );
			var t53 = new float[3];
			for ( var c = 0; c < 3; c++ ) t53[c] = t50 * Sat( s.SkyParams[3] ) * (mixMoon[c] - s.SkyHorizon[c]) + s.SkyHorizon[c];
			var sh = SafeNormalize2( sun[0], sun[1] );
			var sunSide = (sh.X * h.X + sh.Y * h.Y) * 0.5f + 0.5f;
			var mixSun = Lerp3( s.SunBackHorizon, s.SunHorizon, sunSide );
			var t54 = new float[3];
			for ( var c = 0; c < 3; c++ ) t54[c] = (mixSun[c] - t53[c]) * t50 * Sat( s.SkyParams[2] ) + t53[c];

			var up = 1 - MathF.Pow( Sat( 1 / MathF.Max( 0.0001f, s.SkyParams[1] * 0.001f * (camZ + 710 + d[2] * 1000) + 0.1f ) ), 2.8f );
			var t57 = MathF.Pow( Sat( Dot3( moon, d ) ), moon[3] ) * Sat( s.SkyParams[3] );
			var t61 = Sat( Dot3( sun, d ) );
			var sunW = Sat( s.SkyParams[2] ) * MathF.Pow( t61, sun[3] );
			var ml = MathF.Sqrt( Dot3( moon, moon ) );
			var moonMask = 1 - Sat( MathF.Pow( Sat( (moon[0] * d[0] + moon[1] * d[1] + moon[2] * d[2]) / ml ), 50 ) );
			var r = new float[3];
			for ( var c = 0; c < 3; c++ )
			{
				var t55 = up * (s.SkyZenith[c] - t54[c]) + t54[c];
				var t59 = (s.MoonSky[c] - t55) * t57 + t55;
				var dome = (s.SunSky[c] - t59) * sunW + t59;
				var t37 = Sat( MathF.Pow( MathF.Pow( starsA[c], 2.2f ) * MathF.Pow( starsB[c], 2.2f ) * moonMask, 2.5f ) );
				r[c] = s.Night[0] * s.Night[1] * t37 + s.SkyParams[0] * dome;
			}

			return r;
		}

		/// <summary>The shader's sky without discs and clouds: lerp( dome, fog colour, fog amount ).</summary>
		public static float[] Sky( SkyInputs s, float[] d, float camZ, float[] starsA, float[] starsB )
		{
			var fog = Fog( s, d, camZ );
			var dome = Dome( s, d, camZ, starsA, starsB );
			return [dome[0] + (fog[0] - dome[0]) * fog[3], dome[1] + (fog[1] - dome[1]) * fog[3], dome[2] + (fog[2] - dome[2]) * fog[3]];
		}
	}

	// ------------------------------------------------------------------------------------------------ sky-ref-check

	sealed class Resolver : IRefResolver
	{
		public readonly Dictionary<string, float[]> Globals = new();
		public float[] Cam = new float[3];
		public float[] Pos = new float[3];
		public Func<float[], int, float> Stars = ( _, _ ) => 0;
		public readonly List<float[]> Lookups = [];

		public double Resolve( string kind, string name, string comp, char typeHint, double[] args )
		{
			var ci = comp.Length == 0 ? 0 : Math.Max( "xyzw".IndexOf( comp[0] ), "rgba".IndexOf( comp[0] ) );
			switch ( kind )
			{
				case "global": return Globals.TryGetValue( name, out var g ) ? g[ci] : 0;
				case "interp" when name == "TEXCOORD1": return Pos[ci];
				case "interp": return 0.25; // TEXCOORD0 (twinkle, multiplied by 0), TEXCOORD2 / SV_Position0 (masked pass only)
				case "tex": Lookups.Add( [(float)args[0], (float)args[1], (float)args[2]] ); return Stars( [(float)args[0], (float)args[1], (float)args[2]], ci );
				default: return 0;
			}
		}

		public double CbRow( int reg, int row, int comp ) => Globals.TryGetValue( $"cb{reg}[{row}]", out var g ) ? g[comp] : 0;
		public double Leaf( int ssa, int comp ) => 0; // the four opaque leaves are the bit-reverse of the twinkle hash, which the shader multiplies by 0
		public int PhiIndex( int ssa, string[] preds ) => -1;
	}

	static int RefCheck( string exprPath, int cases )
	{
		using var doc = GenEval.ParseJson( File.ReadAllText( exprPath ) );
		var pool = new GenEval.Pool();
		var outputs = GenEval.ParseOutputs( doc.RootElement, pool );
		var comps = new[] { "SV_Target0.x", "SV_Target0.y", "SV_Target0.z" }.Select( k => outputs.TryGetValue( k, out var n ) ? n : throw new InvalidDataException( "no output " + k ) ).ToArray();

		var rng = new Random( 1234 );
		float R( float a, float b ) => a + (float)rng.NextDouble() * (b - a);
		float[] Unit()
		{
			while ( true )
			{
				float x = R( -1, 1 ), y = R( -1, 1 ), z = R( -1, 1 );
				var l = MathF.Sqrt( x * x + y * y + z * z );
				if ( l > 0.2f && l <= 1 ) return [x / l, y / l, z / l];
			}
		}

		float maxErr = 0, maxAbs = 0, maxTwinkle = 0;
		var errs = new List<double>();
		var worst = "";
		int compared = 0, skipped = 0;
		for ( var n = 0; n < cases; n++ )
		{
			var r = new Resolver();
			var s = new SkyInputs();
			void Row( int row, float[] v ) => r.Globals[$"cb12[{row}]"] = v;
			float[] Col() => [R( 0, 1.5f ), R( 0, 1.5f ), R( 0, 1.5f ), R( 0, 1 )];

			// sky colours [195..202] -> inputs
			var rows = new (int Row, float[] Input)[] { (195, s.SkyZenith), (196, s.SkyHorizon), (197, s.SunHorizon), (198, s.SunBackHorizon), (199, s.SunSky), (200, s.MoonHorizon), (201, s.MoonBackHorizon), (202, s.MoonSky) };
			foreach ( var (row, input) in rows ) { var c = Col(); Row( row, c ); Array.Copy( c, input, 4 ); }

			// [203] brightness x*y, attenuation z; [206] influences; [204] / [205] size + direction
			var b203 = new[] { R( 0.5f, 10 ), R( 0.2f, 3 ), R( 0.2f, 3 ), R( 0, 2 ) };
			Row( 203, b203 );
			var infl = new[] { R( -0.3f, 1.3f ), R( -0.3f, 1.3f ), 0, 0 };
			Row( 206, infl );
			var sunDir = Unit(); var moonDir = Unit();
			var sunSize = R( 5, 150 ); var moonSize = R( 5, 60 );
			Row( 204, [sunSize, sunDir[0], sunDir[1], sunDir[2]] );
			Row( 205, [moonSize, moonDir[0], moonDir[1], moonDir[2]] );
			s.SkyParams = [b203[0] * b203[1], b203[2], infl[0], infl[1]];
			s.SunDir = [sunDir[0], sunDir[1], sunDir[2], sunSize];
			s.MoonDir = [moonDir[0], moonDir[1], moonDir[2], moonSize];

			// night: game cb0[9].w = day amount
			var day = R( 0, 1 );
			r.Globals["cb0[9]"] = [R( -1, 1 ), R( -1, 1 ), R( -1, 1 ), day];
			s.Night = [1 - day, 10, 0, 0];
			r.Globals["cb0[0]"] = [R( 0, 100 ), R( 0, 100 ), 0, 0];
			r.Globals["cb2[0]"] = [0, 0, 0, 0]; // per-draw weather-blend flags: the shader's default branch
			Row( 227, [R( 0, 2 ), R( 0, 2 ), R( 0, 2 ), R( 0, 2 )] );
			Row( 228, [R( 0, 2 ), R( 0, 1 ), R( 0.5f, 2 ), R( 0, 1 )] );
			Row( 193, [0, 0, 0, 0] );                  // second custom-fog blend off
			Row( 191, Col() ); Row( 192, [R( 0, 1 ), R( 0, 1 ), R( 0, 1 ), R( 0, 1 )] );
			Row( 287, [0, 0, 0, 0] );                  // fog-colour distance factor mode 0

			// fog
			var fogDir = Unit();
			Row( 38, [fogDir[0], fogDir[1], fogDir[2], 0] ); s.FogDir = [fogDir[0], fogDir[1], fogDir[2], 0];
			var f39 = Col(); var f40 = Col(); var f41 = Col();
			Row( 39, f39 ); Row( 40, f40 ); Row( 41, f41 ); s.FogFront = f39; s.FogMiddle = f40; s.FogBack = f41;
			var f42 = new[] { R( 0.1f, 2 ), R( -50, 100 ), R( 100, 20000 ), R( 0.3f, 2 ) };
			var f44 = new[] { R( 0, 0.005f ), R( -0.05f, 0.08f ), R( -0.05f, 0.08f ), R( 0, 1 ) };
			var f22 = new[] { R( 0, 1 ), R( 0, 1 ), R( 0, 50 ), R( 0, 1 ) };
			var f48 = new[] { R( 0, 1 ), R( 0, 200 ), R( 0.001f, 0.05f ), R( 0, 1 ) };
			Row( 42, f42 ); Row( 44, f44 ); Row( 22, f22 ); Row( 48, f48 );
			s.FogA = f42; s.FogB = [f44[0], f44[1], f44[2], f22[2]]; s.FogC = [f48[1], f48[2], 1, 0];
			var f189 = new[] { R( 0, 1.5f ), R( 0, 1.5f ), R( 0, 1.5f ), R( 0, 2 ) };
			var f190 = new[] { R( -2, 2 ), R( -2, 2 ), R( -2, 2 ), R( -2, 2 ) };
			Row( 189, f189 ); Row( 190, f190 ); s.FogCustom = f189; s.FogCustomRange = f190;

			// camera (cb12[0] and cb1[36] are both the camera here) and a sky point
			var cam = new[] { R( -500, 500 ), R( -500, 500 ), R( -10, 300 ) };
			Row( 0, [cam[0], cam[1], cam[2], 1] );
			r.Globals["cb1[36]"] = [cam[0], cam[1], cam[2], 1];
			var d = Unit();
			var dist = R( 50, 5000 );
			r.Cam = cam;
			r.Pos = [cam[0] + d[0] * dist, cam[1] + d[1] * dist, cam[2] + d[2] * dist];
			// recompute d exactly as the shader sees it (from the rounded position)
			var dx = r.Pos[0] - cam[0]; var dy = r.Pos[1] - cam[1]; var dz = r.Pos[2] - cam[2];
			var dl = MathF.Sqrt( dx * dx + dy * dy + dz * dz );
			d = [dx / dl, dy / dl, dz / dl];

			// stars: a smooth deterministic function of the lookup direction
			r.Stars = ( v, c ) => 0.5f + 0.5f * MathF.Sin( 7 * v[0] + 3 * v[1] - 5 * v[2] + c );
			var sd = SkyModel.StarDir( [-d[0], -d[1], -d[2]], [moonDir[0], moonDir[1], moonDir[2]] );

			var memo = new Dictionary<GNode, double>();
			var games = comps.Select( x => GenEval.Eval( x, r, memo ) ).ToArray();
			// the game adds a tiny twinkle offset (a hash of mesh UV and time, at most 2^-11) to the first of its two star lookups: take it from the traced lookups,
			// so this compares everything except that noise (the shader approximates it)
			var off = 0f;
			foreach ( var l in r.Lookups ) { var o = l[0] - sd[0]; if ( MathF.Abs( o ) > MathF.Abs( off ) ) off = o; }
			var sa = new[] { sd[0] + off, sd[1] + off, sd[2] + off };
			maxTwinkle = Math.Max( maxTwinkle, MathF.Abs( off ) );
			var mine = SkyModel.Sky( s, d, cam[2], [r.Stars( sa, 0 ), r.Stars( sa, 1 ), r.Stars( sa, 2 )], [r.Stars( sd, 0 ), r.Stars( sd, 1 ), r.Stars( sd, 2 )] );
			for ( var c = 0; c < 3; c++ )
			{
				var game = games[c];
				if ( double.IsNaN( game ) || double.IsInfinity( game ) || float.IsNaN( mine[c] ) ) { skipped++; continue; }
				var abs = Math.Abs( game - mine[c] );
				var rel = abs / Math.Max( 1e-3, Math.Max( Math.Abs( game ), Math.Abs( mine[c] ) ) );
				compared++;
				errs.Add( rel );
				if ( rel > maxErr ) { maxErr = (float)rel; worst = $"case {n} comp {c}: game {game:G7} mine {mine[c]:G7} (d.z {d[2]:F3}, day {day:F2})"; }
				maxAbs = Math.Max( maxAbs, (float)abs );
			}
		}

		Console.WriteLine( $"sky-ref-check: largest twinkle offset seen {maxTwinkle:G3} (the bound is 2^-11 = 4.88e-4)" );
		Console.WriteLine( $"sky-ref-check: {compared} comparisons ({skipped} skipped as NaN/inf), max relative error {maxErr:G3}, max absolute error {maxAbs:G3}" );
		if ( worst.Length > 0 ) Console.WriteLine( $"  worst: {worst}" );
		errs.Sort();
		if ( errs.Count > 0 ) Console.WriteLine( $"  median {errs[errs.Count / 2]:G3}, 99th percentile {errs[(int)(errs.Count * 0.99)]:G3}, above 1e-4: {errs.Count( e => e > 1e-4 )}, above 1e-3: {errs.Count( e => e > 1e-3 )}" );
		return maxErr < 1e-3 ? 0 : 1;
	}

	// ------------------------------------------------------------------------------------------------ sky-eval

	/// <summary>
	/// The game-side mapping from one exported key to the shader inputs (mirrors Tw3Sky.Apply in thewitcher3 Code\Tw3Sky.cs; keep the two in step).
	/// Colours raw (0..1 as authored), brightness scalars multiplied into the colours they name, fog density front/back scaled by the sky scales and negated (see the doc).
	/// </summary>
	public static SkyInputs Map( JsonElement key, float skyIntensity )
	{
		var sky = key.GetProperty( "sky" );
		float[] V( string name, float[] dflt ) => sky.TryGetProperty( name, out var v ) ? [.. v.EnumerateArray().Select( x => x.GetSingle() )] : dflt;
		float S( string name, float dflt ) => V( name, [dflt] )[0];
		float[] C( string name, float scale = 1 ) { var v = V( name, [0, 0, 0, 1] ); return [v[0] * scale, v[1] * scale, v[2] * scale, 0]; }
		float[] Dir( string name ) { var a = key.GetProperty( name ); return [a[0].GetSingle(), a[1].GetSingle(), a[2].GetSingle()]; }

		var s = new SkyInputs
		{
			SkyZenith = C( "m_sky.skyColor" ),
			SkyHorizon = C( "m_sky.skyColorHorizon" ),
			SunHorizon = C( "m_sky.sunColorHorizon" ),
			SunBackHorizon = C( "m_sky.sunBackHorizonColor" ),
			SunSky = C( "m_sky.sunColorSky", S( "m_sky.sunColorSkyBrightness", 1 ) ),
			MoonHorizon = C( "m_sky.moonColorHorizon" ),
			MoonBackHorizon = C( "m_sky.moonBackHorizonColor" ),
			MoonSky = C( "m_sky.moonColorSky", Math.Max( 0, S( "m_sky.moonColorSkyBrightness", 1 ) ) ),
			SkyParams = [S( "m_sky.globalSkyBrightness", 1 ) * skyIntensity, S( "m_sky.horizonVerticalAttenuation", 1 ), S( "m_sky.sunInfluence", 1 ), S( "m_sky.moonInfluence", 0 )],
		};
		var sun = Dir( "sunDir" ); var moon = Dir( "moonDir" );
		s.SunDir = [sun[0], sun[1], sun[2], S( "m_sky.sunAreaSkySize", 100 )];
		s.MoonDir = [moon[0], moon[1], moon[2], S( "m_sky.moonAreaSkySize", 30 )];
		s.Night = [1 - key.GetProperty( "skyDayAmount" ).GetSingle(), 10, 0, 0];
		s.FogDir = [sun[0], sun[1], sun[2], 0];
		s.FogFront = C( "m_globalFog.fogColorFront" ); s.FogMiddle = C( "m_globalFog.fogColorMiddle" ); s.FogBack = C( "m_globalFog.fogColorBack" );
		var vd = -S( "m_globalFog.fogVertDensity", 0 );
		s.FogA = [S( "m_globalFog.fogVertDensityRimRange", 1 ), S( "m_globalFog.fogVertOffset", 0 ), S( "m_globalFog.fogDistClamp", 10000 ), S( "m_globalFog.fogFinalExp", 1 )];
		s.FogB = [S( "m_globalFog.fogDensity", 0 ) * S( "m_globalFog.fogSkyDensityScale", 1 ),
			vd * S( "m_globalFog.fogVertDensityLightFront", 1 ) * S( "m_globalFog.fogSkyVertDensityLightFrontScale", 1 ),
			vd * S( "m_globalFog.fogVertDensityLightBack", 1 ) * S( "m_globalFog.fogSkyVertDensityLightBackScale", 1 ), 0];
		var range = Math.Max( 1e-3f, S( "m_globalFog.fogAppearRange", 1 ) );
		s.FogC = [S( "m_globalFog.fogAppearDistance", 0 ), 1 / range, 1, 0];
		var cc = V( "m_globalFog.fogCustomColor", [0, 0, 0, 1] );
		s.FogCustom = [cc[0], cc[1], cc[2], S( "m_globalFog.fogCustomAmountScale", 1 )];
		var cr = Math.Max( 1e-3f, S( "m_globalFog.fogCustomColorRange", 1 ) );
		var ar = Math.Max( 1e-3f, S( "m_globalFog.fogCustomAmountScaleRange", 1 ) );
		s.FogCustomRange = [1 / cr, -S( "m_globalFog.fogCustomColorStart", 0 ) / cr, 1 / ar, -S( "m_globalFog.fogCustomAmountScaleStart", 0 ) / ar];
		return s;
	}

	static int SkyEval( string world, double[] hours )
	{
		using var index = BundleIndex.Open( Bundles );
		var path = index.Files.Keys.First( k => k.Replace( '\\', '/' ).EndsWith( "/" + world + "/" + System.IO.Path.GetFileName( k ), StringComparison.OrdinalIgnoreCase ) && k.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) );
		var envDoc = EnvExport.Build( world, index.Read( path ), p => index.TryGet( p, out var f ) ? f.Bundle.Read( f ) : null );
		using var json = JsonDocument.Parse( JsonSerializer.Serialize( envDoc, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase } ) );
		var keys = json.RootElement.GetProperty( "keys" ).EnumerateArray().ToList();
		if ( hours.Length == 0 ) hours = [0, 3, 5, 6, 7, 9, 12, 15, 18, 19, 20, 21, 22];
		Console.WriteLine( $"{world} ({path}): sky intensity 1 (raw), camera z 0, stars 0. Directions: zenith, horizon toward the sun, horizon away, 20 deg up toward the sun." );
		foreach ( var h in hours )
		{
			var key = keys.MinBy( k => Math.Abs( k.GetProperty( "hour" ).GetDouble() - h ) );
			var s = Map( key, 1 );
			var sun = new[] { s.SunDir[0], s.SunDir[1], s.SunDir[2] };
			var hs = SafeNormalize2( sun[0], sun[1] );
			float[][] dirs = [[0, 0, 1], [hs.X, hs.Y, 0.001f], [-hs.X, -hs.Y, 0.001f], [hs.X * 0.94f, hs.Y * 0.94f, 0.342f]];
			var parts = dirs.Select( d =>
			{
				var c = SkyModel.Sky( s, d, 0, [0, 0, 0], [0, 0, 0] );
				var f = SkyModel.Fog( s, d, 0 );
				return $"({c[0]:F2} {c[1]:F2} {c[2]:F2} fog {f[3]:F2})";
			} );
			Console.WriteLine( $"  {key.GetProperty( "hour" ).GetDouble(),5:F1} h  sun z {sun[2],6:F2}  night {s.Night[0]:F2}  {string.Join( "  ", parts )}" );
		}

		return 0;
	}

	// ------------------------------------------------------------------------------------------------ sky-dome-uv

	static int DomeUv( string meshPath )
	{
		using var index = BundleIndex.Open( Bundles );
		var mesh = W2Mesh.Parse( index.Read( meshPath ) );
		var buffer = index.Read( mesh.BufferPath( meshPath )! );
		var chunk = mesh.Chunks.First( c => !c.IsShadowOnly && c.VertexCount > 0 );
		var g = mesh.Decode( chunk, buffer );
		var n = g.Positions.Length;
		float minX = g.Positions.Min( p => p.X ), maxX = g.Positions.Max( p => p.X ), minY = g.Positions.Min( p => p.Y ), maxY = g.Positions.Max( p => p.Y );
		// least squares u = a x + b y + c, v = d x + e y + f
		double[] Fit( Func<int, double> target )
		{
			double sxx = 0, sxy = 0, syy = 0, sx = 0, sy = 0, sxt = 0, syt = 0, st = 0;
			for ( var i = 0; i < n; i++ )
			{
				double x = g.Positions[i].X, y = g.Positions[i].Y, t = target( i );
				sxx += x * x; sxy += x * y; syy += y * y; sx += x; sy += y; sxt += x * t; syt += y * t; st += t;
			}
			// solve the 3x3 normal equations
			double[,] a = { { sxx, sxy, sx }, { sxy, syy, sy }, { sx, sy, n } };
			double[] b = [sxt, syt, st];
			for ( var c = 0; c < 3; c++ )
			{
				for ( var r = c + 1; r < 3; r++ )
				{
					var k = a[r, c] / a[c, c];
					for ( var j = c; j < 3; j++ ) a[r, j] -= k * a[c, j];
					b[r] -= k * b[c];
				}
			}
			var res = new double[3];
			for ( var c = 2; c >= 0; c-- )
			{
				var v = b[c];
				for ( var j = c + 1; j < 3; j++ ) v -= a[c, j] * res[j];
				res[c] = v / a[c, c];
			}
			return res;
		}

		var fu = Fit( i => g.Uvs[i].X );
		var fv = Fit( i => g.Uvs[i].Y );
		double eu = 0, ev = 0;
		for ( var i = 0; i < n; i++ )
		{
			eu = Math.Max( eu, Math.Abs( fu[0] * g.Positions[i].X + fu[1] * g.Positions[i].Y + fu[2] - g.Uvs[i].X ) );
			ev = Math.Max( ev, Math.Abs( fv[0] * g.Positions[i].X + fv[1] * g.Positions[i].Y + fv[2] - g.Uvs[i].Y ) );
		}

		Console.WriteLine( $"{meshPath}: {n} vertices, x {minX:F2}..{maxX:F2}, y {minY:F2}..{maxY:F2}, z {g.Positions.Min( p => p.Z ):F2}..{g.Positions.Max( p => p.Z ):F2}" );
		Console.WriteLine( $"  u = {fu[0]:G4} x + {fu[1]:G4} y + {fu[2]:G4}   (max residual {eu:G3})" );
		Console.WriteLine( $"  v = {fv[0]:G4} x + {fv[1]:G4} y + {fv[2]:G4}   (max residual {ev:G3})" );
		Console.WriteLine( $"  uv range u {g.Uvs.Min( p => p.X ):F3}..{g.Uvs.Max( p => p.X ):F3}, v {g.Uvs.Min( p => p.Y ):F3}..{g.Uvs.Max( p => p.Y ):F3}" );
		for ( var i = 0; i < n; i += Math.Max( 1, n / 8 ) )
			Console.WriteLine( $"  p ({g.Positions[i].X,7:F2} {g.Positions[i].Y,7:F2} {g.Positions[i].Z,5:F2})  uv ({g.Uvs[i].X:F4} {g.Uvs[i].Y:F4})" );
		return 0;
	}
}
