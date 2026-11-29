using System.Diagnostics;
using System.Text.Json;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Non-blocking async shader prewarmer mounted at <c>mount://witcher3/data/prewarm/&lt;world&gt;.json</c>
/// and <c>mount://witcher3/data/prewarm/core.json</c>.
/// Indexes <c>shaderdx12_0.cache</c> off the main thread, prewarms core + previously cached world shaders
/// with per-item frame yields so loading screens stay responsive at 60 FPS, and publishes live progress to
/// the <c>witcher3_shader_progress</c> ConVar.
/// </summary>
static class ShaderPrewarmLoader
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3.shaders" );
	static readonly SemaphoreSlim PrewarmGate = new( 1, 1 );

	/// <summary>Maximum number of shaders prewarmed in one pass to keep startup fast and focused.</summary>
	const int MaxWorklistSize = 55;

	static readonly string[] KnownWorlds =
	[
		"core",
		"prolog_village",
		"novigrad",
		"skellige",
		"kaer_morhen",
		"wyzima_castle",
		"bob",
	];

	/// <summary>
	/// Core TW3 world shaders always prewarmed when present in <c>shaderdx12_0.cache</c>.
	/// </summary>
	static readonly (string GraphPath, uint Tag)[] CoreWorldShaders =
	[
		// Terrain (always included; CreateTerrainAsync uses prolog_village\terrain_material.w2mg)
		(@"levels\prolog_village\terrain_material.w2mg", 0x2105u),

		// Core PBR & character graphs
		(@"engine\materials\graphs\pbr_std.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_std_tint_mask_det.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_skin.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_hair.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_eye.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_vert_blend.w2mg", 0x25u),

		// Sky, clouds & water
		(@"environment\shaders\special\sky_layered.w2mg", 0x21u),
		(@"fx\environment\cloud\cloud_layer_thin.w2mg", 0x21u),
		(@"fx\environment\cloud\cloud_layer_storm.w2mg", 0x21u),
		(@"engine\materials\graphs\transparent_reflective.w2mg", 0x21u),
		(@"fx\environment\rivers\water_shader_flow.w2mg", 0x21u),

		// Common opaque/alpha-test world & prop PBR graphs
		(@"engine\materials\graphs\pbr_det.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_spec.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_spec_tint_mask_det.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_std_colorshift.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_std_tint_mask_2det.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_std_tint_mask_det_fresnel.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_hair_simple.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_hair_moving.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_skin_decal.w2mg", 0x25u),
		(@"engine\materials\graphs\pbr_simple_no_emmisive.w2mg", 0x25u),
		(@"engine\materials\graphs\transparent_lit.w2mg", 0x21u),
		(@"engine\materials\defaults\mesh.w2mg", 0x25u),
		(@"engine\materials\defaults\mergedmesh.w2mg", 0x25u),
	];

	public static void Register( MountContext context )
	{
		context.Add( ResourceType.Text, "data/prewarm", new PrewarmRootLoader() { Flags = ResourceFlags.DeveloperOnly } );

		foreach ( var world in KnownWorlds )
		{
			context.Add( ResourceType.Text, $"data/prewarm/{world}.json", new WorldPrewarmLoader( world ) { Flags = ResourceFlags.DeveloperOnly } );
		}

		Log.Info( $"Registered async shader prewarm loaders (mount://witcher3/data/prewarm/<world>.json + core.json)" );
	}

	public static void Shutdown()
	{
		// No persistent handles to release; progress is reset by Witcher3Mount.Shutdown().
	}

	internal static string NormalizeWorldKey( string raw )
	{
		var clean = raw.Trim().Replace( '\\', '/' ).Trim( '/' );
		if ( clean.EndsWith( ".json", StringComparison.OrdinalIgnoreCase ) )
			clean = clean[..^5];

		var slash = clean.LastIndexOf( '/' );
		if ( slash >= 0 )
			clean = clean[(slash + 1)..];

		return string.IsNullOrWhiteSpace( clean ) ? "core" : clean.ToLowerInvariant();
	}

	internal static async Task<string> PrewarmWorldAsync( Witcher3Mount host, string world )
	{
		await PrewarmGate.WaitAsync();
		Witcher3Mount.EnterPrewarm();
		var sw = Stopwatch.StartNew();

		try
		{
			Witcher3Mount.SetShaderProgress( "indexing", 0, 0, 0, 0, 0, "shaderdx12_0.cache" );
			await Task.Yield();
			await GameTask.Delay( 1 );

			var cacheReady = await host.ShaderBridge.EnsureCacheLoadedAsync();
			if ( !cacheReady )
			{
				sw.Stop();
				Witcher3Mount.SetShaderProgress( "done", 0, 0, 0, 0, 0, "ready" );
				Log.Warning( $"Shader prewarm ({world}) skipped: shaderdx12_0.cache could not be loaded." );
				return FormatSummaryJson( world, 0, 0, 0, 0, sw.ElapsedMilliseconds );
			}

			var worklist = BuildWorklist( host, world );
			var total = worklist.Count;
			var done = 0;
			var cached = 0;
			var compiled = 0;
			var failed = 0;

			Log.Info( $"Starting async shader prewarm for '{world}': {total} shaders" );

			foreach ( var (graphPath, tag) in worklist )
			{
				var shortName = ShortGraphName( graphPath );
				Witcher3Mount.SetShaderProgress( "compiling", done, total, cached, compiled, failed, shortName );

				var wasWarm = host.ShaderBridge.TryGetShaderCacheKey( graphPath, tag, out var shaderName, out var versionStamp )
					&& (host.Shaders.IsCachedInMemory( shaderName ) || host.Shaders.HasValidDiskCache( shaderName, versionStamp ));

				Shader? shader = null;
				try
				{
					shader = await host.ShaderBridge.GetGraphShaderAsync( graphPath, tag );
				}
				catch ( Exception ex )
				{
					Log.Warning( $"Prewarm failed for {graphPath} (0x{tag:X}): {ex.Message}" );
				}

				if ( shader is { IsValid: true } )
				{
					if ( wasWarm )
						cached++;
					else
						compiled++;
				}
				else
				{
					failed++;
				}

				done++;

				// Yield back to the engine frame loop so loading screens stay smooth even on warm disk-cache hits.
				await Task.Yield();
				await GameTask.Delay( 1 );
			}

			sw.Stop();
			Witcher3Mount.SetShaderProgress( "done", total, total, cached, compiled, failed, "ready" );
			Log.Info( $"Shader prewarm ({world}) complete in {sw.ElapsedMilliseconds} ms: total={total}, cached={cached}, compiled={compiled}, failed={failed}" );

			return FormatSummaryJson( world, total, cached, compiled, failed, sw.ElapsedMilliseconds );
		}
		finally
		{
			Witcher3Mount.ExitPrewarm();
			PrewarmGate.Release();
		}
	}

	static List<(string GraphPath, uint Tag)> BuildWorklist( Witcher3Mount host, string world )
	{
		var worklist = new List<(string GraphPath, uint Tag)>( MaxWorklistSize );
		var seen = new HashSet<(string NormGraph, uint Tag)>();
		var bridge = host.ShaderBridge;

		void TryAdd( string graphPath, uint tag )
		{
			if ( worklist.Count >= MaxWorklistSize )
				return;

			if ( !bridge.HasGraphTag( graphPath, tag ) )
				return;

			var norm = graphPath.Replace( '/', '\\' ).ToLowerInvariant();
			if ( seen.Add( (norm, tag) ) )
				worklist.Add( (graphPath, tag) );
		}

		// 1. Target world terrain shader first (if this world has its own terrain_material.w2mg in shaderdx12_0.cache)
		if ( !string.Equals( world, "core", StringComparison.OrdinalIgnoreCase ) )
		{
			TryAdd( $@"levels\{world}\terrain_material.w2mg", 0x2105u );
		}

		// 2. Core world shaders
		foreach ( var (graphPath, tag) in CoreWorldShaders )
		{
			TryAdd( graphPath, tag );
		}

		// 3. Previously compiled shaders from the local disk cache (warm hits that avoid mid-gameplay hitches)
		foreach ( var (graphPath, tag) in bridge.FindCachedGraphTags( host.Shaders.CacheDirectory ) )
		{
			TryAdd( graphPath, tag );
		}

		return worklist;
	}

	static string ShortGraphName( string graphPath )
	{
		var clean = graphPath.Replace( '\\', '/' );
		var slash = clean.LastIndexOf( '/' );
		var name = slash >= 0 ? clean[(slash + 1)..] : clean;
		if ( name.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) )
			name = name[..^5];
		return name;
	}

	static string FormatSummaryJson( string world, int total, int cached, int compiled, int failed, long elapsedMs )
	{
		return JsonSerializer.Serialize( new
		{
			world,
			total,
			cached,
			compiled,
			failed,
			elapsedMs,
		} );
	}
}

/// <summary>
/// Lazy parent loader at <c>mount://witcher3/data/prewarm</c> resolving any <c>&lt;world&gt;.json</c>
/// or <c>core.json</c> child dynamically via <see cref="ResourceLoader.ResolveChild"/>.
/// </summary>
sealed class PrewarmRootLoader : ResourceLoader<Witcher3Mount>
{
	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Text;
		if ( string.IsNullOrWhiteSpace( name ) )
			return null;

		var world = ShaderPrewarmLoader.NormalizeWorldKey( name );
		return new WorldPrewarmLoader( world );
	}

	protected override async Task<object> LoadAsync()
	{
		Witcher3Mount.Trace( "prewarm", Path );
		return await ShaderPrewarmLoader.PrewarmWorldAsync( Host, "core" );
	}
}

/// <summary>Async loader for one world prewarm target (e.g. <c>data/prewarm/prolog_village.json</c>).</summary>
sealed class WorldPrewarmLoader( string world ) : ResourceLoader<Witcher3Mount>
{
	protected override async Task<object> LoadAsync()
	{
		Witcher3Mount.Trace( "prewarm", Path );
		return await ShaderPrewarmLoader.PrewarmWorldAsync( Host, world );
	}
}
