using System.Text.Json;
using System.Text.RegularExpressions;
using Sandbox.Navigation;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Per-world terrain navigation tiles (<c>.navtile</c>) mounted lazily via <see cref="ResourceLoader.ResolveChild"/>:
/// <list type="bullet">
/// <item><description><c>mount://witcher3/data/nav/index.json</c>: world directory (10 worlds, 5,705 tiles).</description></item>
/// <item><description><c>mount://witcher3/data/nav/&lt;world&gt;</c>: JSON index of all <c>.navtile</c> coordinates in that world.</description></item>
/// <item><description><c>mount://witcher3/data/nav/&lt;world&gt;/&lt;tileName&gt;.json</c>: lazily decoded walkable navmesh geometry (<see cref="NavTileDoc"/>) in both RED metres and s&amp;box engine inches.</description></item>
/// </list>
/// Also provides <see cref="Sandbox.Navigation.NavMesh"/> integration helpers (<see cref="ConfigureNavMeshForWorld"/>, <see cref="GetTileEngineBounds"/>, <see cref="GenerateNavMeshForTileAsync"/>).
/// </summary>
public static partial class NavData
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object RegistryLock = new();
	static readonly Dictionary<string, NavWorldLoader> LoadersByWorld = new( StringComparer.OrdinalIgnoreCase );

	[GeneratedRegex( @"^(?<dir>.*/)(?:navi_cooked|navi)/terrain_(?<x>\d+)x(?<y>\d+)\.navtile$", RegexOptions.IgnoreCase )]
	private static partial Regex NavTilePathRegex();

	[GeneratedRegex( @"^(?:terrain_)?(?<x>\d+)x(?<y>\d+)$", RegexOptions.IgnoreCase )]
	private static partial Regex TileCoordRegex();

	/// <summary>Scans <paramref name="index"/> for <c>.navtile</c> files and registers one lazy <see cref="NavWorldLoader"/> per world at <c>data/nav/&lt;world&gt;</c>.</summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		var byWorld = new Dictionary<string, (string Dir, Dictionary<string, NavTileRecord> Tiles)>( StringComparer.OrdinalIgnoreCase );

		foreach ( var (path, entry) in index.Files )
		{
			if ( !path.EndsWith( ".navtile", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var m = NavTilePathRegex().Match( path );
			if ( !m.Success )
				continue;

			var dir = m.Groups["dir"].Value;
			var world = WorldKey( dir );
			var x = int.Parse( m.Groups["x"].Value );
			var y = int.Parse( m.Groups["y"].Value );
			var tileName = $"terrain_{x}x{y}";

			if ( !byWorld.TryGetValue( world, out var bucket ) )
			{
				bucket = (dir, new Dictionary<string, NavTileRecord>( StringComparer.OrdinalIgnoreCase ));
				byWorld[world] = bucket;
			}

			// Prefer navi_cooked over uncooked navi if both exist for the same tile.
			var isCooked = path.Contains( "/navi_cooked/", StringComparison.OrdinalIgnoreCase );
			if ( !bucket.Tiles.TryGetValue( tileName, out var existing ) || (isCooked && !existing.IsCooked) )
				bucket.Tiles[tileName] = new NavTileRecord( tileName, x, y, path, entry, isCooked );
		}

		var worldSummaries = new List<object>( byWorld.Count );
		var totalTiles = 0;

		lock ( RegistryLock )
		{
			LoadersByWorld.Clear();

			foreach ( var (world, (dir, tiles)) in byWorld.OrderBy( kv => kv.Key, StringComparer.OrdinalIgnoreCase ) )
			{
				var ordered = tiles.Values.OrderBy( t => t.TileY ).ThenBy( t => t.TileX ).ToArray();
				var loader = new NavWorldLoader( world, dir, tiles, ordered ) { Flags = ResourceFlags.DeveloperOnly };
				context.Add( ResourceType.Text, $"data/nav/{world}", loader );
				LoadersByWorld[world] = loader;
				totalTiles += ordered.Length;

				var minX = ordered.Min( t => t.TileX );
				var maxX = ordered.Max( t => t.TileX );
				var minY = ordered.Min( t => t.TileY );
				var maxY = ordered.Max( t => t.TileY );
				worldSummaries.Add( new
				{
					name = world,
					path = $"data/nav/{world}",
					tileCount = ordered.Length,
					gridMinX = minX,
					gridMaxX = maxX,
					gridMinY = minY,
					gridMaxY = maxY,
				} );
			}
		}

		context.Add(
			ResourceType.Text,
			"data/nav/index.json",
			new DataJsonLoader( () => DataSerializers.Json( new { version = W2NavTile.DocSchemaVersion, worldCount = worldSummaries.Count, totalTiles, worlds = worldSummaries } ) )
			{
				Flags = ResourceFlags.DeveloperOnly
			} );

		Log.Info( $"Registered nav data: {worldSummaries.Count} worlds, {totalTiles} .navtile files (lazy ResolveChild at mount://witcher3/data/nav/<world>/<tile>.json)" );
	}

	/// <summary>Clears the registered world loaders on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			LoadersByWorld.Clear();
		}
	}

	/// <summary>Returns the s&amp;box engine-space <see cref="BBox"/> (in inches) for one navigation tile, or null if the world/tile is unknown.</summary>
	public static BBox? GetTileEngineBounds( string world, int tileX, int tileY )
	{
		NavWorldLoader? loader;
		lock ( RegistryLock )
			LoadersByWorld.TryGetValue( world, out loader );

		return loader?.GetTileEngineBounds( tileX, tileY );
	}

	/// <summary>Returns the s&amp;box engine-space <see cref="BBox"/> (in inches) covering the full terrain of <paramref name="world"/>, or null if unavailable.</summary>
	public static BBox? GetWorldEngineBounds( string world )
	{
		NavWorldLoader? loader;
		lock ( RegistryLock )
			LoadersByWorld.TryGetValue( world, out loader );

		return loader?.GetWorldEngineBounds();
	}

	/// <summary>
	/// Configures a s&amp;box <see cref="NavMesh"/> for open-world tile-streamed Witcher 3 navigation:
	/// enables <see cref="NavMesh.DeferGeneration"/>, sets <see cref="NavMesh.CustomBounds"/> to the world's engine-space bounds,
	/// and applies Witcher-scale agent dimensions (72" height, 16" radius, 18" step, 45° max slope).
	/// </summary>
	public static bool ConfigureNavMeshForWorld( NavMesh navMesh, string world )
	{
		var bounds = GetWorldEngineBounds( world );
		if ( bounds is not { } b )
			return false;

		navMesh.DeferGeneration = true;
		navMesh.CustomBounds = true;
		navMesh.Bounds = b;
		navMesh.AgentHeight = 72f;
		navMesh.AgentRadius = 16f;
		navMesh.AgentStepSize = 18f;
		navMesh.AgentMaxSlope = 45f;
		return true;
	}

	/// <summary>
	/// Decodes the <c>.navtile</c> at <c>(tileX, tileY)</c>, skips 100%-blocked tiles (e.g. deep ocean), and generates
	/// s&amp;box <see cref="NavMesh"/> tiles over its engine-space <see cref="BBox"/> via <see cref="NavMesh.GenerateTiles"/>.
	/// Must be called on the main thread while <see cref="NavMesh.IsEnabled"/> is true.
	/// </summary>
	public static async Task<bool> GenerateNavMeshForTileAsync( Scene scene, string world, int tileX, int tileY )
	{
		NavWorldLoader? loader;
		lock ( RegistryLock )
			LoadersByWorld.TryGetValue( world, out loader );

		if ( loader is null )
			return false;

		var doc = loader.DecodeTile( $"terrain_{tileX}x{tileY}" );
		if ( doc is null || doc.WalkableCells + doc.MaskedCells == 0 )
			return false;

		var bounds = ToBBox( doc.EngineMin, doc.EngineMax );
		if ( !scene.NavMesh.IsEnabled )
			return false;

		await scene.NavMesh.GenerateTiles( scene.PhysicsWorld, bounds );
		return true;
	}

	/// <summary>Console command that tests the <c>prolog_village</c> nav index, decodes a village <c>.navtile</c> via <see cref="ResourceLoader.ResolveChild"/>, and checks <see cref="Scene.NavMesh"/> compatibility.</summary>
	[ConCmd( "witcher3_nav_test", Help = "Test prolog_village nav index + ResolveChild .navtile decode + Scene.NavMesh check. Usage: witcher3_nav_test [world] [tileName]" )]
	public static async Task NavTestCommand( string? worldArg = null, string? tileArg = null )
	{
		var world = string.IsNullOrWhiteSpace( worldArg ) ? "prolog_village" : worldArg.Trim();
		var tileName = string.IsNullOrWhiteSpace( tileArg ) ? "terrain_7x7.json" : tileArg.Trim();
		if ( !tileName.EndsWith( ".json", StringComparison.OrdinalIgnoreCase ) )
			tileName += ".json";

		NavWorldLoader? loader;
		lock ( RegistryLock )
			LoadersByWorld.TryGetValue( world, out loader );

		if ( loader is null )
		{
			Log.Warning( $"[witcher3_nav_test] No nav world registered for '{world}'." );
			return;
		}

		// 1. Load world index JSON via mount.GetByPath (exercises the registered NavWorldLoader).
		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );
		var indexPath = $"data/nav/{world}";
		var indexRes = mount?.GetByPath( indexPath );
		var indexJson = (indexRes is not null ? await indexRes.GetOrCreate() : null) as string ?? loader.BuildIndexJson();
		using ( var idxDoc = JsonDocument.Parse( indexJson ) )
		{
			var count = idxDoc.RootElement.TryGetProperty( "count", out var c ) ? c.GetInt32() : 0;
			Log.Info( $"[witcher3_nav_test] Index mount://witcher3/{indexPath}: count={count} tiles ({indexJson.Length / 1024} KB)" );
		}

		// 2. Lazily resolve and decode tile via BaseGameMount.GetByPath -> ResolveChild.
		var tilePath = $"data/nav/{world}/{tileName}";
		var tileRes = mount?.GetByPath( tilePath );
		var tileJson = (tileRes is not null ? await tileRes.GetOrCreate() : null) as string;
		if ( tileJson is null )
		{
			var child = loader.ResolveChildForTest( tileName );
			tileJson = child?.LoadJson();
		}

		if ( string.IsNullOrEmpty( tileJson ) )
		{
			Log.Warning( $"[witcher3_nav_test] FAILED to resolve {tilePath}" );
			return;
		}

		var doc = JsonSerializer.Deserialize<NavTileDoc>( tileJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true } );
		if ( doc is null )
		{
			Log.Warning( $"[witcher3_nav_test] FAILED to deserialize {tilePath}" );
			return;
		}

		var vertCount = doc.Verts.Length / 3;
		var triCount = doc.Tris.Length / 3;
		var walkableTris = doc.AreaFlags.Count( f => f == W2NavTile.AreaWalkable );
		var maskedTris = doc.AreaFlags.Count( f => f == W2NavTile.AreaMasked );
		var tileBox = ToBBox( doc.EngineMin, doc.EngineMax );

		Log.Info(
			$"[witcher3_nav_test] OK: mount://witcher3/{tilePath} | res={doc.Resolution}, verts={vertCount}, tris={triCount} " +
			$"(walkable={walkableTris}, masked={maskedTris}), walkableCells={doc.WalkableFraction * 100f:F1}%, json={tileJson.Length / 1024} KB" );
		Log.Info(
			$"[witcher3_nav_test] Bounds: RED=[{doc.Min[0]:F1}, {doc.Min[1]:F1}, {doc.Min[2]:F1}]..[{doc.Max[0]:F1}, {doc.Max[1]:F1}, {doc.Max[2]:F1}] m | " +
			$"Engine BBox={tileBox.Mins}..{tileBox.Maxs} in (size={tileBox.Size})" );

		// 3. Live check against s&box native Scene.NavMesh API.
		var scene = Game.ActiveScene;
		if ( scene is null )
		{
			Log.Info( "[witcher3_nav_test] Scene.NavMesh: no active scene (offline/menu). Engine BBox is ready for Scene.NavMesh.GenerateTiles( PhysicsWorld, bounds )." );
			return;
		}

		var nav = scene.NavMesh;
		var worldBox = loader.GetWorldEngineBounds();
		var fitsBounds = !nav.CustomBounds || nav.Bounds.Overlaps( tileBox );
		Log.Info(
			$"[witcher3_nav_test] Scene.NavMesh: IsEnabled={nav.IsEnabled}, IsGenerating={nav.IsGenerating}, IsDirty={nav.IsDirty}, " +
			$"DeferGeneration={nav.DeferGeneration}, CustomBounds={nav.CustomBounds}, Agent=({nav.AgentHeight:F0}h/{nav.AgentRadius:F0}r/{nav.AgentMaxSlope:F0}deg), " +
			$"tileOverlapsNavBounds={fitsBounds}, worldEngineBounds={(worldBox is { } wb ? $"{wb.Mins}..{wb.Maxs}" : "n/a")}" );

		if ( nav.IsEnabled )
		{
			var probe = tileBox.Center;
			var closest = nav.GetClosestPoint( probe );
			Log.Info( $"[witcher3_nav_test] Scene.NavMesh.GetClosestPoint({probe}) = {(closest is { } pt ? pt.ToString() : "null (tile not generated in NavMesh yet)")}" );
		}
	}

	internal static bool TryParseTileCoords( string name, out int x, out int y )
	{
		var stem = name;
		if ( stem.EndsWith( ".json", StringComparison.OrdinalIgnoreCase ) )
			stem = stem[..^5];
		else if ( stem.EndsWith( ".navtile", StringComparison.OrdinalIgnoreCase ) )
			stem = stem[..^8];

		var m = TileCoordRegex().Match( stem );
		if ( m.Success )
		{
			x = int.Parse( m.Groups["x"].Value );
			y = int.Parse( m.Groups["y"].Value );
			return true;
		}

		x = y = 0;
		return false;
	}

	internal static BBox ToBBox( float[] min, float[] max )
		=> new( new Vector3( min[0], min[1], min[2] ), new Vector3( max[0], max[1], max[2] ) );

	static string WorldKey( string dir )
	{
		var parts = dir.Replace( '\\', '/' ).Split( '/', StringSplitOptions.RemoveEmptyEntries );
		return parts.Length >= 1 ? parts[^1] : dir;
	}
}

