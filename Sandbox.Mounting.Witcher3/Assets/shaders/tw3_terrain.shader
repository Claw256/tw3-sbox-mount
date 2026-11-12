// Witcher 3 terrain tile shader. Reproduces the game's terrain pixel shader as recovered in docs/SHADER_FORMULAS.md section 8
// (levels\<world>\terrain_material.w2mg, tag 0x2105), steps 1-9, in the game's RED world space (metres, z up) and gamma-encoded colour space.
//
// Mapping of the code to section 8 (S1 ... S9 = step numbers):
//   S1  control word decode (LoadControl, the loop in MainPs): base, overlay, slope threshold index, scale index, per control-texel neighbour.
//   S2  base layer: planar ground diffuse + ground normal (rgb tangent normal, a gloss) at worldPos.xy * 0.333 (RED metres).
//   S3  overlay layer: triplanar (weights max( |n| - 0.576, 0 ) normalised; XZ plane ( -x, -z ) * s, XY plane ( x, y ) * s, YZ plane ( -y, -z ) * s),
//       normal green flipped on the YZ plane always and on the XZ plane when n.y < 0; s = g_flScales[ scaleIdx ].
//       All sampled RAW (no sRGB decode), because the whole blend chain of the game runs on gamma-encoded values; pow( x, 2.2 ) happens once at the very end.
//   S1-S3 "bilinear sum": the four control-texel neighbours are blended by hand with weights w_k; every sample and every per-slot constant is accumulated
//       with w_k first and steps 4-9 run once on the accumulated values (one global s).
//   S4  bn / on = normalize( sum w_k ( normal.rgb - 0.5 ) ), rotated by the frame T = normalize( 1 - n.x^2, -n.x n.y, -n.x n.z ), B = n x T, N = n;
//       ( gx, gy ) = lerp( ow.xy / ow.z, bw.xy / bw.z, m ) with m = val.z of the overlay; N_blend = normalize( gx, gy, 1 ).
//   S5  slope weight s = sat( ( tanSat - st ) / ( sat( soft + st ) - st ) ), tanSat = sat( tan( acos( sat( v.z / |v| ) ) ) ), v = lerp( ow, up, val.y[overlay] * n.z ),
//       st = slopeThresholds[ slopeIdx ], soft = val.x of the BASE texture.
//   S6  N_final = normalize( lerp( N_blend, ow, s ) ) -> m.Normal (RED to engine: ( y, -x, z )).
//   S7  gloss = lerp( base normal.a, overlay normal.a, s ) -> m.Roughness = 1 - gloss (mapping assumed).
//   S8  a = lerp( base diffuse, overlay diffuse, s ); macro map m = g_tMacro.r for all channels; overlay blend per channel; rim = pow( sat( 1 - N_final.V ), 16 ) * val2.w;
//       albedo = sat( rim + blend ), converted once with pow( x, 2.2 ).
//   S9  specular F0 = pow( sat( pow( sc, 2.2 ) * ( ( 1 - gloss ) * rs + 3 ( rb - 0.5 ) ) ), 1 / 2.2 ) is computed (flF0 below) but not used: s&box Material has no spec colour input.
//
// Material inputs (set from MeshLoader.CreateTerrain): g_tControl, g_tMacro, g_tGround0..14, g_tNrm0..14, g_flControlRes, g_vVal0..14 ( val: x softness, y flatten, z normal blend, w unused ),
// g_vValB0..14 ( val2: x specular colour, y 0.5 + RSpecBase / 3, z RSpecScale, w rim strength ). ( g_vValB because g_vVal2<n> would collide with g_vVal<n> for n = 20..29. )
//
// The ids in the control map are per-tile COMPACT indices 0..14 (TerrainTileLoader.ReadControl keeps the tile's 15 most used ground ids), so the 5-bit fields are unchanged; slot k of every
// input is that tile's k-th id, and unused slots are bound to a 1x1 grey / flat normal. 15 + 15 + control + macro = 32 textures (the engine's slot table has a 64-bit mask).
//
// To verify live: see the checklist at the end of the file.

