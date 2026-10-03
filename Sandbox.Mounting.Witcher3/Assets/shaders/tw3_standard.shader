HEADER
{
	Description = "Witcher 3 static mesh material: diffuse, normal map, optional alpha test, alpha blending (additive too) and two-sided rendering";
}

FEATURES
{
	#include "common/features.hlsl"

	Feature( F_ALPHA_TEST, 0..1, "Alpha test" );
	Feature( F_TRANSLUCENT, 0..1, "Alpha blend (F_ADDITIVE_BLEND makes it additive)" );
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
	// S_TRANSLUCENT switches on SRC_ALPHA blending and turns depth writes off (sbox_pixel.fxc); S_ADDITIVE_BLEND makes the destination factor ONE.
	StaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) );
	StaticCombo( S_ADDITIVE_BLEND, F_ADDITIVE_BLEND, Sys( ALL ) );

	#include "common/pixel.hlsl"

	RenderState( CullMode, F_RENDER_BACKFACES ? NONE : DEFAULT );

	SamplerState g_sSampler0 < Filter( Anisotropic ); AddressU( WRAP ); AddressV( WRAP ); >;
	CreateInputTexture2D( Color, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.00, 1.00, 1.00, 1.00 ) );
	CreateInputTexture2D( Normal, Linear, 8, "None", "_normal", ",0/,0/0", Default4( 0.50, 0.50, 1.00, 1.00 ) );
	Texture2D g_tColor < Channel( RGBA, Box( Color ), Srgb ); OutputFormat( DXT5 ); SrgbRead( true ); >;
	Texture2D g_tNormal < Channel( RGBA, Box( Normal ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;

	float g_flAlphaCutoff < Default( 0.5 ); Range( 0, 1 ); UiGroup( "Material" ); >;

	// Blended materials only (S_TRANSLUCENT); all off by default.
	float g_flDiffuseAlphaMix < Default( 0 ); Range( 0, 1 ); UiGroup( "Translucent" ); >;
	float g_flSoftDepth < Default( 0 ); Range( 0, 1000 ); UiGroup( "Translucent" ); >;
	float2 g_vFadeOut < Default2( 0, 0 ); Range2( 0, 0, 10000, 10000 ); UiGroup( "Translucent" ); >;
	float2 g_vFadeIn < Default2( 0, 0 ); Range2( 0, 0, 10000, 10000 ); UiGroup( "Translucent" ); >;
	float g_flFresnelPower < Default( 0 ); Range( 0, 10 ); UiGroup( "Translucent" ); >;

	float4 MainPs( PixelInput i ) : SV_Target0
	{
		Material m = Material::Init( i );

		float4 vColor = Tex2DS( g_tColor, g_sSampler0, i.vTextureCoords.xy );
		float4 vNormal = Tex2DS( g_tNormal, g_sSampler0, i.vTextureCoords.xy );

		#if ( F_ALPHA_TEST )
			clip( vColor.a - g_flAlphaCutoff );
		#endif

		// Witcher 3 normal maps keep X and Y in the first two channels; Z is rebuilt (layout still to be verified against real textures).
		float2 vXY = vNormal.rg * 2.0 - 1.0;
		float3 vNormalTs = float3( vXY, sqrt( saturate( 1.0 - dot( vXY, vXY ) ) ) );

		m.Albedo = vColor.rgb;
		m.Normal = TransformNormal( vNormalTs, i.vNormalWs, i.vTangentUWs, i.vTangentVWs );
		m.TextureCoords = i.vTextureCoords.xy;
		m.Roughness = 0.8;
		m.Metalness = 0;
		m.AmbientOcclusion = 1;
		m.TintMask = 1;
		// Blended materials: opacity = saturate( scale * [diffuse alpha] * soft depth fade * distance fades * fresnel ). Each factor is switched on by its parameter
		// (the mount sets them per material graph from the opacity expressions read out of the game's compiled pixel shaders). Distances are in metres (units are inches).
		#if ( S_TRANSLUCENT )
			float flOpacity = g_flOpacityScale;
			if ( g_flDiffuseAlphaMix > 0.0 )
				flOpacity *= vColor.a;

			if ( g_flSoftDepth > 0.0 )
			{
				float flSceneZ = Depth::GetLinear( i.vPositionSs.xy );
				float flPixelZ = Depth::Linearize( Depth::Normalize( i.vPositionSs.z ), i.vPositionSs.xy );
				flOpacity *= saturate( g_flSoftDepth * ( flSceneZ - flPixelZ ) * 0.0254 );
			}

			float flDistance = length( i.vPositionWithOffsetWs.xyz ) * 0.0254;
			if ( g_vFadeOut.y > g_vFadeOut.x )
				flOpacity *= 1.0 - saturate( ( flDistance - g_vFadeOut.x ) / ( g_vFadeOut.y - g_vFadeOut.x ) );
			if ( g_vFadeIn.y > g_vFadeIn.x )
				flOpacity *= saturate( ( flDistance - g_vFadeIn.x ) / ( g_vFadeIn.y - g_vFadeIn.x ) );

			if ( g_flFresnelPower > 0.0 )
				flOpacity *= pow( saturate( dot( normalize( -i.vPositionWithOffsetWs.xyz ), normalize( i.vNormalWs ) ) ), g_flFresnelPower );

			m.Opacity = saturate( flOpacity );
		#else
			m.Opacity = 1;
		#endif
		m.Emission = 0;
		m.Transmission = 0;

		return ShadingModelStandard::Shade( i, m );
	}
}
