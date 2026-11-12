using System.Numerics;

// Tw3.Tool light-ref-verify [vectors] [key]  - runs the game's tiled lighting compute shader (static cache key, default 6650410c) in the
// LightingIr interpreter for random G-buffer texels / light constants, stops where the sun contribution is complete, and compares the
// sun diffuse and specular radiance with LightingReference.Sun. Reports the maximum relative error (|a-b| / (1e-3 + |b|)).
static class LightingVerify
{
	sealed class SunEnv : LightingIr.Env
	{
		public Dictionary<(int, int, int), double> Cb = new();
		public Dictionary<(int, string, int), double> Tx = new();
		readonly Random _rng;
		public SunEnv( int seed ) { _rng = new Random( seed ); }
		public override double CBuf( int slot, int row, int comp, bool asInt )
		{
			if ( Cb.TryGetValue( (slot, row, comp), out var v ) ) return v;
			return asInt ? 0 : 0.5;
		}
		public override double Tex( int slot, string op, double[] coord, int comp, bool asInt )
		{
			if ( Tx.TryGetValue( (slot, "", comp), out var v ) ) return v;
			return 0.5;
		}
	}

	static string Describe( LightingReference.Params p ) => $"model {p.Model} flags {p.Rt2Flags} t3y {p.T3Y} lut {p.Cb12_221x:0}{p.Cb12_221y:0}{p.Cb12_221z:0} sss {p.Cb12_37[2]:0}";