HEADER
{
	Description = "Witcher 3 terrain tile: the game's terrain pixel shader (control-map splat of base and triplanar overlay ground textures, slope weight, normal blend, macro colour map, rim) in RED space";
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
	// Read RAW (Linear, SrgbRead( false )): the game blends gamma-encoded values.
	CreateInputTexture2D( Ground0, Linear, 8, "None", "_ground0", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround0 < Channel( RGBA, Box( Ground0 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground1, Linear, 8, "None", "_ground1", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround1 < Channel( RGBA, Box( Ground1 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground2, Linear, 8, "None", "_ground2", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround2 < Channel( RGBA, Box( Ground2 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground3, Linear, 8, "None", "_ground3", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround3 < Channel( RGBA, Box( Ground3 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground4, Linear, 8, "None", "_ground4", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround4 < Channel( RGBA, Box( Ground4 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground5, Linear, 8, "None", "_ground5", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround5 < Channel( RGBA, Box( Ground5 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground6, Linear, 8, "None", "_ground6", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround6 < Channel( RGBA, Box( Ground6 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground7, Linear, 8, "None", "_ground7", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround7 < Channel( RGBA, Box( Ground7 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground8, Linear, 8, "None", "_ground8", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround8 < Channel( RGBA, Box( Ground8 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground9, Linear, 8, "None", "_ground9", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround9 < Channel( RGBA, Box( Ground9 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground10, Linear, 8, "None", "_ground10", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround10 < Channel( RGBA, Box( Ground10 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground11, Linear, 8, "None", "_ground11", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround11 < Channel( RGBA, Box( Ground11 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground12, Linear, 8, "None", "_ground12", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround12 < Channel( RGBA, Box( Ground12 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground13, Linear, 8, "None", "_ground13", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround13 < Channel( RGBA, Box( Ground13 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Ground14, Linear, 8, "None", "_ground14", ",0/,0/0", Default4( 0.5, 0.5, 0.5, 1.0 ) );
	Texture2D g_tGround14 < Channel( RGBA, Box( Ground14 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;

	// The world's ground normal array, one 2D texture per slice: rgb = tangent-space normal, a = gloss. Also read raw.
	CreateInputTexture2D( Nrm0, Linear, 8, "None", "_nrm0", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm0 < Channel( RGBA, Box( Nrm0 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm1, Linear, 8, "None", "_nrm1", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm1 < Channel( RGBA, Box( Nrm1 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm2, Linear, 8, "None", "_nrm2", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm2 < Channel( RGBA, Box( Nrm2 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm3, Linear, 8, "None", "_nrm3", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm3 < Channel( RGBA, Box( Nrm3 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm4, Linear, 8, "None", "_nrm4", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm4 < Channel( RGBA, Box( Nrm4 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm5, Linear, 8, "None", "_nrm5", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm5 < Channel( RGBA, Box( Nrm5 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm6, Linear, 8, "None", "_nrm6", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm6 < Channel( RGBA, Box( Nrm6 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm7, Linear, 8, "None", "_nrm7", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm7 < Channel( RGBA, Box( Nrm7 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm8, Linear, 8, "None", "_nrm8", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm8 < Channel( RGBA, Box( Nrm8 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm9, Linear, 8, "None", "_nrm9", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm9 < Channel( RGBA, Box( Nrm9 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm10, Linear, 8, "None", "_nrm10", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm10 < Channel( RGBA, Box( Nrm10 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm11, Linear, 8, "None", "_nrm11", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm11 < Channel( RGBA, Box( Nrm11 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm12, Linear, 8, "None", "_nrm12", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm12 < Channel( RGBA, Box( Nrm12 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm13, Linear, 8, "None", "_nrm13", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm13 < Channel( RGBA, Box( Nrm13 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;
	CreateInputTexture2D( Nrm14, Linear, 8, "None", "_nrm14", ",0/,0/0", Default4( 0.5, 0.5, 1.0, 0.5 ) );
	Texture2D g_tNrm14 < Channel( RGBA, Box( Nrm14 ), Linear ); OutputFormat( RGBA8888 ); SrgbRead( false ); >;

	float g_flControlRes < Default( 256 ); Range( 16, 1024 ); UiGroup( "Terrain" ); >;

	// Per ground texture constants of the world's textureParams (docs/SHADER_FORMULAS.md section 8): g_vVal<n> = val ( x slope softness of the base texture, y flatten of the overlay,
	// z overlay-vs-base normal blend, w unused ), g_vValB<n> = val2 ( x specular colour, y 0.5 + RSpecBase / 3, z RSpecScale, w rim strength ). Defaults are the shader's own.
	float4 g_vVal0 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal1 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal2 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal3 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal4 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal5 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal6 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal7 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal8 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal9 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal10 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal11 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal12 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal13 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vVal14 < Default4( 0.25, 0.0, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB0 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB1 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB2 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB3 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB4 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB5 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB6 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB7 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB8 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB9 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB10 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB11 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB12 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB13 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;
	float4 g_vValB14 < Default4( 0.13725, 0.5, 1.0, 0.0 ); UiGroup( "Terrain" ); >;

	float4 GetVal( int nSlot )
	{
		switch ( nSlot )
		{
			case 1: return g_vVal1;
			case 2: return g_vVal2;
			case 3: return g_vVal3;
			case 4: return g_vVal4;
			case 5: return g_vVal5;
			case 6: return g_vVal6;
			case 7: return g_vVal7;
			case 8: return g_vVal8;
			case 9: return g_vVal9;
			case 10: return g_vVal10;
			case 11: return g_vVal11;
			case 12: return g_vVal12;
			case 13: return g_vVal13;
			case 14: return g_vVal14;
		}

		return g_vVal0;
	}

	float4 GetValB( int nSlot )
	{
		switch ( nSlot )
		{
			case 1: return g_vValB1;
			case 2: return g_vValB2;
			case 3: return g_vValB3;
			case 4: return g_vValB4;
			case 5: return g_vValB5;
			case 6: return g_vValB6;
			case 7: return g_vValB7;
			case 8: return g_vValB8;
			case 9: return g_vValB9;
			case 10: return g_vValB10;
			case 11: return g_vValB11;
			case 12: return g_vValB12;
			case 13: return g_vValB13;
			case 14: return g_vValB14;
		}

		return g_vValB0;
	}

	static const float g_flBaseScale = 0.333;
	static const float g_flScales[7] = { 0.333, 0.166, 0.05, 0.025, 0.0125, 0.007, 0.0035 };
	static const float g_flSlopeThresholds[8] = { 0.0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.98 };

	uint LoadControl( int2 vTexel )
	{
		int nRes = (int)g_flControlRes;
		vTexel = clamp( vTexel, int2( 0, 0 ), int2( nRes - 1, nRes - 1 ) );
		float4 vTexel4 = g_tControl.Load( int3( vTexel, 0 ) );
		return (uint)( vTexel4.r * 255.0 + 0.5 ) | ( (uint)( vTexel4.g * 255.0 + 0.5 ) << 8 );
	}

	// Raw ground diffuse of slice nSlice (gamma-encoded; no sRGB decode).
	float4 SampleGround( int nSlice, float2 vUv, float2 vDdx, float2 vDdy )
	{
		switch ( nSlice )
		{
			case 0: return g_tGround0.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 1: return g_tGround1.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 2: return g_tGround2.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 3: return g_tGround3.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 4: return g_tGround4.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 5: return g_tGround5.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 6: return g_tGround6.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 7: return g_tGround7.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 8: return g_tGround8.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 9: return g_tGround9.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 10: return g_tGround10.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 11: return g_tGround11.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 12: return g_tGround12.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 13: return g_tGround13.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 14: return g_tGround14.SampleGrad( g_sGround, vUv, vDdx, vDdy );
		}

		return float4( 0.5, 0.5, 0.5, 1.0 );
	}

	// Raw ground normal of slice nSlice: rgb = tangent-space normal (0..1), a = gloss.
	float4 SampleNormal( int nSlice, float2 vUv, float2 vDdx, float2 vDdy )
	{
		switch ( nSlice )
		{
			case 0: return g_tNrm0.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 1: return g_tNrm1.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 2: return g_tNrm2.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 3: return g_tNrm3.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 4: return g_tNrm4.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 5: return g_tNrm5.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 6: return g_tNrm6.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 7: return g_tNrm7.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 8: return g_tNrm8.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 9: return g_tNrm9.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 10: return g_tNrm10.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 11: return g_tNrm11.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 12: return g_tNrm12.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 13: return g_tNrm13.SampleGrad( g_sGround, vUv, vDdx, vDdy );
			case 14: return g_tNrm14.SampleGrad( g_sGround, vUv, vDdx, vDdy );
		}

		return float4( 0.5, 0.5, 1.0, 0.5 );
	}

	// Division that keeps the sign of the divisor and never divides by ~0 (the game divides raw; this only guards vertical normals).
	float SafeDivisor( float flZ )
	{
		return abs( flZ ) < 1e-3 ? ( flZ < 0.0 ? -1e-3 : 1e-3 ) : flZ;
	}

	float3 SafeNormalize( float3 v )
	{
		return v / max( length( v ), 1e-5 );
	}

	float4 MainPs( PixelInput i ) : SV_Target0
	{
		Material m = Material::Init( i );

		// Absolute world position in RED metres: engine (x, y, z) inches is RED (-y, x, z) metres.
		float3 vWorld = i.vPositionWithOffsetWs.xyz + g_vCameraPositionWs;
		float3 vRed = float3( -vWorld.y, vWorld.x, vWorld.z ) * 0.0254;
		float3 vN = normalize( i.vNormalWs );
		float3 vNRed = float3( -vN.y, vN.x, vN.z );
		float3 vToCamera = -i.vPositionWithOffsetWs.xyz;
		float3 vVRed = normalize( float3( -vToCamera.y, vToCamera.x, vToCamera.z ) );

		// Derivatives of the RED position, taken once outside any branch.
		float3 vDdx = ddx( vRed );
		float3 vDdy = ddy( vRed );

		// S3: triplanar weights max( |n| - 0.576, 0 ), normalised ( x = YZ plane, y = XZ plane, z = XY plane ).
		float3 vW = max( abs( vNRed ) - 0.576, 0.0 );
		vW /= max( vW.x + vW.y + vW.z, 1e-4 );
		bool bFlipXz = vNRed.y < 0.0;

		// S1: four neighbouring control texels, blended bilinearly by hand.
		float2 vTexelPos = i.vTextureCoords.xy * g_flControlRes - 0.5;
		int2 vTexel0 = (int2)floor( vTexelPos );
		float2 vFrac = frac( vTexelPos );
		float vWeights[4] = { ( 1 - vFrac.x ) * ( 1 - vFrac.y ), vFrac.x * ( 1 - vFrac.y ), ( 1 - vFrac.x ) * vFrac.y, vFrac.x * vFrac.y };
		int2 vOffsets[4] = { int2( 0, 0 ), int2( 1, 0 ), int2( 0, 1 ), int2( 1, 1 ) };

		// Bilinear sums ( sum_k w_k * ... ).
		float3 vBaseDiffuse = 0;
		float3 vBaseNormal = 0;
		float flBaseGloss = 0;
		float3 vOverlayDiffuse = 0;
		float3 vOverlayNormal = 0;
		float flOverlayGloss = 0;
		float flThreshold = 0;
		float flSoftness = 0;
		float flFlatten = 0;
		float flNormalBlend = 0;
		float flRimBase = 0;
		float flRimOverlay = 0;
		float flSpecColourBase = 0;
		float flSpecColourOverlay = 0;
		float flSpecBaseBase = 0;
		float flSpecBaseOverlay = 0;
		float flSpecScaleBase = 0;
		float flSpecScaleOverlay = 0;

		// S2: base layer UV and its derivatives.
		float2 vBaseUv = vRed.xy * g_flBaseScale;
		float2 vBaseDdx = vDdx.xy * g_flBaseScale;
		float2 vBaseDdy = vDdy.xy * g_flBaseScale;

		[unroll]
		for ( int k = 0; k < 4; k++ )
		{
			float flWeight = vWeights[k];
			if ( flWeight <= 0.0 )
				continue;

			// S1: control word.
			uint nControl = LoadControl( vTexel0 + vOffsets[k] );
			int nBase = max( (int)( nControl & 31 ) - 1, 0 );
			int nOverlay = max( (int)( ( nControl >> 5 ) & 31 ) - 1, 0 );
			float flSlopeThreshold = g_flSlopeThresholds[( nControl >> 10 ) & 7];
			float flScale = g_flScales[min( ( nControl >> 13 ) & 7, 6 )];

			// S2: base layer.
			float4 vBaseD = SampleGround( nBase, vBaseUv, vBaseDdx, vBaseDdy );
			float4 vBaseN = SampleNormal( nBase, vBaseUv, vBaseDdx, vBaseDdy );
			vBaseDiffuse += vBaseD.rgb * flWeight;
			vBaseNormal += ( vBaseN.rgb - 0.5 ) * flWeight;
			flBaseGloss += vBaseN.a * flWeight;

			// S3: overlay layer, triplanar at the texel's own scale.
			float3 vOverlayD = 0;
			float3 vOverlayN = 0;
			float flOverlayA = 0;

			if ( vW.y > 0.0 )
			{
				// XZ plane: ( -x, -z ) * s
				float2 vUv = float2( -vRed.x, -vRed.z ) * flScale;
				float2 vUvDdx = float2( -vDdx.x, -vDdx.z ) * flScale;
				float2 vUvDdy = float2( -vDdy.x, -vDdy.z ) * flScale;
				float4 vD = SampleGround( nOverlay, vUv, vUvDdx, vUvDdy );
				float4 vNs = SampleNormal( nOverlay, vUv, vUvDdx, vUvDdy );
				if ( bFlipXz )
					vNs.g = 1.0 - vNs.g;
				vOverlayD += vD.rgb * vW.y;
				vOverlayN += ( vNs.rgb - 0.5 ) * vW.y;
				flOverlayA += vNs.a * vW.y;
			}

			if ( vW.z > 0.0 )
			{
				// XY plane: ( x, y ) * s
				float2 vUv = vRed.xy * flScale;
				float2 vUvDdx = vDdx.xy * flScale;
				float2 vUvDdy = vDdy.xy * flScale;
				float4 vD = SampleGround( nOverlay, vUv, vUvDdx, vUvDdy );
				float4 vNs = SampleNormal( nOverlay, vUv, vUvDdx, vUvDdy );
				vOverlayD += vD.rgb * vW.z;
				vOverlayN += ( vNs.rgb - 0.5 ) * vW.z;
				flOverlayA += vNs.a * vW.z;
			}

			if ( vW.x > 0.0 )
			{
				// YZ plane: ( -y, -z ) * s, green always flipped
				float2 vUv = float2( -vRed.y, -vRed.z ) * flScale;
				float2 vUvDdx = float2( -vDdx.y, -vDdx.z ) * flScale;
				float2 vUvDdy = float2( -vDdy.y, -vDdy.z ) * flScale;
				float4 vD = SampleGround( nOverlay, vUv, vUvDdx, vUvDdy );
				float4 vNs = SampleNormal( nOverlay, vUv, vUvDdx, vUvDdy );
				vNs.g = 1.0 - vNs.g;
				vOverlayD += vD.rgb * vW.x;
				vOverlayN += ( vNs.rgb - 0.5 ) * vW.x;
				flOverlayA += vNs.a * vW.x;
			}

			vOverlayDiffuse += vOverlayD * flWeight;
			vOverlayNormal += vOverlayN * flWeight;
			flOverlayGloss += flOverlayA * flWeight;

			// Per-slot constants of this neighbour's base and overlay ids.
			float4 vValBase = GetVal( nBase );
			float4 vValOverlay = GetVal( nOverlay );
			float4 vValBBase = GetValB( nBase );
			float4 vValBOverlay = GetValB( nOverlay );
			flThreshold += flSlopeThreshold * flWeight;
			flSoftness += vValBase.x * flWeight;
			flFlatten += vValOverlay.y * flWeight;
			flNormalBlend += vValOverlay.z * flWeight;
			flRimBase += vValBBase.w * flWeight;
			flRimOverlay += vValBOverlay.w * flWeight;
			flSpecColourBase += vValBBase.x * flWeight;
			flSpecColourOverlay += vValBOverlay.x * flWeight;
			flSpecBaseBase += vValBBase.y * flWeight;
			flSpecBaseOverlay += vValBOverlay.y * flWeight;
			flSpecScaleBase += vValBBase.z * flWeight;
			flSpecScaleOverlay += vValBOverlay.z * flWeight;
		}

		// S4: tangent-space normals into RED world space with the terrain frame ( T, B, n ).
		float3 vBaseTs = SafeNormalize( vBaseNormal );
		float3 vOverlayTs = SafeNormalize( vOverlayNormal );
		float3 vT = SafeNormalize( float3( 1.0 - vNRed.x * vNRed.x, -vNRed.x * vNRed.y, -vNRed.x * vNRed.z ) );
		float3 vB = cross( vNRed, vT );
		float3 vBaseWs = vBaseTs.x * vT + vBaseTs.y * vB + vBaseTs.z * vNRed;
		float3 vOverlayWs = vOverlayTs.x * vT + vOverlayTs.y * vB + vOverlayTs.z * vNRed;
		float2 vGradient = lerp( vOverlayWs.xy / SafeDivisor( vOverlayWs.z ), vBaseWs.xy / SafeDivisor( vBaseWs.z ), flNormalBlend );
		float3 vNBlend = normalize( float3( vGradient, 1.0 ) );

		// S5: slope weight.
		float3 vSlope = lerp( vOverlayWs, float3( 0, 0, 1 ), flFlatten * vNRed.z );
		float flCos = saturate( vSlope.z / max( length( vSlope ), 1e-5 ) );
		float flTanSat = saturate( sqrt( saturate( 1.0 - flCos * flCos ) ) / max( flCos, 1e-4 ) );
		float flSlopeWeight = saturate( ( flTanSat - flThreshold ) / max( saturate( flSoftness + flThreshold ) - flThreshold, 1e-4 ) );

		// S6: final normal ( RED space ).
		float3 vNFinal = SafeNormalize( lerp( vNBlend, vOverlayWs, flSlopeWeight ) );

		// S7: gloss.
		float flGloss = lerp( flBaseGloss, flOverlayGloss, flSlopeWeight );

		// S8: albedo ( gamma-encoded ), macro overlay blend with the macro map's r for all channels, rim.
		float3 vAlbedoSrgb = saturate( lerp( vBaseDiffuse, vOverlayDiffuse, flSlopeWeight ) );
		float flMacro = g_tMacro.Sample( g_sMacro, i.vTextureCoords.xy ).r;
		float3 vBlendLow = 2.0 * vAlbedoSrgb * flMacro;
		float3 vBlendHigh = 1.0 - 2.0 * ( 1.0 - vAlbedoSrgb ) * ( 1.0 - flMacro );
		float3 vBlend = flMacro < 0.5 ? vBlendLow : vBlendHigh;
		float flRim = pow( saturate( 1.0 - dot( vNFinal, vVRed ) ), 16.0 ) * lerp( flRimBase, flRimOverlay, flSlopeWeight );
		float3 vOut = saturate( flRim + vBlend );

		// S9: the game's specular F0 ( grey ). s&box Material has no specular colour input, so it is computed but not used; roughness is 1 - gloss ( mapping assumed ).
		float flSpecColour = lerp( flSpecColourBase, flSpecColourOverlay, flSlopeWeight );
		float flSpecBase = lerp( flSpecBaseBase, flSpecBaseOverlay, flSlopeWeight );
		float flSpecScale = lerp( flSpecScaleBase, flSpecScaleOverlay, flSlopeWeight );
		float flF0 = pow( saturate( pow( saturate( flSpecColour ), 2.2 ) * ( ( 1.0 - flGloss ) * flSpecScale + 3.0 * ( flSpecBase - 0.5 ) ) ), 1.0 / 2.2 );

		m.Albedo = pow( vOut, 2.2 );
		m.Normal = normalize( float3( vNFinal.y, -vNFinal.x, vNFinal.z ) );
		m.TextureCoords = i.vTextureCoords.xy;
		m.Roughness = saturate( 1.0 - flGloss );
		m.Metalness = 0;
		m.AmbientOcclusion = 1;
		m.TintMask = 1;
		m.Opacity = 1;
		m.Emission = 0;
		m.Transmission = 0;

		return ShadingModelStandard::Shade( i, m );
	}
}

// Live checklist for the lead ( the shader could not be compiled or run where it was written ):
//  1. Compile: no errors from the 30 ground/normal texture inputs / 30 float4 inputs, the 15-case switches, `continue` inside the [unroll] loop, SrgbRead( false ) on RGBA8888 slices.
//     The material binds 32 textures (the engine slot table has a 64-bit mask); do not raise the slot count. Unused flF0 may need to be consumed if the compiler complains.
//  2. Tile edges: no visible seams between tiles ( control texels clamp at the tile edge, as before ).
//  3. Brightness: the macro blend now runs on raw ( gamma ) values with pow( x, 2.2 ) once at the end; compare against the game and the previous build.
//  4. Slope: steep areas should turn to the overlay ( rock ) through s ( S5 ); flat ground should stay on the base; check softness / flatten read from the right slots.
//  5. Normals: lighting should respond to the ground normal maps; check the green channel ( overlay flip on YZ and on XZ when n.y < 0 ) and that the result is not mirrored
//     ( RED to engine is ( y, -x, z ) ).
//  6. Rim: pow( 1 - N.V, 16 ) * val2.w should be a faint glow at grazing angles only; if it appears everywhere, V ( vector to the camera ) or its sign is wrong.
//  7. Macro look: m = g_tMacro.r drives all three channels ( no per-channel macro colour ).
//  8. Roughness = 1 - gloss is an assumption ( the game's F0 and lighting are not reproduced ).
