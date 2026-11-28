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
	// S_ALPHA_TEST maps F_ALPHA_TEST into the PS preprocessor and switches on alphatest + AlphaToCoverageEnable in sbox_pixel.fxc.
	// S_TRANSLUCENT switches on SRC_ALPHA blending and turns depth writes off (sbox_pixel.fxc); S_ADDITIVE_BLEND makes the destination factor ONE.
	StaticCombo( S_ALPHA_TEST, F_ALPHA_TEST, Sys( ALL ) );
	StaticCombo( S_TRANSLUCENT, F_TRANSLUCENT, Sys( ALL ) );
	StaticCombo( S_ADDITIVE_BLEND, F_ADDITIVE_BLEND, Sys( ALL ) );

	#include "common/pixel.hlsl"

	RenderState( CullMode, F_RENDER_BACKFACES ? NONE : DEFAULT );

	SamplerState g_sSampler0 < Filter( Anisotropic ); AddressU( WRAP ); AddressV( WRAP ); >;
	// Diffuse is sampled RAW (gamma bytes, no sRGB decode): the game does all its colour maths on the gamma value and converts once at the end (docs/SHADER_FORMULAS.md section 1.4).
	CreateInputTexture2D( Color, Linear, 8, "None", "_color", ",0/,0/0", Default4( 1.00, 1.00, 1.00, 1.00 ) );
	CreateInputTexture2D( Normal, Linear, 8, "None", "_normal", ",0/,0/0", Default4( 0.50, 0.50, 1.00, 1.00 ) );
	Texture2D g_tColor < Channel( RGBA, Box( Color ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;
	Texture2D g_tNormal < Channel( RGBA, Box( Normal ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;

	// Detail layer (the game's pbr_std_tint_mask_det family, docs/SHADER_FORMULAS.md section 3.2): a tiled second normal map blended over the base one; its alpha darkens/brightens the albedo
	// (step 3) and shifts the gloss (step 5); all of it fades out with distance (rangeFade). Off when DetailPower is 0. It hides the magnified base texture on faces whose UVs cover only a
	// small patch (the fountain's plaster spikes). The TintMask.b detail mask is taken as 1 (no TintMask is bound yet).
	CreateInputTexture2D( DetailNormal, Linear, 8, "None", "_normal", ",0/,0/0", Default4( 0.50, 0.50, 1.00, 0.50 ) );
	Texture2D g_tDetailNormal < Channel( RGBA, Box( DetailNormal ), Linear ); OutputFormat( DXT5 ); SrgbRead( false ); >;
	float g_flDetailPower < Default( 0 ); Range( 0, 4 ); UiGroup( "Detail" ); >;
	float2 g_vDetailTile < Default2( 5, 5 ); Range2( 0, 0, 100, 100 ); UiGroup( "Detail" ); >;
	float g_flDetailRotation < Default( 0 ); Range( -1, 1 ); UiGroup( "Detail" ); >;
	float g_flDetailRange < Default( 5 ); Range( 0, 100 ); UiGroup( "Detail" ); >;
	float g_flDetailAlbedoPower < Default( 2 ); Range( 0, 10 ); UiGroup( "Detail" ); >;                  // graph default 2

	// Colour variance (the game's pbr_std and pbr_det graphs, read from their pixel shaders): the diffuse colour is mixed toward 1.5 * colour * VarianceColor by an amount that depends on
	// VarianceOffset and the colour's brightness. VarianceOffset 1 leaves the colour alone; the mount sets these only for those two graphs.
	float g_flVarianceOffset < Default( 1 ); Range( -4, 4 ); UiGroup( "Variance" ); >;
	float3 g_vVarianceColor < Default3( 0.5, 0.5, 0.5 ); Range3( 0, 0, 0, 1, 1, 1 ); UiGroup( "Variance" ); >;

	// Alpha test: discard when Diffuse.a < cutoff (section 1.3). 0.33 for pbr_std and most graphs, 0.7 for the tint_mask / colorshift graphs; the mount sets it per graph.
	float g_flAlphaCutoff < Default( 0.33 ); Range( 0, 1 ); UiGroup( "Material" ); >;

	// Blended materials only (S_TRANSLUCENT); all off by default.
	float g_flDiffuseAlphaMix < Default( 0 ); Range( 0, 1 ); UiGroup( "Translucent" ); >;
	float g_flSoftDepth < Default( 0 ); Range( 0, 1000 ); UiGroup( "Translucent" ); >;
	float2 g_vFadeOut < Default2( 0, 0 ); Range2( 0, 0, 10000, 10000 ); UiGroup( "Translucent" ); >;
	float2 g_vFadeIn < Default2( 0, 0 ); Range2( 0, 0, 10000, 10000 ); UiGroup( "Translucent" ); >;
	float g_flFresnelPower < Default( 0 ); Range( 0, 10 ); UiGroup( "Translucent" ); >;

	// >= 0: explicit roughness (water, materials without a normal map). < 0: computed from the normal map's alpha (gloss) and the detail alpha, roughness = normal alpha + detail offset (generator-verified finding: the game's roughness is the normal-map alpha, not 1 - gloss; see docs/SHADERGEN.md).
	float g_flRoughness < Default( -1 ); Range( -1, 1 ); UiGroup( "Material" ); >;
	// Water (the game's transparent_reflective graph, read from its pixel shader): the surface normal is two layers of one wave normal map sampled at
	// tile * world position (metres) * 0.1 + 0.2 * time * velocity, blended and mixed into the flat normal by NormalIntensity. 0 = off (ordinary normal map).
	float g_flWaterNormalIntensity < Default( 0 ); Range( 0, 1 ); UiGroup( "Water" ); >;
	float2 g_vWaterTiles < Default2( 12, 18 ); Range2( -64, -64, 64, 64 ); UiGroup( "Water" ); >;       // big, small
	float4 g_vWaterVelocity < Default4( -0.1, -0.1, 0.1, 0.1 ); UiGroup( "Water" ); >;                    // big xy, small xy
	float g_flWaterOverride < Default( 0 ); Range( 0, 1 ); UiGroup( "Water" ); >;                         // OverrideFactor: 0 = both layers scroll at 1, 1 = at their velocities
	float g_flWaterSpeed < Default( 1 ); Range( 0, 100 ); UiGroup( "Water" ); >;                           // scroll speed multiplier (debug)

	// Debug: > 0 draws the sun's shadow visibility (white = lit, black = shadowed) instead of the material.
	float g_flShadowDebug < Default( 0 ); Range( 0, 1 ); UiGroup( "Debug" ); >;

	// One layer of the wave normal map as a unit normal (X and Y in the first two channels, Z rebuilt).
	float3 WaterWave( float2 vUv )
	{
		float2 vXY = Tex2DS( g_tNormal, g_sSampler0, vUv ).rg * 2.0 - 1.0;
		return float3( vXY, sqrt( saturate( 1.0 - dot( vXY, vXY ) ) ) );
	}

	float4 MainPs( PixelInput i ) : SV_Target0
	{
		Material m = Material::Init( i );

		float4 vColor = Tex2DS( g_tColor, g_sSampler0, i.vTextureCoords.xy );
		float4 vNormal = Tex2DS( g_tNormal, g_sSampler0, i.vTextureCoords.xy );

		#if ( S_ALPHA_TEST )
			clip( vColor.a - g_flAlphaCutoff );
		#endif

		// Section 2 step 5: all three channels are used, n_ts = ( N.rgb - 0.5 ) * 2; no z rebuild, no renormalisation before the frame transform (TransformNormal normalises its result).
		float3 vNormalTs = vNormal.rgb * 2.0 - 1.0;

		if ( g_flWaterNormalIntensity > 0.0 )
		{
			float flTime = g_flTime * 0.2 * g_flWaterSpeed;
			float2 vPos = m.WorldPosition.xy * 0.0254 * 0.1;
			float flOverride = saturate( g_flWaterOverride );
			float3 vA = WaterWave( g_vWaterTiles.x * vPos + flTime * lerp( float2( 1, 1 ), g_vWaterVelocity.xy, flOverride ) );
			float3 vB = WaterWave( g_vWaterTiles.y * vPos + flTime * lerp( float2( 1, 1 ), g_vWaterVelocity.zw, flOverride ) );
			float3 vW = float3( vA.xy * vB.z + vB.xy * vA.z, vA.z * vB.z );
			vNormalTs = normalize( lerp( float3( 0, 0, 1 ), vW, g_flWaterNormalIntensity ) );
		}

		// Colour chain in the game's gamma domain: raw Diffuse -> variance (section 2 steps 1-2) -> detail albedo (section 3.2 step 3) -> pow( sat( . ), 2.2 ) once (section 1.4).
		float3 vGamma = vColor.rgb;

		// Variance tint (section 2 steps 1-2). x = ( offset - 1 ) / 2; amount = saturate( ( ( 1 - 2/3 * sum ) * saturate( x ) + sum / 3 ) * abs( x ) ) with sum = r + g + b;
		// the tinted colour is saturate( 1.5 * colour * VarianceColor ). VarianceColor is a gamma-space colour and is used as authored.
		{
			float3 vBase = vGamma;
			float flSum = vBase.r + vBase.g + vBase.b;
			float flX = ( g_flVarianceOffset - 1.0 ) * 0.5;
			float flAmount = saturate( ( ( 1.0 - flSum * 0.666667 ) * saturate( flX ) + flSum * 0.333333 ) * abs( flX ) );
			vGamma = lerp( vBase, saturate( vBase * 1.5 * g_vVarianceColor ), flAmount );
		}

		// Detail gloss offset d (section 3.2 step 5, mask = 1); stays 0 without a detail layer.
		float flGlossDetail = 0.0;

		if ( g_flDetailPower > 0.0 )
		{
			// rangeFade = saturate( DetailRange - distance in metres ). UV: the tiled base UV sheared by DetailRotation (the game's cheap rotation) (section 3.2 steps 1-2).
			float flFade = saturate( g_flDetailRange - length( i.vPositionWithOffsetWs.xyz ) * 0.0254 );
			float2 vTile = g_vDetailTile * i.vTextureCoords.xy;
			float flRotation = g_flDetailRotation;
			float2 vDetailUv = float2( ( 1.0 - abs( flRotation ) ) * vTile.x + flRotation * vTile.y, -flRotation * vTile.x + ( 1.0 - abs( flRotation ) ) * vTile.y );
			float4 vDetail = Tex2DS( g_tDetailNormal, g_sSampler0, vDetailUv );

			// Step 4 (mask = 1): baseZ = 2 * ( N.b - 0.5 ) = vNormalTs.z, dnz = 2 * ( dn.b - 0.5 ); w = rangeFade * baseZ * P;
			// x,y = w * detail.xy + dnz * base.xy; z = dnz * baseZ; normalised.
			float3 vDetailTs = vDetail.rgb * 2.0 - 1.0;
			float flWeight = flFade * vNormalTs.z * g_flDetailPower;
			vNormalTs = normalize( float3( flWeight * vDetailTs.xy + vDetailTs.z * vNormalTs.xy, vDetailTs.z * vNormalTs.z ) );

			// Step 3 (mask = 1): f = max( 0, 1 - ( dn.a - 0.5 ) * 0.5 * rangeFade * DetailAlbedoPower * P ); the game's pow( pow( D, 2.2 ) * f, 1 / 2.2 ) is D * f^( 1 / 2.2 ) on the gamma colour.
			float flDetailA = ( vDetail.a - 0.5 ) * 0.5 * flFade * g_flDetailPower;
			float flAlbedoFactor = max( 0.0, 1.0 - flDetailA * g_flDetailAlbedoPower );
			vGamma *= pow( flAlbedoFactor, 1.0 / 2.2 );

			// Step 5 (mask = 1, Roughness_min 0 / max 1): d = ( dn.a - 0.5 ) * 0.5 * rangeFade * P.
			flGlossDetail = flDetailA;
		}

		// Section 1.4: the single gamma -> linear conversion.
		m.Albedo = pow( saturate( vGamma ), 2.2 );
		m.Normal = TransformNormal( vNormalTs, i.vNormalWs, i.vTangentUWs, i.vTangentVWs );
		m.TextureCoords = i.vTextureCoords.xy;
		// Section 2 step 7 / 3.2 step 5: gloss = sat( d + N.a ). roughness = sat( d + N.a ) is the generator-verified mapping (the game's roughness equals the normal-map alpha, not 1 - gloss; see docs/SHADERGEN.md).
		m.Roughness = g_flRoughness >= 0.0 ? g_flRoughness : saturate( vNormal.a + flGlossDetail );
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

		if ( g_flShadowDebug > 0.0 )
		{
			m.Albedo = 0;
			m.Emission = DirectionalLightShadow::GetVisibility( m.WorldPosition, m.ScreenPosition );
			m.Opacity = 1;
		}

		return ShadingModelStandard::Shade( i, m );
	}
}