	public static int Run( int vectors, string key )
	{
		var f = LightingIr.Parse( LightingIr.LoadLl( key ) );
		// stop block: the join where the sun contribution phis (diffuse and specular) are final; L1403 in the listing of 6650410c
		int stopBlock = 1403;
		double worstD = 0, worstS = 0, worstA = 0; int compared = 0, skipped = 0, aborted = 0;
		var rng = new Random( 12345 );
		double U( double a, double b ) => a + ( b - a ) * rng.NextDouble();
		for ( int i = 0; i < vectors; i++ )
		{
			var p = new LightingReference.Params();
			p.Rt0Rgb = new Vector3( (float)U( 0.05, 1 ), (float)U( 0.05, 1 ), (float)U( 0.05, 1 ) );
			p.Rt0A = i % 3 == 0 ? U( 0.05, 1 ) : 0;
			p.Rt1Xyz = new Vector3( (float)U( 0, 1 ), (float)U( 0, 1 ), (float)U( 0.3, 1 ) );
			p.Rt1A = U( 0.05, 1 );
			p.Rt2Rgb = new Vector3( (float)U( 0.1, 0.6 ), (float)U( 0.1, 0.6 ), (float)U( 0.1, 0.6 ) );
			int[] flagChoices = { 0, 0, 1, 1 | 8, 1 | 16, 1 | 64, 1 | 8 | 64, 3, 1 | 32 };
			p.Rt2Flags = flagChoices[i % flagChoices.Length];
			p.T3Y = i % 7 == 3 ? 64 : i % 7 == 5 ? 2 : 0;
			p.ShadowY = U( 0.2, 1 );
			p.LutX = U( 0.3, 1 ); p.LutY = U( 0, 0.3 );
			var Ld = new Vector3( (float)U( -0.3, 1 ), (float)U( -1, 1 ), (float)U( -0.2, 1 ) ); p.L = Vector3.Normalize( Ld );
			var pos = new Vector3( (float)U( -20, 20 ), (float)U( -20, 20 ), (float)U( 0, 10 ) );
			var cam = new Vector3( (float)U( -30, 30 ), (float)U( -30, 30 ), (float)U( 0, 15 ) );
			p.V = Vector3.Normalize( cam - pos );
			p.Distance = ( cam - pos ).Length();
			p.WorldZ = pos.Z; p.PlanarDist = new Vector2( pos.X - cam.X, pos.Y - cam.Y ).Length();
			p.Model = i % 4;
			p.Cb0_1xInt = i % 5 == 1 ? 1 : 0; p.Cb0_1y = i % 6 == 2 ? 1 : 0; p.Cb0_1w = i % 2;
			for ( int k = 0; k < 4; k++ ) { p.Cb0_6[k] = U( 0.1, 1 ); p.Cb0_7[k] = U( 0.1, 1 ); p.Cb0_4[k] = U( 0.1, 1 ); p.Cb12_36[k] = U( 0.1, 1 ); p.Cb12_223[k] = U( 0.5, 2 ); p.Cb12_224[k] = U( 0.1, 1 ); p.Cb13_66[k] = U( 0.2, 1 ); }
			p.Cb0_3[0] = U( 5, 20 ); p.Cb0_3[1] = p.Cb0_3[0] + U( 10, 50 ); p.Cb0_3[2] = U( 0.02, 0.06 ); p.Cb0_3[3] = U( 0.5, 1 );
			p.Cb12_37[1] = U( 0.5, 3 ); p.Cb12_37[2] = i % 2;
			p.Cb12_219[0] = U( -0.02, 0.02 ); p.Cb12_219[1] = U( 0, 1 ); p.Cb12_219[2] = U( -0.1, 0.1 ); p.Cb12_219[3] = U( 0, 1 );
			p.Cb12_225[1] = U( 0, 2 ); p.Cb12_225[2] = U( 0.05, 0.5 );
			p.Cb12_221x = i % 3 == 1 ? 1 : 0; p.Cb12_221y = i % 4 == 2 ? 1 : 0; p.Cb12_221z = i % 2 == 0 ? 1 : 0;
			p.Cb13_1 = new Vector3( (float)U( 0.5, 3 ), (float)U( 0.5, 3 ), (float)U( 0.5, 3 ) );
			p.Cb13_61 = new Vector3( (float)U( 0.1, 1 ), (float)U( 0.1, 1 ), (float)U( 0.1, 1 ) );
			p.Cb13_62 = new Vector3( (float)U( 0.1, 1 ), (float)U( 0.1, 1 ), (float)U( 0.1, 1 ) );
			p.Cb13_2x = U( 0.2, 1 ); p.Cb13_2y = U( 0, 0.5 );

			var env = new SunEnv( i );
			void C( int slot, int row, int comp, double v ) => env.Cb[(slot, row, comp)] = v;
			// geometry: position goes straight into the world-position matrix translation, depth 0.5, no perspective
			C( 12, 22, 0, 1 ); C( 12, 22, 1, 0 );
			C( 12, 214, 0, pos.X ); C( 12, 214, 1, pos.Y ); C( 12, 214, 2, pos.Z ); C( 12, 214, 3, 1 );
			for ( int row = 211; row <= 213; row++ ) for ( int c = 0; c < 4; c++ ) C( 12, row, c, 0 );
			C( 12, 0, 0, cam.X ); C( 12, 0, 1, cam.Y ); C( 12, 0, 2, cam.Z );
			C( 13, 67, 1, 0 );
			C( 13, 0, 0, p.L.X ); C( 13, 0, 1, p.L.Y ); C( 13, 0, 2, p.L.Z );
			C( 0, 0, 0, p.Model ); C( 0, 0, 2, 0 ); C( 0, 0, 3, 0 ); C( 0, 1, 0, p.Cb0_1xInt ); C( 0, 1, 1, p.Cb0_1y ); C( 0, 1, 3, p.Cb0_1w );
			C( 0, 2, 0, 0 ); C( 0, 2, 1, 0 ); C( 0, 2, 2, 0 ); C( 0, 9, 0, 0 ); C( 0, 9, 1, 0 );
			void Row( int slot, int row, double[] v ) { for ( int c = 0; c < 4; c++ ) C( slot, row, c, v[c] ); }
			Row( 0, 3, p.Cb0_3 ); Row( 0, 4, p.Cb0_4 ); Row( 0, 6, p.Cb0_6 ); Row( 0, 7, p.Cb0_7 );
			Row( 12, 36, p.Cb12_36 ); Row( 12, 37, p.Cb12_37 ); Row( 12, 219, p.Cb12_219 ); Row( 12, 223, p.Cb12_223 ); Row( 12, 224, p.Cb12_224 ); Row( 12, 225, p.Cb12_225 );
			C( 12, 221, 0, p.Cb12_221x ); C( 12, 221, 1, p.Cb12_221y ); C( 12, 221, 2, p.Cb12_221z );
			Row( 13, 1, new[] { p.Cb13_1.X, p.Cb13_1.Y, p.Cb13_1.Z, 0.0 } ); Row( 13, 61, new[] { p.Cb13_61.X, p.Cb13_61.Y, p.Cb13_61.Z, 0.0 } ); Row( 13, 62, new[] { p.Cb13_62.X, p.Cb13_62.Y, p.Cb13_62.Z, 0.0 } );
			C( 13, 2, 0, p.Cb13_2x ); C( 13, 2, 1, p.Cb13_2y ); Row( 13, 66, p.Cb13_66 );
			// textures: constant per slot; t0 depth, t1 RT0, t2 RT1, t4 RT2, t3 flags (integer), t16 shadow, t43 LUT
			void T( int slot, double x, double y, double z, double w ) { env.Tx[(slot, "", 0)] = x; env.Tx[(slot, "", 1)] = y; env.Tx[(slot, "", 2)] = z; env.Tx[(slot, "", 3)] = w; }
			T( 0, 0.5, 0, 0, 0 ); T( 1, p.Rt0Rgb.X, p.Rt0Rgb.Y, p.Rt0Rgb.Z, p.Rt0A ); T( 2, p.Rt1Xyz.X, p.Rt1Xyz.Y, p.Rt1Xyz.Z, p.Rt1A );
			T( 4, p.Rt2Rgb.X, p.Rt2Rgb.Y, p.Rt2Rgb.Z, p.Rt2Flags / 255.0 ); T( 3, 0, p.T3Y, 0, 0 ); T( 16, 0.5, p.ShadowY, 0.5, 0.5 ); T( 43, p.LutX, p.LutY, 0, 0 );

			var rr = LightingIr.Run( f, env, 200000, stopBlock );
			var rf = LightingReference.Sun( p );
			if ( rr.Aborted != "" ) { aborted++; Console.WriteLine( $"  vec {i}: interpreter aborted: {rr.Aborted}" ); continue; }
			if ( !rr.Values.ContainsKey( 1407 ) ) { Console.WriteLine( $"  vec {i}: stop block not reached (values {rr.Values.Count})" ); aborted++; continue; }
			double[] gotD = { rr.Values[1407], rr.Values[1408], rr.Values[1409] }, gotS = { rr.Values[1404], rr.Values[1405], rr.Values[1406] };
			double[] refD = { rf.DiffuseLit.X, rf.DiffuseLit.Y, rf.DiffuseLit.Z }, refS = { rf.SpecLit.X, rf.SpecLit.Y, rf.SpecLit.Z };
			double eD = 0, eS = 0, eA = 0;
			for ( int c = 0; c < 3; c++ )
			{
				eD = Math.Max( eD, Math.Abs( gotD[c] - refD[c] ) / ( 1e-3 + Math.Abs( gotD[c] ) ) );
				eS = Math.Max( eS, Math.Abs( gotS[c] - refS[c] ) / ( 1e-3 + Math.Abs( gotS[c] ) ) );
			}
			double[] gotA = { rr.Values[389], rr.Values[390], rr.Values[391] }, refA = { rf.Albedo.X, rf.Albedo.Y, rf.Albedo.Z };
			for ( int c = 0; c < 3; c++ ) eA = Math.Max( eA, Math.Abs( gotA[c] - refA[c] ) / ( 1e-3 + Math.Abs( gotA[c] ) ) );
			if ( Environment.GetEnvironmentVariable( "TW3_VDBG" ) == i.ToString() ) { Console.WriteLine( $"    ref brdf {rf.DiffuseBrdf} albedo {rf.Albedo} lc*diff {rf.DiffuseLit}" ); foreach ( var id in new[] { 658, 736, 1015, 1029, 1044, 1047, 1048, 1049, 1050, 1051, 1052, 1054, 1055, 1057, 1058, 1059, 1061, 1065, 1114 } ) Console.WriteLine( $"    %{id} = {( rr.Values.TryGetValue( id, out var dv ) ? dv : double.NaN )}" ); }
			if ( rf.Skipped ) skipped++;
			worstD = Math.Max( worstD, eD ); worstS = Math.Max( worstS, eS ); worstA = Math.Max( worstA, eA ); compared++;
			Console.WriteLine( $"  vec {i,3} {Describe( p ),-44} diffuse err {eD:E2} (shader {gotD[0]:0.####} ref {refD[0]:0.####})  spec err {eS:E2} (shader {gotS[0]:0.####} ref {refS[0]:0.####})  albedo err {eA:E2}{( rf.Skipped ? " [gate skipped]" : "" )}" );
		}
		Console.WriteLine( $"compared {compared} vectors ({skipped} skipped by the shader's own gate, {aborted} not evaluated): max rel err diffuse {worstD:E2}, specular {worstS:E2}, albedo {worstA:E2}" );
		return aborted == vectors ? 1 : 0;
	}
}
