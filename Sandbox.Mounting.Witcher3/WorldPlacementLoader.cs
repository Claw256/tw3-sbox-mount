using System.Globalization;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// World object placement (phase 6): the objects of a world's layers (sector objects, entity templates, layer components; see docs\PLACEMENT.md) as prefabs, one per terrain tile
/// ("&lt;world folder&gt;/placement/tile_&lt;row&gt;_x_&lt;col&gt;.prefab"), one for everything outside the terrain square ("outside.prefab") and a "stats.prefab" whose child names are the report lines.
/// Every prefab is built when it is first loaded; the world's table (all layers parsed, rows resolved and sorted into tiles; <see cref="WorldPlacementWorld"/>, shared with Tw3.Tool) is built once,
/// on the first load of any of them, and kept.
/// Each placed object is a child GameObject with a ModelRenderer on the mount's own <c>mount://witcher3/&lt;mesh&gt;.vmdl</c> model, at its world transform, so a prefab is cloned at the origin.
/// Instancing (docs\PLACEMENT.md "Instancing"): <c>mount://witcher3/data/placement/&lt;world&gt;.json</c> lists the tile objects whose mesh is placed often enough with a plain transform
/// (<see cref="PlacementInstanceSet"/>), for the game's instanced renderer; by default the tile prefabs leave those objects out and the data says <c>prefabsExclude: true</c>
/// (opt out with the debug switch <c>noplaceinstanced</c>, which keeps them in the prefabs and sets <c>prefabsExclude: false</c> so the game does not draw them twice).
/// <c>placeinstmin=N</c> sets the threshold (default <see cref="PlacementInstanceSet.DefaultMinInstances"/>).
/// The mount code runs trusted; a game or probe only sees the engine's prefab API (PrefabFile.Load + GameObject.Clone) and the Text resource.
/// </summary>
static class WorldPlacement
{
	/// <summary>True unless the debug switch <c>noplaceinstanced</c> is set: repeated plain-transform tile objects are left out of tile prefabs and rendered via <c>data/placement/&lt;world&gt;.json</c>.</summary>
	public static bool Instanced => !Witcher3Mount.Switch( "noplaceinstanced" );
	/// <summary>Registers the prefabs and the instance data of every world that has terrain tiles and a .w2w in the world folder. Reads only the bundle table of contents.</summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		var registeredWorlds = 0;
		var registered = 0;
		var data = new List<(string Name, string Path, string Source)>();
		var keys = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (folder, worldEntry, rows, cols) in WorldPlacementWorld.FindWorlds( index ).OrderBy( w => w.Folder, StringComparer.Ordinal ) )
		{
			var set = new WorldPlacementSet( folder, worldEntry, rows, cols );
			for ( var row = 0; row < rows; row++ )
				for ( var col = 0; col < cols; col++ )
					Add( context, $"{folder}placement/tile_{row}_x_{col}", new PlacementPrefabLoader( set, row, col ) );

			Add( context, $"{folder}placement/outside", new PlacementPrefabLoader( set, -1, -1 ) );
			Add( context, $"{folder}placement/stats", new PlacementPrefabLoader( set, -2, -2 ) );
			registeredWorlds++;
			registered += rows * cols + 2;

			// The same folder name under two parents: the first in path order is kept (as for the foliage and env data).
			var key = FoliageExport.WorldKey( folder );
			if ( keys.Add( key ) )
			{
				context.Add( ResourceType.Text, $"data/placement/{key}.json", new PlacementDataLoader( set ) { Flags = ResourceFlags.DeveloperOnly } );
				data.Add( (key, $"data/placement/{key}.json", folder) );
			}
		}

		context.Add( ResourceType.Text, "data/placement/index.json", new DataJsonLoader( () => FoliageExport.IndexJson( data ) ) { Flags = ResourceFlags.DeveloperOnly } );
		StaticLog.Info( $"Registered {registered} world placement prefabs and {data.Count} placement instance documents for {registeredWorlds} worlds" );
	}

	static readonly Sandbox.Diagnostics.Logger StaticLog = new( "witcher3" );

	static void Add( MountContext context, string path, PlacementPrefabLoader loader )
	{
		loader.Flags = ResourceFlags.DeveloperOnly;
		context.Add( ResourceType.PrefabFile, path, loader );
	}

	/// <summary>RED world matrix to an engine transform (<see cref="PlacementTransform.ToEngine"/>, which the instance data uses as well).</summary>
	public static Transform ToEngine( float[] m, out bool mirrored, out bool sheared )
	{
		PlacementTransform.ToEngine( m, out var p, out var q, out var s, out mirrored, out sheared );
		return new Transform( new Vector3( p.X, p.Y, p.Z ), new Rotation( q.X, q.Y, q.Z, q.W ), new Vector3( s.X, s.Y, s.Z ) );
	}
}

