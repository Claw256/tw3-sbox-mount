HEADER
{
	Description = "Witcher 3 terrain tile: splats the world's ground texture array through the tile's control map (base, overlay, slope threshold, overlay scale), as the game's terrain pixel shader does";
}

FEATURES
{
	#include "common/features.hlsl"
}

MODES
{
	Forward();
	Depth();
}

COMMON
{
	#include "common/shared.hlsl"
}

struct VertexInput
{
	#include "common/vertexinput.hlsl"
};

struct PixelInput
{
	#include "common/pixelinput.hlsl"
};

VS
{
	#include "common/vertex.hlsl"

	PixelInput MainVs( VertexInput v )
	{
		PixelInput i = ProcessVertex( v );
		return FinalizeVertex( i );
	}
}

PS
{
	#include "common/pixel.hlsl"

	SamplerState g_sGround < Filter( Anisotropic ); AddressU( WRAP ); AddressV( WRAP ); >;
	SamplerState g_sMacro < Filter( Bilinear ); AddressU( CLAMP ); AddressV( CLAMP ); >;

	// The tile's control map, one 16-bit word per texel packed into RGBA8 (R = low byte, G = high byte), read with Load.
	CreateInputTexture2D( Control, Linear, 8, "None", "_control", ",0/,0/0", Default4( 0.0, 0.0, 0.0, 1.0 ) );
	Texture2D g_tControl < Channel( RGBA, Box( Control ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	// The tile's macro colour map (a grey lighting map, applied with an overlay blend).
	CreateInputTexture2D( Macro, Linear, 8, "None", "_macro", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tMacro < Channel( RGBA, Box( Macro ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;

	// The world's ground diffuse array, one 2D texture per slice (render attributes cannot be set from a mount, and the engine builds arrays without mips).
	CreateInputTexture2D( Ground0, Srgb, 8, "None", "_ground0", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround0 < Channel( RGBA, Box( Ground0 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground1, Srgb, 8, "None", "_ground1", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround1 < Channel( RGBA, Box( Ground1 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground2, Srgb, 8, "None", "_ground2", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround2 < Channel( RGBA, Box( Ground2 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground3, Srgb, 8, "None", "_ground3", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround3 < Channel( RGBA, Box( Ground3 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground4, Srgb, 8, "None", "_ground4", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround4 < Channel( RGBA, Box( Ground4 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground5, Srgb, 8, "None", "_ground5", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround5 < Channel( RGBA, Box( Ground5 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground6, Srgb, 8, "None", "_ground6", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround6 < Channel( RGBA, Box( Ground6 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground7, Srgb, 8, "None", "_ground7", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround7 < Channel( RGBA, Box( Ground7 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground8, Srgb, 8, "None", "_ground8", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround8 < Channel( RGBA, Box( Ground8 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground9, Srgb, 8, "None", "_ground9", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround9 < Channel( RGBA, Box( Ground9 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground10, Srgb, 8, "None", "_ground10", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround10 < Channel( RGBA, Box( Ground10 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground11, Srgb, 8, "None", "_ground11", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround11 < Channel( RGBA, Box( Ground11 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground12, Srgb, 8, "None", "_ground12", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround12 < Channel( RGBA, Box( Ground12 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground13, Srgb, 8, "None", "_ground13", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround13 < Channel( RGBA, Box( Ground13 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground14, Srgb, 8, "None", "_ground14", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround14 < Channel( RGBA, Box( Ground14 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground15, Srgb, 8, "None", "_ground15", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround15 < Channel( RGBA, Box( Ground15 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground16, Srgb, 8, "None", "_ground16", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround16 < Channel( RGBA, Box( Ground16 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground17, Srgb, 8, "None", "_ground17", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround17 < Channel( RGBA, Box( Ground17 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground18, Srgb, 8, "None", "_ground18", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround18 < Channel( RGBA, Box( Ground18 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground19, Srgb, 8, "None", "_ground19", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround19 < Channel( RGBA, Box( Ground19 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground20, Srgb, 8, "None", "_ground20", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround20 < Channel( RGBA, Box( Ground20 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground21, Srgb, 8, "None", "_ground21", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround21 < Channel( RGBA, Box( Ground21 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground22, Srgb, 8, "None", "_ground22", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround22 < Channel( RGBA, Box( Ground22 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground23, Srgb, 8, "None", "_ground23", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround23 < Channel( RGBA, Box( Ground23 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground24, Srgb, 8, "None", "_ground24", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround24 < Channel( RGBA, Box( Ground24 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground25, Srgb, 8, "None", "_ground25", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround25 < Channel( RGBA, Box( Ground25 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground26, Srgb, 8, "None", "_ground26", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround26 < Channel( RGBA, Box( Ground26 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground27, Srgb, 8, "None", "_ground27", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround27 < Channel( RGBA, Box( Ground27 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground28, Srgb, 8, "None", "_ground28", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround28 < Channel( RGBA, Box( Ground28 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground29, Srgb, 8, "None", "_ground29", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround29 < Channel( RGBA, Box( Ground29 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
	CreateInputTexture2D( Ground30, Srgb, 8, "None", "_ground30", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround30 < Channel( RGBA, Box( Ground30 ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;

	float g_flControlRes < Default( 256 ); Range( 16, 1024 ); UiGroup( "Terrain" ); >;
	// Slope blend width per ground texture: val.x of the world textureParams entry of the texel.s base texture, four to a vector (g_vSoft0.x = texture 0, ... g_vSoft7.z = texture 30).
	float4 g_vSoft0 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;
	float4 g_vSoft1 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;
	float4 g_vSoft2 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;
	float4 g_vSoft3 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;
	float4 g_vSoft4 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;
	float4 g_vSoft5 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;
	float4 g_vSoft6 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;
	float4 g_vSoft7 < Default4( 0.25, 0.25, 0.25, 0.25 ); UiGroup( "Terrain" ); >;

	float Softness( int nSlice )
	{
		float4 v = g_vSoft0;
		switch ( nSlice >> 2 ) { case 1: v = g_vSoft1; break; case 2: v = g_vSoft2; break; case 3: v = g_vSoft3; break; case 4: v = g_vSoft4; break; case 5: v = g_vSoft5; break; case 6: v = g_vSoft6; break; case 7: v = g_vSoft7; break; }
		switch ( nSlice & 3 ) { case 1: return v.y; case 2: return v.z; case 3: return v.w; }
		return v.x;
	}

	static const float g_flScales[7] = { 0.333, 0.166, 0.05, 0.025, 0.0125, 0.007, 0.0035 };
	static const float g_flSlopeThresholds[8] = { 0.0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.98 };

	uint LoadControl( int2 vTexel )
	{
		int nRes = (int)g_flControlRes;
		vTexel = clamp( vTexel, int2( 0, 0 ), int2( nRes - 1, nRes - 1 ) );
		float4 vTexel4 = g_tControl.Load( int3( vTexel, 0 ) );
		return (uint)( vTexel4.r * 255.0 + 0.5 ) | ( (uint)( vTexel4.g * 255.0 + 0.5 ) << 8 );
	}

	// Linear colour of ground texture nSlice.
	float3 SampleGround( int nSlice, float2 vUv, float2 vDdx, float2 vDdy )
	{
		switch ( nSlice )
		{
			case 0: return g_tGround0.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 1: return g_tGround1.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 2: return g_tGround2.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 3: return g_tGround3.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 4: return g_tGround4.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 5: return g_tGround5.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 6: return g_tGround6.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 7: return g_tGround7.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 8: return g_tGround8.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 9: return g_tGround9.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 10: return g_tGround10.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 11: return g_tGround11.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 12: return g_tGround12.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 13: return g_tGround13.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 14: return g_tGround14.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 15: return g_tGround15.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 16: return g_tGround16.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 17: return g_tGround17.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 18: return g_tGround18.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 19: return g_tGround19.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 20: return g_tGround20.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 21: return g_tGround21.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 22: return g_tGround22.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 23: return g_tGround23.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 24: return g_tGround24.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 25: return g_tGround25.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 26: return g_tGround26.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 27: return g_tGround27.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 28: return g_tGround28.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 29: return g_tGround29.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
			case 30: return g_tGround30.SampleGrad( g_sGround, vUv, vDdx, vDdy ).rgb;
		}

		return float3( 0.5, 0.5, 0.5 );
	}

	float4 MainPs( PixelInput i ) : SV_Target0
	{
		Material m = Material::Init( i );

		// Absolute world position in RED metres: engine (x, y, z) inches is RED (-y, x, z) metres.
		float3 vWorld = i.vPositionWithOffsetWs.xyz + g_vCameraPositionWs;
		float3 vRed = float3( -vWorld.y, vWorld.x, vWorld.z ) * 0.0254;
		float3 vN = normalize( i.vNormalWs );
		float3 vNRed = float3( -vN.y, vN.x, vN.z );

		// Triplanar weights as the game computes them: max( |n| - 0.576, 0 ), normalised.
		float3 vW = max( abs( vNRed ) - 0.576, 0.0 );
		vW /= max( vW.x + vW.y + vW.z, 1e-4 );
		float flSlope = saturate( sqrt( saturate( 1.0 - vNRed.z * vNRed.z ) ) / max( abs( vNRed.z ), 1e-4 ) );

		// Four neighbouring control texels, blended bilinearly by hand.
		float2 vTexelPos = i.vTextureCoords.xy * g_flControlRes - 0.5;
		int2 vTexel0 = (int2)floor( vTexelPos );
		float2 vFrac = frac( vTexelPos );
		float vWeights[4] = { ( 1 - vFrac.x ) * ( 1 - vFrac.y ), vFrac.x * ( 1 - vFrac.y ), ( 1 - vFrac.x ) * vFrac.y, vFrac.x * vFrac.y };
		int2 vOffsets[4] = { int2( 0, 0 ), int2( 1, 0 ), int2( 0, 1 ), int2( 1, 1 ) };

		float3 vAlbedo = 0;
		float2 vDdxBase = ddx( vRed.xy ) * g_flScales[0];
		float2 vDdyBase = ddy( vRed.xy ) * g_flScales[0];

		[unroll]
		for ( int k = 0; k < 4; k++ )
		{
			uint nControl = LoadControl( vTexel0 + vOffsets[k] );
			int nBase = max( (int)( nControl & 31 ) - 1, 0 );
			int nOverlay = max( (int)( ( nControl >> 5 ) & 31 ) - 1, 0 );
			float flThreshold = g_flSlopeThresholds[( nControl >> 10 ) & 7];
			float flScale = g_flScales[min( ( nControl >> 13 ) & 7, 6 )];

			// Base: planar, 3 m repeat. Overlay: triplanar at the texel's own scale.
			float3 vBase = SampleGround( nBase, vRed.xy * g_flScales[0], vDdxBase, vDdyBase );
			float2 vDdxS = ddx( vRed.xy ) * flScale;
			float2 vDdyS = ddy( vRed.xy ) * flScale;
			float3 vOverlay = 0;
			if ( vW.z > 0 ) vOverlay += SampleGround( nOverlay, vRed.xy * flScale, vDdxS, vDdyS ) * vW.z;
			if ( vW.y > 0 ) vOverlay += SampleGround( nOverlay, vRed.xz * flScale, ddx( vRed.xz ) * flScale, ddy( vRed.xz ) * flScale ) * vW.y;
			if ( vW.x > 0 ) vOverlay += SampleGround( nOverlay, vRed.yz * flScale, ddx( vRed.yz ) * flScale, ddy( vRed.yz ) * flScale ) * vW.x;

			// The overlay shows where the slope (tan of the angle, capped at 1) is above the texel's threshold.
			float flT = saturate( ( flSlope - flThreshold ) / max( saturate( Softness( nBase ) + flThreshold ) - flThreshold, 1e-3 ) );
			vAlbedo += lerp( vBase, vOverlay, flT ) * vWeights[k];
		}

		// Macro map: the game overlay-blends the albedo with it ( 2 a m below 0.5, 1 - 2 ( 1 - a ) ( 1 - m ) above ).
		float3 vMacro = g_tMacro.Sample( g_sMacro, i.vTextureCoords.xy ).rgb;
		float3 vAlbedoSrgb = pow( saturate( vAlbedo ), 1.0 / 2.2 );
		float3 vLow = 2.0 * vAlbedoSrgb * vMacro;
		float3 vHigh = 1.0 - 2.0 * ( 1.0 - vAlbedoSrgb ) * ( 1.0 - vMacro );
		float3 vOut = float3( vMacro.r < 0.5 ? vLow.r : vHigh.r, vMacro.g < 0.5 ? vLow.g : vHigh.g, vMacro.b < 0.5 ? vLow.b : vHigh.b );

		m.Albedo = pow( saturate( vOut ), 2.2 );
		m.Normal = i.vNormalWs;
		m.TextureCoords = i.vTextureCoords.xy;
		m.Roughness = 0.9;
		m.Metalness = 0;
		m.AmbientOcclusion = 1;
		m.TintMask = 1;
		m.Opacity = 1;
		m.Emission = 0;
		m.Transmission = 0;

		return ShadingModelStandard::Shade( i, m );
	}
}
