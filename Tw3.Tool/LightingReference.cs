using System.Numerics;

// CPU reference of the game's deferred SUN lighting, written from the formulas read out of the tiled lighting compute shader
// (static shader cache family 6650410c; see docs/SHADER_LIGHTING.md). Inputs are the G-buffer texel values and the lighting constants
// the shader reads; the output is the sun's diffuse and specular radiance (linear, before the ambient/probe/local-light terms and before post).
// The constant names (cb0[r].c, cb12[r].c, cb13[r].c) are register positions in the shader, not names the game ever printed.
static class LightingReference
{
	public sealed class Params
	{
		// G-buffer texel (as stored, 0..1)
		public Vector3 Rt0Rgb;           // albedo, gamma encoded
		public double Rt0A;              // translucency
		public Vector3 Rt1Xyz;           // encoded normal (n * 0.5 + 0.5, any length)
		public double Rt1A;              // N.a: ROUGHNESS
		public Vector3 Rt2Rgb;           // specular colour (F0), gamma encoded
		public int Rt2Flags;             // RT2.w * 255 (+0.5), shading-model byte
		public int T3Y;                  // extra flag texture .y (bit 64 / bit 2 select material classes)
		public double ShadowY;           // t16.y: screen-space sun shadow mask
		public double LutX, LutY;        // split-sum LUT value, only read when cb12[221].x or .y is set
		// geometry
		public Vector3 L;                // unit vector towards the sun (cb13[0].xyz)
		public Vector3 V;                // unit vector towards the camera
		public double Distance;          // |camera - position|
		public double WorldZ, PlanarDist;
		// constants
		public int Model;                // cb0[0].x as int: 0 wrap, 1 / 3 Oren-Nayar, 2 view dependent
		public int Cb0_1xInt;
		public double Cb0_1y, Cb0_1w;
		public double[] Cb0_3 = new double[4], Cb0_4 = new double[4], Cb0_6 = new double[4], Cb0_7 = new double[4];
		public double[] Cb12_36 = new double[4], Cb12_37 = new double[4], Cb12_219 = new double[4], Cb12_223 = new double[4], Cb12_224 = new double[4], Cb12_225 = new double[4];
		public double Cb12_221x, Cb12_221y, Cb12_221z;
		public Vector3 Cb13_1, Cb13_61, Cb13_62;
		public double Cb13_2x, Cb13_2y;
		public double[] Cb13_66 = new double[4];
	}

	public sealed class Result
	{
		public Vector3 Albedo;               // linear albedo after the dark-albedo lift
		public Vector3 F0;                   // linear specular colour
		public Vector3 DiffuseBrdf, SpecBrdf; // before light colour and shadow (already times N.L)
		public Vector3 DiffuseLit, SpecLit;  // times light colour and shadow: what the shader adds to the pixel
		public bool Skipped;                 // the shader's early gate (wrap + translucency + N.L not above 0)
	}

	static double Sat( double x ) => x < 0 ? 0 : x > 1 ? 1 : x;
	static double Lin( double g ) => Math.Pow( g, 2.2 );
	static Vector3 Mul( Vector3 a, double s ) => new( (float)( a.X * s ), (float)( a.Y * s ), (float)( a.Z * s ) );
	static Vector3 V3( double x, double y, double z ) => new( (float)x, (float)y, (float)z );

	/// <summary>sRGB-to-linear curve the shader applies to the albedo-lift threshold constant.</summary>
	public static double SrgbToLinear( double c ) => c <= 0.04045 ? c * 0.07739938 : Math.Pow( Math.Abs( ( c + 0.055 ) * 0.94786733 ), 2.4 );

	/// <summary>Dark albedos are lifted: for lum below T the luminance moves to t^(1/(1+k)) (blended with a smoothstep), no channel above 1.</summary>
	public static Vector3 LiftAlbedo( Vector3 a, double thresholdGamma, double k )
	{
		double lum = a.X * 0.2126 + a.Y * 0.7152 + a.Z * 0.0722;
		if ( !( lum > 0 ) ) return Vector3.Zero;
		double T = SrgbToLinear( thresholdGamma );
		if ( T <= 0 || lum >= T ) return a;
		double t = Sat( lum / T );
		double u = Math.Exp( Math.Log( t ) / ( Math.Max( k, 0 ) + 1 ) );
		double s = t * t * ( 3 - 2 * t );
		double v = ( ( 1 - s ) * ( u - t ) + t ) * T / lum;
		double mx = Math.Max( a.X, Math.Max( a.Y, a.Z ) );
		if ( mx > 0 ) v = Math.Min( v, 1 / mx );
		return Mul( a, v );
	}