/// <summary>The placement table of one world (built once on first use) plus the engine models of its meshes and its instancing split.</summary>
sealed class WorldPlacementSet( string folder, BundleEntry worldEntry, int registeredRows, int registeredCols )
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	public string Folder => folder;
	public int RegisteredRows => registeredRows;
	public int RegisteredCols => registeredCols;

	readonly object _lock = new();
	readonly Dictionary<string, Model?> _models = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, bool> _flowWaterMeshes = new( StringComparer.OrdinalIgnoreCase );
	WorldPlacementWorld? _world;
	PlacementInstanceSet? _instances;
	public List<string> Report { get; } = new();

	/// <summary>True when the mesh uses <c>fx/environment/rivers/water_shader_flow.w2mg</c> (e.g. <c>prolog_river.w2mesh</c>), skipped from generic opaque placement so it does not z-fight with the Z=0 water surface.</summary>
	public bool IsFlowWaterMesh( Witcher3Mount host, string mesh )
	{
		if ( _flowWaterMeshes.TryGetValue( mesh, out var cached ) )
			return cached;

		return _flowWaterMeshes[mesh] = MeshMaterials.IsFlowWaterMesh( host, mesh );
	}

	public float CornerX => _world?.CornerX ?? 0;
	public float CornerY => _world?.CornerY ?? 0;
	public float TileSize => _world?.TileSize ?? 0;
	public int Tiles => _world?.Tiles ?? 0;

	/// <summary>Counts per outcome (skipped and spawned), for the stats prefab and the log.</summary>
	public SortedDictionary<string, int> Counts => _world?.Counts ?? new SortedDictionary<string, int>();

	public List<PlacedObject> Cell( int row, int col ) => _world?.Cell( row, col ) ?? new List<PlacedObject>();

	public WorldPlacementWorld EnsureBuilt( Witcher3Mount host )
	{
		lock ( _lock )
		{
			if ( _world is not null )
				return _world;

			var timer = System.Diagnostics.Stopwatch.StartNew();
			Report.Clear();
			var options = new WorldPlacementOptions
			{
				SkipHidden = Witcher3Mount.Switch( "skiphidden" ),
				KeepHelpers = Witcher3Mount.Switch( "keephelpers" ),
				KeepProxies = Witcher3Mount.Switch( "keepproxies" ),
				KeepDupes = Witcher3Mount.Switch( "keepdupes" ),
				Warn = m => Log.Warning( m ),
			};

			var world = WorldPlacementWorld.Build( host.Index, folder, worldEntry, registeredRows, registeredCols, options );
			Report.Add( $"built in {timer.ElapsedMilliseconds} ms" );
			Log.Info( $"placement {folder}: {world.Counts.GetValueOrDefault( "placed" )} objects placed, {world.Counts.GetValueOrDefault( "placed outside the terrain square" )} of them outside the terrain square, in {timer.ElapsedMilliseconds} ms" );
			foreach ( var (k, n) in world.Counts )
				Log.Info( $"  {k}: {n}" );

			return _world = world;
		}
	}

	/// <summary>The instancing split of this world (built once; reads the headers of the meshes placed at least the threshold number of times).</summary>
	public PlacementInstanceSet Instances( Witcher3Mount host )
	{
		var world = EnsureBuilt( host );
		lock ( _lock )
		{
			if ( _instances is not null )
				return _instances;

			var timer = System.Diagnostics.Stopwatch.StartNew();
			var oneLod = Witcher3Mount.Switch( "onelod" );
			var collisions = host.Collisions;
			var min = Witcher3Mount.SwitchValue( "placeinstmin" ) ?? PlacementInstanceSet.DefaultMinInstances;
			_instances = PlacementInstanceSet.Choose( world, min, mesh => PlacementMeshInfo.Measure( host.Index, mesh, oneLod, p => collisions is not null && collisions.TryGet( p, out var e ) && e.Kind == CollisionKind.Mesh ) );
			var objects = world.Cells.Values.Sum( l => l.Count( _instances.IsInstanced ) );
			Report.Add( $"instancing: {objects} tile objects of {_instances.Meshes.Count} meshes (threshold {_instances.MinInstances}, plain transforms) in {timer.ElapsedMilliseconds} ms; {( WorldPlacement.Instanced ? "left out of the tile prefabs" : "still in the tile prefabs (noplaceinstanced)" )}" );
			Log.Info( $"placement {folder}: {Report[^1]}" );
			return _instances;
		}
	}

	/// <summary>The instance document (<see cref="PlacementExport"/>); an empty document and one warning when it fails.</summary>
	public string InstanceJson( Witcher3Mount host )
	{
		try
		{
			var set = Instances( host );
			var stats = new PlacementExportStats();
			var json = PlacementExport.Build( EnsureBuilt( host ), set, WorldPlacement.Instanced, stats );
			Log.Info( $"placement {folder}: instance data {stats.Instances} instances of {stats.Models} models in {stats.Cells} cells, {json.Length / 1024} KB" );
			return json;
		}
		catch ( Exception e )
		{
			Log.Warning( $"placement {folder}: instance data failed, serving no instances: {e.Message}" );
			return "{\"version\":1,\"prefabsExclude\":false,\"models\":[],\"cells\":[]}";
		}
	}

	/// <summary>The engine model of a placed mesh (cached; null when it fails to load, e.g. skinned and position-only meshes).</summary>
	public Model? LoadModel( string mesh )
	{
		if ( _models.TryGetValue( mesh, out var known ) )
			return known;

		Model? model = null;
		try
		{
			var loaded = Model.Load( $"mount://witcher3/{mesh}.vmdl" );
			if ( loaded is not null && loaded.IsValid() && !loaded.IsError )
				model = loaded;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"placement: {mesh}: {ex.Message}" );
		}

		_models[mesh] = model;
		return model;
	}

	public static string Number( float value ) => value.ToString( "R", CultureInfo.InvariantCulture );
}

