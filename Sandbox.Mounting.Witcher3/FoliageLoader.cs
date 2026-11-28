using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Foliage placement (phase 6): the trees and bushes of a world's <c>.flyr</c> foliage cells (docs\S4_WORLD.md) as prefabs, one per cell:
/// <c>&lt;world folder&gt;/foliage/cell_&lt;x&gt;_&lt;y&gt;.prefab</c> (x, y = the cell's minimum corner in metres from its file name, <see cref="FoliagePaths.CellName"/>), plus
/// <c>&lt;world folder&gt;/foliage/cells.prefab</c> whose child names are the cell prefab paths of that world. Only the tree section of a cell is placed (the grass section is skipped).
/// Each instance is a child GameObject with a ModelRenderer on <c>mount://witcher3/&lt;tree&gt;.srt.vmdl</c> (SrtLoader) at its world transform, so a prefab is cloned at the origin.
/// Debug switches (%TEMP%\tw3_groups.txt): <c>foliageprefabs</c> (opt-in registration, in Witcher3Mount; the game draws foliage instanced from <see cref="FoliageData"/> instead), <c>foliageyawflip</c> negates the yaw (its sign is assumed), <c>nofoliagecollision</c>,
/// <c>foliagestride=N</c> keeps every N-th instance, <c>foliageminheight=N</c> skips instances whose scaled tree height is below N centimetres.
/// </summary>
static class FoliagePlacement
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	/// <summary>Registers the cell prefabs of every world folder (a folder with a .w2w) that owns .flyr files. Reads only the bundle table of contents.</summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		var worldFolders = index.Files.Keys.Where( k => k.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ).Select( k => k[..(k.LastIndexOf( '/' ) + 1)] ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
		var cellsByWorld = new Dictionary<string, List<string>>( StringComparer.OrdinalIgnoreCase );
		var taken = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var registered = 0;
		foreach ( var (path, entry) in index.Files )
		{
			if ( !path.EndsWith( ".flyr", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var world = FoliagePaths.OwnerWorld( path, worldFolders );
			if ( world is null )
				continue;

			var fileName = path[(path.LastIndexOf( '/' ) + 1)..];
			var name = FoliagePaths.CellName( fileName ) ?? System.IO.Path.GetFileNameWithoutExtension( fileName ).Replace( '.', 'p' );
			if ( !cellsByWorld.TryGetValue( world, out var cells ) )
				cellsByWorld[world] = cells = new List<string>();

			var prefabPath = $"{world}foliage/{name}";
			if ( !taken.Add( prefabPath ) )
			{
				prefabPath = $"{prefabPath}_{cells.Count}";
				taken.Add( prefabPath );
			}

			cells.Add( prefabPath );
			Add( context, prefabPath, new FoliageCellLoader( entry ) );
			registered++;
		}

		foreach ( var (world, cells) in cellsByWorld )
			Add( context, $"{world}foliage/cells", new FoliageIndexLoader( cells ) );

		Log.Info( $"Registered {registered} foliage cell prefabs for {cellsByWorld.Count} worlds" );
	}

	static void Add( MountContext context, string path, ResourceLoader<Witcher3Mount> loader )
	{
		loader.Flags = ResourceFlags.DeveloperOnly;
		context.Add( ResourceType.PrefabFile, path, loader );
	}

	static readonly Dictionary<string, Model?> models = new( StringComparer.OrdinalIgnoreCase );
	static readonly Dictionary<string, float> heights = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The engine model of a tree (cached; null when it fails to load).</summary>
	public static Model? LoadModel( string srt )
	{
		if ( models.TryGetValue( srt, out var known ) )
			return known;

		Model? model = null;
		try
		{
			var loaded = Model.Load( $"mount://witcher3/{srt}.vmdl" );
			if ( loaded is not null && loaded.IsValid() && !loaded.IsError )
				model = loaded;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"foliage: {srt}: {ex.Message}" );
		}

		return models[srt] = model;
	}

	/// <summary>Height in metres of a tree's header bounds (for the foliageminheight switch; cached; 0 when the file is missing).</summary>
	public static float TreeHeight( Witcher3Mount host, string srt )
	{
		if ( heights.TryGetValue( srt, out var known ) )
			return known;

		var height = 0f;
		try
		{
			if ( host.Index.TryGet( srt, out var entry ) )
				height = SrtTree.Parse( entry.Bundle.Read( entry ) ).Extent.Z;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"foliage: {srt}: {ex.Message}" );
		}

		return heights[srt] = height;
	}

	/// <summary>
	/// Engine transform of a foliage instance: position (x, y, z) metres converted as the mesh vertices ((y, -x, z) * 39.37), uniform scale, and the yaw atan2( sin, cos ) about Z.
	/// The axis change is itself a rotation about Z, so a yaw keeps its angle; the sign of the stored yaw is assumed (same positive direction as a RED Z rotation), "foliageyawflip" negates it.
	/// </summary>
	public static Transform ToEngine( FoliageInstance i, bool flipYaw )
	{
		var position = MeshLoader.Convert( new System.Numerics.Vector3( i.X, i.Y, i.Z ) );
		var yaw = i.YawDegrees * (flipYaw ? -1 : 1);
		return new Transform( position, Rotation.FromYaw( yaw ), i.Scale );
	}
}