sealed record NavTileRecord( string TileName, int TileX, int TileY, string DepotPath, BundleEntry Entry, bool IsCooked );

/// <summary>
/// Parent loader for one world's <c>.navtile</c> grid registered at <c>mount://witcher3/data/nav/&lt;world&gt;</c>.
/// Loading the parent returns the JSON coordinate index; <see cref="ResolveChild"/> lazily decodes any
/// <c>&lt;tileName&gt;.json</c> child (e.g. <c>terrain_7x7.json</c>) into a <see cref="NavTileDoc"/> JSON string.
/// </summary>
sealed class NavWorldLoader(
	string world,
	string worldDir,
	Dictionary<string, NavTileRecord> tilesByName,
	NavTileRecord[] orderedTiles ) : ResourceLoader<Witcher3Mount>
{
	W2WorldTerrain? TryGetTerrain()
	{
		try
		{
			return Host?.TerrainFor( worldDir + "terrain_tiles/" );
		}
		catch
		{
			return null;
		}
	}

	internal BBox? GetWorldEngineBounds()
	{
		var t = TryGetTerrain();
		if ( t is null || t.NumTilesPerEdge == 0 )
			return null;

		var extent = t.NumTilesPerEdge * t.TileSize;
		var (min, max) = W2NavTile.RedBoundsToEngine( t.CornerX, t.CornerY, t.LowestElevation, t.CornerX + extent, t.CornerY + extent, t.HighestElevation );
		return NavData.ToBBox( min, max );
	}

	internal BBox? GetTileEngineBounds( int tileX, int tileY )
	{
		if ( !tilesByName.TryGetValue( $"terrain_{tileX}x{tileY}", out var rec ) )
			return null;

		var t = TryGetTerrain();
		var originX = t is not null ? t.CornerX + tileX * t.TileSize : 0f;
		var originY = t is not null ? t.CornerY + tileY * t.TileSize : 0f;
		var tileSize = t is not null ? t.TileSize : 1f;
		var tile = W2NavTile.Parse( rec.Entry.Bundle.Read( rec.Entry ) );
		var (min, max) = W2NavTile.RedBoundsToEngine( originX, originY, tile.MinHeight, originX + tileSize, originY + tileSize, tile.MaxHeight );
		return NavData.ToBBox( min, max );
	}

	internal NavTileDoc? DecodeTile( string tileName )
	{
		if ( !tilesByName.TryGetValue( tileName, out var rec ) )
			return null;

		var t = TryGetTerrain();
		var originX = t is not null ? t.CornerX + rec.TileX * t.TileSize : 0f;
		var originY = t is not null ? t.CornerY + rec.TileY * t.TileSize : 0f;
		var tileSize = t is not null ? t.TileSize : 1f;
		var nav = W2NavTile.Parse( rec.Entry.Bundle.Read( rec.Entry ) );
		return nav.BuildDoc( world, rec.TileX, rec.TileY, originX, originY, tileSize );
	}

	internal string BuildIndexJson()
	{
		var t = TryGetTerrain();
		object? terrainInfo = null;
		if ( t is not null && t.NumTilesPerEdge > 0 )
		{
			var extent = t.NumTilesPerEdge * t.TileSize;
			var (eMin, eMax) = W2NavTile.RedBoundsToEngine( t.CornerX, t.CornerY, t.LowestElevation, t.CornerX + extent, t.CornerY + extent, t.HighestElevation );
			terrainInfo = new
			{
				cornerX = t.CornerX,
				cornerY = t.CornerY,
				tileSize = t.TileSize,
				tilesPerEdge = t.NumTilesPerEdge,
				lowestElevation = t.LowestElevation,
				highestElevation = t.HighestElevation,
				engineMin = eMin,
				engineMax = eMax,
			};
		}

		var tiles = orderedTiles.Select( r => new
		{
			name = r.TileName,
			tileX = r.TileX,
			tileY = r.TileY,
			path = $"data/nav/{world}/{r.TileName}.json",
		} ).ToArray();

		return DataSerializers.Json( new
		{
			version = W2NavTile.DocSchemaVersion,
			world,
			count = tiles.Length,
			terrain = terrainInfo,
			tiles,
		} );
	}

	internal NavTileChildLoader? ResolveChildForTest( string name )
		=> ResolveChild( name, out _ ) as NavTileChildLoader;

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Text;
		if ( string.IsNullOrEmpty( name ) || name.Contains( '/' ) )
			return null;

		if ( !NavData.TryParseTileCoords( name, out var x, out var y ) )
			return null;

		if ( !tilesByName.TryGetValue( $"terrain_{x}x{y}", out var rec ) )
			return null;

		return new NavTileChildLoader( this, rec );
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "nav_index", Path );
		return BuildIndexJson();
	}
}

/// <summary>Lazy child loader for one <c>.navtile</c> JSON document resolved via <see cref="NavWorldLoader.ResolveChild"/>.</summary>
sealed class NavTileChildLoader( NavWorldLoader parent, NavTileRecord record ) : ResourceLoader<Witcher3Mount>
{
	internal string LoadJson()
	{
		var doc = parent.DecodeTile( record.TileName )
			?? throw new InvalidDataException( $"navtile '{record.TileName}' not found" );
		return W2NavTile.ToJson( doc );
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "nav_tile", Path );
		return LoadJson();
	}
}