/// <summary><c>data/placement/&lt;world&gt;.json</c>: the instanced objects of a world (<see cref="WorldPlacementSet.InstanceJson"/>), built on first load.</summary>
class PlacementDataLoader( WorldPlacementSet set ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "placement data", Path );
		return set.InstanceJson( Host );
	}
}

/// <summary>One placement prefab: a terrain tile (row, col >= 0), everything outside the terrain square (-1) or the stats report (-2).</summary>
class PlacementPrefabLoader( WorldPlacementSet set, int row, int col ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override object Load()
	{
		Witcher3Mount.Trace( "placement", Path );
		set.EnsureBuilt( Host );
		var builder = new PrefabBuilder().WithName( Path );
		return _prefab = row == -2 ? BuildStats( builder ) : BuildCell( builder );
	}

	/// <summary>Root "tw3_place_stats"; each child's name is one line: first "grid|cornerX|cornerY|tileSize|tiles|registeredRows|registeredCols", then "key: value" counts, then the report lines.</summary>
	PrefabFile BuildStats( PrefabBuilder builder )
	{
		// When instancing is active the split is part of what the prefabs contain, so report it.
		if ( WorldPlacement.Instanced )
			set.Instances( Host );

		using ( builder.Scope() )
		{
			var root = new GameObject( true, "tw3_place_stats" );
			_ = new GameObject( root, true, string.Join( "|", "grid", WorldPlacementSet.Number( set.CornerX ), WorldPlacementSet.Number( set.CornerY ), WorldPlacementSet.Number( set.TileSize ), set.Tiles, set.RegisteredRows, set.RegisteredCols ) );
			foreach ( var (key, count) in set.Counts )
				_ = new GameObject( root, true, $"{key}: {count}" );
			foreach ( var line in set.Report )
				_ = new GameObject( root, true, line );
		}

		return builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create the stats prefab" );
	}

	PrefabFile BuildCell( PrefabBuilder builder )
	{
		var objects = set.Cell( row, col );
		int spawned = 0, failed = 0, mirrored = 0, sheared = 0, colliders = 0, instanced = 0;
		var addColliders = !Witcher3Mount.Switch( "noplacecollision" );
		// Tile objects drawn by the game's instanced renderer are left out (outside objects are never instanced).
		var instances = row >= 0 && WorldPlacement.Instanced ? set.Instances( Host ) : null;
		using ( builder.Scope() )
		{
			var root = new GameObject( true, "tw3_place" );
			foreach ( var placed in objects )
			{
				if ( set.IsFlowWaterMesh( Host, placed.Mesh ) )
					continue;

				if ( instances is not null && instances.IsInstanced( placed ) )
				{
					instanced++;
					continue;
				}

				var model = set.LoadModel( placed.Mesh );
				if ( model is null )
				{
					failed++;
					continue;
				}

				var transform = WorldPlacement.ToEngine( placed.Matrix, out var isMirrored, out var isSheared );
				if ( isMirrored ) mirrored++;
				if ( isSheared ) sheared++;

				var go = new GameObject( root, true, placed.Mesh[(placed.Mesh.LastIndexOf( '/' ) + 1)..] );
				go.LocalTransform = transform;
				var renderer = go.Components.Create<ModelRenderer>();
				renderer.Model = model;
				if ( PlacementRules.IsShadowProxy( placed.Mesh ) )
					renderer.RenderType = ModelRenderer.ShadowRenderType.ShadowsOnly;
				// A static collider when the model has physics shapes (collision.cache, or decomposition with the "decompfallback"/"nocachecollision" switches, MeshLoader); a model without any would get the engine's box.
				else if ( addColliders && model.Physics is { Parts.Count: > 0 } )
				{
					var collider = go.Components.Create<ModelCollider>();
					collider.Model = model;
					collider.Static = true;
					colliders++;
				}
				spawned++;
			}

			var what = row == -1 ? "outside" : $"tile {row}_{col}";
			root.Name = $"tw3_place {what}: {spawned} objects, {failed} failed, {mirrored} mirrored, {sheared} sheared, {colliders} colliders, {instanced} instanced";
		}

		return builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create the placement prefab" );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}
