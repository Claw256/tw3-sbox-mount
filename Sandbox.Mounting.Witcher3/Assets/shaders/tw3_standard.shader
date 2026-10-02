HEADER
{
	Description = "Witcher 3 static mesh material: diffuse, normal map, optional alpha test and two-sided rendering";
}

FEATURES
{
	#include "common/features.hlsl"

	Feature( F_ALPHA_TEST, 0..1, "Alpha test" );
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

	RenderState( CullMode, F_RENDER_BACKFACES ? NONE : DEFAULT );

	SamplerState g_sSampler0 < Filter( Anisotropic ); AddressU( WRAP ); AddressV( WRAP ); >;
	CreateInputTexture2D( Color, Srgb, 8, "None", "_color", ",0/,0/0", Default4( 1.00, 1.00, 1.00, 1.00 ) );
	CreateInputTexture2D( Normal, Linear, 8, "None", "_normal", ",0/,0/0", Default4( 0.50, 0.50, 1.00, 1.00 ) );
	Texture2D g_tColor < Channel( RGBA, Box( Color ), Srgb ); OutputFormat( DXT5 ); SrgbRead( true ); >;
	Texture2D g_tNormal < Channel( RGBA, Box( Normal ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;

	float g_flAlphaCutoff < Default( 0.5 ); Range( 0, 1 ); UiGroup( "Material" ); >;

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
		m.Opacity = 1;
		m.Emission = 0;
		m.Transmission = 0;

		return ShadingModelStandard::Shade( i, m );
	}
}