/// <summary>One foliage cell as a prefab: a root "tw3_foliage cell ..." with one child per tree instance.</summary>
class FoliageCellLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override object Load()
	{
		Witcher3Mount.Trace( "foliage", Path );
		var cell = W2FoliageCell.Parse( file.Bundle.Read( file ) );
		var flipYaw = Witcher3Mount.Switch( "foliageyawflip" );
		var addColliders = !Witcher3Mount.Switch( "nofoliagecollision" );
		var stride = Math.Max( 1, Witcher3Mount.SwitchValue( "foliagestride" ) ?? 1 );
		var minHeight = (Witcher3Mount.SwitchValue( "foliageminheight" ) ?? 0) / 100f;
		int spawned = 0, failed = 0, filtered = 0, colliders = 0, n = 0;

		var builder = new PrefabBuilder().WithName( Path );
		using ( builder.Scope() )
		{
			var root = new GameObject( true, "tw3_foliage" );
			foreach ( var (treePath, instances) in cell.Trees )
			{
				var srt = BundleIndex.NormalizePath( treePath );
				var name = srt[(srt.LastIndexOf( '/' ) + 1)..];
				Model? model = null;
				var loaded = false;
				foreach ( var instance in instances )
				{
					if ( n++ % stride != 0 || !(instance.Scale > 0) || (minHeight > 0 && FoliagePlacement.TreeHeight( Host, srt ) * instance.Scale < minHeight) )
					{
						filtered++;
						continue;
					}

					if ( !loaded )
					{
						model = FoliagePlacement.LoadModel( srt );
						loaded = true;
					}

					if ( model is null )
					{
						failed++;
						continue;
					}

					var go = new GameObject( root, true, name );
					go.LocalTransform = FoliagePlacement.ToEngine( instance, flipYaw );
					var renderer = go.Components.Create<ModelRenderer>();
					renderer.Model = model;
					// A static collider when the tree has collision objects (SrtLoader adds its capsules); a model without any would get the engine's box.
					if ( addColliders && model.Physics is { Parts.Count: > 0 } )
					{
						var collider = go.Components.Create<ModelCollider>();
						collider.Model = model;
						collider.Static = true;
						colliders++;
					}

					spawned++;
				}
			}

			root.Name = $"tw3_foliage {Path}: {spawned} trees, {failed} failed, {filtered} filtered, {colliders} colliders, {cell.Grass.Sum( g => g.Instances.Count )} grass skipped";
		}

		return _prefab = builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create the foliage prefab" );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}

/// <summary>The cell list of one world as a prefab: root "tw3_foliage_cells" whose child names are the cell prefab paths (without the .prefab extension).</summary>
class FoliageIndexLoader( List<string> cells ) : ResourceLoader<Witcher3Mount>
{
	PrefabFile? _prefab;

	protected override object Load()
	{
		var builder = new PrefabBuilder().WithName( Path );
		using ( builder.Scope() )
		{
			var root = new GameObject( true, "tw3_foliage_cells" );
			foreach ( var cell in cells )
				_ = new GameObject( root, true, cell );
		}

		return _prefab = builder.Create() ?? throw new InvalidOperationException( $"{Path}: could not create the foliage cell list" );
	}

	protected override void Shutdown()
	{
		PrefabBuilder.Destroy( _prefab );
		_prefab = null;
		base.Shutdown();
	}
}

/// <summary>
/// Foliage instances per world for the game's instanced renderer (Tw3Foliage in the game project) as lazily generated JSON text: <c>mount://witcher3/data/foliage/&lt;world&gt;.json</c>
/// (<see cref="FoliageExport"/>, schema in docs\SPEEDTREE.md "Instanced foliage data") and <c>data/foliage/index.json</c> listing the worlds. The world key is the .w2w's folder name,
/// as for <see cref="LightData"/>. Registration reads only the bundle table of contents; a world's cells and the trees they place are decoded on its first load (White Orchard: 4.4 MB,
/// 124,816 instances of 123 trees). Positions use <see cref="MeshLoader.Convert"/> and the yaw rule of <see cref="FoliagePlacement.ToEngine"/> (switch <c>foliageyawflip</c>).
/// A world that fails to decode serves an empty document and one warning.
/// </summary>
static class FoliageData
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	public static void Register( MountContext context, BundleIndex index )
	{
		var folders = FoliageExport.WorldFolders( index );
		var owners = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in index.Files.Keys )
			if ( path.EndsWith( ".flyr", StringComparison.OrdinalIgnoreCase ) && FoliagePaths.OwnerWorld( path, folders ) is { } owner )
				owners.Add( owner );

		var worlds = new List<(string Name, string Path, string Source)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var folder in owners.OrderBy( f => f, StringComparer.Ordinal ) )
		{
			var name = FoliageExport.WorldKey( folder );
			// The same folder name under two parents: the first in path order is kept (as for EnvData).
			if ( !seen.Add( name ) ) continue;

			var world = folder;
			context.Add( ResourceType.Text, $"data/foliage/{name}.json", new DataJsonLoader( () => Build( index, world, name ) ) { Flags = ResourceFlags.DeveloperOnly } );
			worlds.Add( (name, $"data/foliage/{name}.json", folder) );
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/foliage/index.json", new DataJsonLoader( () => FoliageExport.IndexJson( worlds ) ) { Flags = ResourceFlags.DeveloperOnly } );
		Log.Info( $"Registered foliage instance data for {worlds.Count} worlds (decoded on first load)" );
	}

	static string Build( BundleIndex index, string folder, string name )
	{
		try
		{
			var options = new FoliageExportOptions
			{
				FlipYaw = Witcher3Mount.Switch( "foliageyawflip" ),
				Cards = Witcher3Mount.Switch( "nosrtcards" ) ? SrtCardMode.Collapsed : Witcher3Mount.Switch( "srtcrosscards" ) ? SrtCardMode.Cross : SrtCardMode.Plane,
				MaxLods = Witcher3Mount.Switch( "onelod" ) ? 1 : null,
				NoCollision = Witcher3Mount.Switch( "nocollision" ) || Witcher3Mount.Switch( "nosrtcollision" ),
				Convert = v =>
				{
					var e = MeshLoader.Convert( v );
					return new System.Numerics.Vector3( e.x, e.y, e.z );
				},
			};

			var stats = new FoliageExportStats();
			var json = FoliageExport.Build( index, folder, options, stats );
			Log.Info( $"Foliage {name}: {stats.Instances} tree instances of {stats.Models} trees in {stats.Cells} cells ({stats.CellFailures} cells and {stats.ModelFailures} trees failed), {json.Length / 1024} KB" );
			return json;
		}
		catch ( Exception e )
		{
			Log.Warning( $"Foliage {name} failed, serving no instances: {e.Message}" );
			return "{\"version\":1,\"models\":[],\"cells\":[]}";
		}
	}
}