	public static Result Sun( Params p )
	{
		var r = new Result();
		var a = V3( Lin( p.Rt0Rgb.X ), Lin( p.Rt0Rgb.Y ), Lin( p.Rt0Rgb.Z ) );
		a = LiftAlbedo( a, p.Cb12_225[2], p.Cb12_225[1] );
		r.Albedo = a;
		var f0 = V3( Lin( p.Rt2Rgb.X ), Lin( p.Rt2Rgb.Y ), Lin( p.Rt2Rgb.Z ) );
		r.F0 = f0;
		double[] f0a = { f0.X, f0.Y, f0.Z };
		var n = Vector3.Normalize( new Vector3( p.Rt1Xyz.X - 0.5f, p.Rt1Xyz.Y - 0.5f, p.Rt1Xyz.Z - 0.5f ) );
		double rough = p.Rt1A;
		var L = p.L; var V = p.V;

		// material classes from the flag byte (RT2.w) and the extra flag texture
		int flags = p.Rt2Flags, model = flags & 7;
		bool b509 = false, b510 = false, b511 = false;
		if ( model == 1 )
		{
			bool bit3 = ( flags & 8 ) != 0;
			b509 = ( flags & 64 ) != 0; b511 = ( flags & 48 ) != 0; b510 = bit3;
		}
		bool c518 = ( p.T3Y & 64 ) != 0, c520 = ( p.T3Y & 2 ) != 0;
		double transl = p.Rt0A, rimK, rimP;
		if ( c518 ) { rimK = p.Cb0_6[1]; rimP = p.Cb0_6[0]; }
		else if ( c520 ) { rimK = p.Cb12_224[3]; rimP = p.Cb12_224[2]; transl = ( p.Cb0_1w == 0 ? 1 : 0 ) * p.Rt0A; }
		else if ( b510 ) { rimK = p.Cb0_6[3]; rimP = p.Cb0_6[2]; }
		else if ( b511 ) { rimK = p.Cb0_7[1]; rimP = p.Cb0_7[0]; }
		else if ( b509 ) { rimK = p.Cb0_7[3]; rimP = p.Cb0_7[2]; }
		else { rimK = p.Cb12_224[1]; rimP = p.Cb12_224[0]; }
		int mdl = p.Model;

		double nlRaw = Vector3.Dot( L, n ), nl = Sat( nlRaw ), nv = Vector3.Dot( n, V );
		bool wrapFlag = ( flags & 71 ) == 65;
		double wrapA = wrapFlag ? p.Cb13_2x : 1, wrapB = wrapFlag ? p.Cb13_2y : 0;
		if ( !( wrapB + transl + nl > 0 ) ) { r.Skipped = true; return r; }
		double s = rough * rough;
		Vector3 diff;
		if ( mdl == 0 )
		{
			double d = Sat( nl * wrapA + wrapB );
			diff = V3( d, d, d );
		}
		else if ( mdl == 2 )
		{
			double pw = Math.Exp( Math.Log( Math.Abs( nlRaw ) ) * p.Cb12_37[1] );
			diff = Mul( a, Sat( Vector3.Dot( L, V ) + 0.5 ) * pw );
		}
		else
		{
			double NL = nlRaw, NV = nv;
			double cosd = Vector3.Dot( L, V ) - NL * NV;
			double term = cosd > 0 ? cosd / Math.Max( NL, NV ) : cosd;
			double A1 = 1 / ( 1 + s * 0.2877934 );
			double single = ( 1 + s * term ) * A1 / Math.PI;
			double P( double x ) => ( ( 0.071443 * x - 0.33218145 ) * x + 0.49188188 ) * x + 0.05710853;
			double ErV = ( 1 + ( 1 - NV ) * s * P( 1 - NV ) ) / ( 1 + s * 0.2877934 );
			double ErL = ( 1 + ( 1 - NL ) * s * P( 1 - NL ) ) / ( 1 + s * 0.2877934 );
			double avg = A1 * ( 1 + s * 0.07248825 );
			double pref = Math.Max( 1e-7, 1 - ErV ) * Math.Max( 1e-7, 1 - ErL ) / Math.PI;
			double[] rho = { a.X, a.Y, a.Z }; var o = new double[3];
			for ( int i = 0; i < 3; i++ )
			{
				double fms = rho[i] * rho[i] * avg / ( 1 - ( 1 - avg ) * rho[i] );
				o[i] = ( pref * fms / Math.Max( 1e-7, 1 - avg ) + single * rho[i] ) * nl;
			}
			diff = V3( o[0], o[1], o[2] );
		}
		// the part of the diffuse that the specular reflection takes away
		var Fd = new double[3];
		if ( p.Cb12_221x > 0 )
		{
			for ( int i = 0; i < 3; i++ )
			{
				double E = p.LutX * f0a[i] + p.LutY, favg = ( 1 - f0a[i] ) * 0.04761905 + f0a[i];
				Fd[i] = Math.Min( E / Math.Max( 1 - ( 1 - E ) * favg, 0.001 ), 1 );
			}
		}
		else
		{
			var h0 = Vector3.Normalize( L + V );
			double x = Sat( 1 - Math.Abs( Vector3.Dot( h0, V ) ) ), x5 = x * x * x * x * x;
			double den = p.Cb13_66[2] + 1 - p.Cb13_66[2] * ( 1 - rough );
			for ( int i = 0; i < 3; i++ ) Fd[i] = x5 * p.Cb13_66[0] * Math.Max( 0, 1 - f0a[i] ) / den + f0a[i];
		}
		diff = V3( ( 1 - Fd[0] ) * diff.X, ( 1 - Fd[1] ) * diff.Y, ( 1 - Fd[2] ) * diff.Z );
		if ( ( mdl & ~2 ) == 0 ) diff = Mul( diff, 1 / Math.PI );
		if ( transl > 0 )
		{
			double lum = a.X * 0.2125 + a.Y * 0.7154 + a.Z * 0.0721;
			if ( p.Cb12_37[2] != 0 )
			{
				var tint = mdl == 0 ? new Vector3( 1, 1, 1 ) : V3( Sat( ( a.X - lum ) * p.Cb12_36[3] + lum ), Sat( ( a.Y - lum ) * p.Cb12_36[3] + lum ), Sat( ( a.Z - lum ) * p.Cb12_36[3] + lum ) );
				double ldv = Vector3.Dot( L, V );
				double pw = Math.Exp( Math.Log( Math.Abs( nlRaw ) ) * p.Cb12_36[2] );
				double e1 = Math.Pow( 2, ( ldv + p.Cb12_36[0] ) * -1.442695 ), e2 = Math.Pow( 2, ( ldv + p.Cb12_36[1] ) * -4.328085 ); // DXIL Exp is base 2
				diff += Mul( tint, transl / Math.PI * pw * ( e2 + e1 ) );
			}
			else
			{
				double w1 = ( nlRaw + 1 ) * 0.5, w2 = ( Vector3.Dot( L, -V ) + 1 ) * 0.5, w3 = Vector3.Dot( n, -V ) + 1;
				double q = w2 * w2; q *= q;
				double bl = ( q - w1 ) * p.Cb12_36[0] + w1;
				var al = mdl == 0 ? new Vector3( 1, 1, 1 ) : a;
				var l1 = V3( al.X * ( 1 - f0.X ) * p.Cb12_36[2], al.Y * ( 1 - f0.Y ) * p.Cb12_36[2], al.Z * ( 1 - f0.Z ) * p.Cb12_36[2] );
				var mix = diff + Mul( l1 - diff, p.Cb12_36[1] * transl );
				diff = mix + Mul( al, transl * 0.5 * p.Cb12_36[3] * w3 * bl );
			}
		}
		r.DiffuseBrdf = diff;

		// ---- specular (GGX) while the sun is above the horizon of the normal
		var spec = Vector3.Zero;
		if ( nlRaw > 0 )
		{
			var hh = Vector3.Normalize( L + V );
			double nh = Sat( Vector3.Dot( n, hh ) ), NL = Sat( nlRaw ), nvAbs = Math.Abs( nv );
			double a2 = rough * rough, a4 = a2 * a2;
			double dn = nh * nh * ( a4 - 1 ) + 1;
			double D = a4 / ( dn * dn * 3.14152 );
			double span = p.Cb0_3[1] - p.Cb0_3[0];
			double ramp = Sat( ( span == 0 ? 1e5 : 1 / span ) * ( p.Distance - p.Cb0_3[0] ) );
			double floorF0 = c518 ? p.Cb0_4[2] : p.Cb0_3[2];
			var f90 = new double[3];
			for ( int i = 0; i < 3; i++ )
			{
				if ( b510 ) f90[i] = p.Cb0_4[0];
				else
				{
					double nearV = Math.Max( floorF0, f0a[i] ), farV = Math.Max( p.Cb0_3[3], f0a[i] );
					f90[i] = b511 ? p.Cb0_4[1] : ( farV - nearV ) * ramp + nearV;
				}
			}
			double xv = Sat( 1 - Math.Abs( Vector3.Dot( hh, V ) ) ), xv5 = xv * xv * xv * xv * xv * p.Cb13_66[0];
			double den2 = p.Cb13_66[2] + 1 - p.Cb13_66[2] * ( 1 - rough );
			double vis;
			if ( p.Cb12_221z > 0 )
			{
				double nv2 = Sat( nv ), prod = 2 * NL * nv2;
				vis = 0.5 / ( ( nv2 + NL - prod ) * a2 + prod );
			}
			else
			{
				double g1 = Math.Sqrt( nvAbs * nvAbs * ( 1 - a4 ) + a4 ) * NL;
				double g2 = Math.Sqrt( NL * NL * ( 1 - a4 ) + a4 ) * nvAbs;
				vis = 0.5 / ( g1 + 0.0001 + g2 );
			}
			var sp = new double[3];
			for ( int i = 0; i < 3; i++ )
			{
				double F = xv5 * Math.Max( 0, f90[i] - f0a[i] ) / den2 + f0a[i];
				sp[i] = vis * D * F;
				if ( p.Cb12_221y > 0 )
				{
					double E = p.LutX * f0a[i] + p.LutY, favg = ( 1 - f0a[i] ) * 0.04761905 + f0a[i];
					double Fm = Math.Min( E / Math.Max( 1 - ( 1 - E ) * favg, 0.001 ), 1 );
					sp[i] *= Fm / Math.Max( E, 0.0001 );
				}
				sp[i] *= NL;
			}
			spec = V3( sp[0], sp[1], sp[2] );
		}
		// rim / back-light term (independent of the horizon test)
		if ( p.Cb0_1xInt != 0 || ( c518 && p.Cb0_1y == 1 ) )
		{
			double lum = a.X * 0.2126 + a.Y * 0.7152 + a.Z * 0.0722;
			double[] ar = { a.X, a.Y, a.Z }; var t = new double[3];
			for ( int i = 0; i < 3; i++ )
			{
				double c = 1.001 - lum - ( ar[i] - lum ) * rimK;
				t[i] = Sat( ( 1 - Math.Exp( Math.Log( c ) * p.Cb12_223[0] ) ) * p.Cb12_223[1] );
			}
			double rim = Sat( Vector3.Dot( n, L ) ) * Math.Pow( 1 - Sat( Vector3.Dot( n, V ) ), 5 ) * rimP;
			spec += V3( rim * t[0], rim * t[1], rim * t[2] );
		}
		r.SpecBrdf = spec;
		// light colour: three colours blended by height and planar distance, times the shadow mask
		double hf = Sat( p.Cb12_219[2] * p.WorldZ + p.Cb12_219[3] ), df = Sat( p.Cb12_219[0] * p.PlanarDist + p.Cb12_219[1] );
		var far = p.Cb13_62 + ( p.Cb13_61 - p.Cb13_62 ) * (float)hf;
		var lc = ( p.Cb13_1 + ( far - p.Cb13_1 ) * (float)df ) * (float)p.ShadowY;
		r.DiffuseLit = lc * diff; r.SpecLit = lc * spec;
		return r;
	}
}
