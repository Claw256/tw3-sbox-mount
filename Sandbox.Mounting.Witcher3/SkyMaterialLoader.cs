using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Registers runtime-compiled <see cref="ResourceType.Material"/> loaders for Witcher 3 water, sky, and cloud graphs:
/// <list type="bullet">
///   <item><c>mount://witcher3/materials/water/transparent_reflective.vmat</c> (<c>engine\materials\graphs\transparent_reflective.w2mg</c>, <c>0x21</c>)</item>
///   <item><c>mount://witcher3/materials/water/water_flow.vmat</c> (<c>fx\environment\rivers\water_shader_flow.w2mg</c>, <c>0x21</c>)</item>
///   <item><c>mount://witcher3/materials/sky/sky_layered.vmat</c> (<c>environment\shaders\special\sky_layered.w2mg</c>, <c>0x21</c>)</item>
///   <item><c>mount://witcher3/materials/sky/cloud_layer_thin.vmat</c> (<c>fx\environment\cloud\cloud_layer_thin.w2mg</c>, <c>0x21</c>)</item>
///   <item><c>mount://witcher3/materials/sky/cloud_layer_storm.vmat</c> (<c>fx\environment\cloud\cloud_layer_storm.w2mg</c>, <c>0x21</c>)</item>
/// </list>
/// Every shader is compiled at runtime from The Witcher 3's DXIL cache via <see cref="RuntimeShaderBridge"/>.
/// </summary>
static class SkyMaterialData
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	public static void Register( MountContext context )
	{
		// Water materials
		Add( context, "materials/water/transparent_reflective", @"engine\materials\graphs\transparent_reflective.w2mg", 0x21u, translucent: true, twoSided: false,
			defaultTextures: new Dictionary<string, string>
			{
				["g_t_Normal"] = WaterExport.WaveSmallNormalPath,
			} );

		Add( context, "materials/water/water_flow", @"fx\environment\rivers\water_shader_flow.w2mg", 0x21u, translucent: true, twoSided: false );

		// Sky & cloud materials
		Add( context, "materials/sky/sky_layered", @"environment\shaders\special\sky_layered.w2mg", 0x21u, translucent: false, twoSided: true,
			defaultTextures: new Dictionary<string, string>
			{
				["g_t_stars_cube"] = "fx/textures/cloud/stars_cubemap/stars2.w2cube",
			} );

		Add( context, "materials/sky/cloud_layer_thin", @"fx\environment\cloud\cloud_layer_thin.w2mg", 0x21u, translucent: true, twoSided: true );
		Add( context, "materials/sky/cloud_layer_storm", @"fx\environment\cloud\cloud_layer_storm.w2mg", 0x21u, translucent: true, twoSided: true );

		Log.Info( "Registered 5 runtime-compiled water/sky/cloud materials (materials/water/*, materials/sky/*)" );
	}

	static void Add( MountContext context, string path, string graphPath, uint tag, bool translucent, bool twoSided, Dictionary<string, string>? defaultTextures = null )
	{
		context.Add( ResourceType.Material, path, new RuntimeGraphMaterialLoader( graphPath, tag, translucent, twoSided, defaultTextures ) { Flags = ResourceFlags.DeveloperOnly } );
	}
}

/// <summary>
/// <c>LoadAsync()</c> material loader that compiles a Witcher 3 DXIL graph shader via <see cref="RuntimeShaderBridge"/>
/// and wraps it in a <see cref="Material"/> with sensible default texture bindings.
/// </summary>
sealed class RuntimeGraphMaterialLoader(
	string graphPath,
	uint tag,
	bool translucent,
	bool twoSided,
	Dictionary<string, string>? defaultTextures ) : ResourceLoader<Witcher3Mount>
{
	protected override async Task<object> LoadAsync()
	{
		Witcher3Mount.Trace( "mat", Path );
		var shader = await Host.ShaderBridge.GetGraphShaderAsync( graphPath, tag );
		if ( !ThreadSafe.IsMainThread )
			await GameTask.MainThread();

		Material material;
		if ( shader is { IsValid: true } )
		{
			material = Material.Create( Path, shader );
			if ( translucent )
				material.SetFeature( "F_TRANSLUCENT", 1 );
			if ( twoSided )
				material.SetFeature( "F_RENDER_BACKFACES", 1 );

			if ( defaultTextures is not null )
			{
				foreach ( var (uniform, depotPath) in defaultTextures )
				{
					if ( MeshMaterials.LoadTexture( depotPath ) is { } tex )
						material.Set( uniform, tex );
				}
			}
		}
		else
		{
			Log.Warning( $"witcher3: runtime shader compile failed for {graphPath} (0x{tag:X}), falling back to complex.shader" );
			material = Material.Create( Path, "shaders/complex.shader" );
			material.Set( "g_tColor", Texture.White );
			material.Set( "g_tAmbientOcclusion", Texture.White );
			if ( twoSided )
				material.SetFeature( "F_RENDER_BACKFACES", 1 );
		}

		return material;
	}
}
