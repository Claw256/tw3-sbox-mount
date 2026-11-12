using System.Globalization;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// World object placement (phase 6): the objects of a world's layers (sector objects, entity templates, layer components; see docs\PLACEMENT.md) as prefabs, one per terrain tile
/// ("&lt;world folder&gt;/placement/tile_&lt;row&gt;_x_&lt;col&gt;.prefab"), one for everything outside the terrain square ("outside.prefab") and a "stats.prefab" whose child names are the report lines.
/// Every prefab is built when it is first loaded; the world's table (all layers parsed, rows resolved and sorted into tiles) is built once, on the first load of any of them, and kept.
/// Each placed object is a child GameObject with a ModelRenderer on the mount's own <c>mount://witcher3/&lt;mesh&gt;.vmdl</c> model, at its world transform, so a prefab is cloned at the origin.
/// The mount code runs trusted; a game or probe only sees the engine's prefab API (PrefabFile.Load + GameObject.Clone).
/// </summary>
static class WorldPlacement
{
	/// <summary>Registers the prefabs of every world that has terrain tiles (<c>&lt;world folder&gt;/terrain_tiles/tile_R_x_C_res*.w2ter</c>) and a .w2w in the world folder. Reads only the bundle table of contents.</summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		var tileGrid = new Dictionary<string, (int Rows, int Cols)>( StringComparer.OrdinalIgnoreCase );
		var worlds = new Dictionary<string, BundleEntry>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files )
		{
			var slash = path.LastIndexOf( '/' );
			if ( path.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) )
			{
				worlds.TryAdd( path[..(slash + 1)], entry );
			}
			else if ( path.EndsWith( ".w2ter", StringComparison.OrdinalIgnoreCase ) && path[..(slash + 1)].EndsWith( "/terrain_tiles/", StringComparison.OrdinalIgnoreCase ) )
			{
				// tile_<row>_x_<col>_res<n>.w2ter
				var parts = path[(slash + 1)..].Split( '_' );
				if ( parts.Length != 5 || parts[0] != "tile" || parts[2] != "x" || !int.TryParse( parts[1], out var row ) || !int.TryParse( parts[3], out var col ) )
					continue;

				var folder = path[..(slash + 1 - "terrain_tiles/".Length)];
				var known = tileGrid.GetValueOrDefault( folder );
				tileGrid[folder] = (Math.Max( known.Rows, row + 1 ), Math.Max( known.Cols, col + 1 ));
			}
		}

		var registeredWorlds = 0;
		var registered = 0;
		foreach ( var (folder, (rows, cols)) in tileGrid )
		{
			if ( !worlds.TryGetValue( folder, out var worldEntry ) )
				continue;

			var set = new WorldPlacementSet( folder, worldEntry, rows, cols );
			for ( var row = 0; row < rows; row++ )
				for ( var col = 0; col < cols; col++ )
					Add( context, $"{folder}placement/tile_{row}_x_{col}", new PlacementPrefabLoader( set, row, col ) );

			Add( context, $"{folder}placement/outside", new PlacementPrefabLoader( set, -1, -1 ) );
			Add( context, $"{folder}placement/stats", new PlacementPrefabLoader( set, -2, -2 ) );
			registeredWorlds++;
			registered += rows * cols + 2;
		}

		StaticLog.Info( $"Registered {registered} world placement prefabs for {registeredWorlds} worlds" );
	}

	static readonly Sandbox.Diagnostics.Logger StaticLog = new( "witcher3" );

	static void Add( MountContext context, string path, PlacementPrefabLoader loader )
	{
		loader.Flags = ResourceFlags.DeveloperOnly;
		context.Add( ResourceType.PrefabFile, path, loader );
	}

	const float MetresToInches = 39.3700787f;

	/// <summary>
	/// RED world matrix (12 floats: three row vectors with the scale folded in, row-vector convention, then the translation; metres, X east, Y north, Z up) to an engine transform:
	/// the mesh's vertices are already converted with (y, -x, z) * 39.37, so the matrix is conjugated by the same axis change. The image of the engine X axis is the RED Y row,
	/// of the engine Y axis the negated RED X row, of Z the RED Z row, each with its components converted as (y, -x, z). Lengths are the scale; a mirrored matrix
	/// (negative determinant) gets a negative X scale.
	/// </summary>
	public static Transform ToEngine( float[] m, out bool mirrored, out bool sheared )
	{
		static System.Numerics.Vector3 Axis( float[] m, int row ) => new( m[row * 3 + 1], -m[row * 3], m[row * 3 + 2] );

		var cx = Axis( m, 1 );
		var cy = -Axis( m, 0 );
		var cz = Axis( m, 2 );
		var sx = cx.Length();
		var sy = cy.Length();
		var sz = cz.Length();
		mirrored = System.Numerics.Vector3.Dot( System.Numerics.Vector3.Cross( cx, cy ), cz ) < 0;
		var ax = sx > 0 ? cx / sx : System.Numerics.Vector3.UnitX;
		var ay = sy > 0 ? cy / sy : System.Numerics.Vector3.UnitY;
		var az = sz > 0 ? cz / sz : System.Numerics.Vector3.UnitZ;
		if ( mirrored )
		{
			ax = -ax;
			sx = -sx;
		}

		sheared = MathF.Abs( System.Numerics.Vector3.Dot( ax, ay ) ) > 0.01f || MathF.Abs( System.Numerics.Vector3.Dot( ay, az ) ) > 0.01f || MathF.Abs( System.Numerics.Vector3.Dot( ax, az ) ) > 0.01f;

		// A proper rotation from the (possibly slightly off) axes: the Z and X axes are kept, Y is rebuilt as Z cross X.
		var fixedY = System.Numerics.Vector3.Normalize( System.Numerics.Vector3.Cross( az, ax ) );
		var fixedX = System.Numerics.Vector3.Normalize( System.Numerics.Vector3.Cross( fixedY, az ) );
		var basis = new System.Numerics.Matrix4x4( fixedX.X, fixedX.Y, fixedX.Z, 0, fixedY.X, fixedY.Y, fixedY.Z, 0, az.X, az.Y, az.Z, 0, 0, 0, 0, 1 );
		var q = System.Numerics.Quaternion.Normalize( System.Numerics.Quaternion.CreateFromRotationMatrix( basis ) );
		var position = new Vector3( m[10], -m[9], m[11] ) * MetresToInches;
		return new Transform( position, new Rotation( q.X, q.Y, q.Z, q.W ), new Vector3( sx, sy, sz ) );
	}

	/// <summary>Merged shadow geometry (merged_content/**/shadow_mesh_*.w2mesh): a proxy the game renders into the shadow maps only; drawn as colour it shows as grey slabs over the real meshes.</summary>
	public static bool IsShadowProxy( string path )
	{
		var name = path[(path.LastIndexOf( '/' ) + 1)..];
		return path.Contains( "merged_content/", StringComparison.OrdinalIgnoreCase ) && name.StartsWith( "shadow_mesh", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>Low-detail stand-in meshes (environment/textures_entity_proxy/*): one LOD0 chunk drawn at every distance, overlapping the detailed meshes. The "keepproxies" switch keeps them.</summary>
	public static bool IsEntityProxy( string path ) => ( "/" + path ).Contains( "/textures_entity_proxy/", StringComparison.OrdinalIgnoreCase );

	/// <summary>Helper volumes (invisible boxes in the game) are not drawn; same rule as the mount's model list.</summary>
	public static bool IsHelperVolume( string path )
	{
		var name = path[(path.LastIndexOf( '/' ) + 1)..];
		return path.Contains( "weather_volume/", StringComparison.OrdinalIgnoreCase ) || ( name.Contains( "volume", StringComparison.OrdinalIgnoreCase ) && !name.Contains( "no_vol", StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>
	/// Editor and blockout placeholder meshes: the engine's editor box (engine/meshes/editor/*), the blockout boxes (*\blockout_box.w2mesh), the blockout_base wood box (box_wood.w2mesh, grey editor texture) and the interior window distance block.
	/// They are level-design primitives (grey editor texture or no material at all), not set dressing. The "keephelpers" switch keeps them.
	/// </summary>
	public static bool IsEditorHelper( string path )
	{
		var name = path[(path.LastIndexOf( '/' ) + 1)..];
		return path.StartsWith( "engine/meshes/editor/", StringComparison.OrdinalIgnoreCase ) || name.Equals( "blockout_box.w2mesh", StringComparison.OrdinalIgnoreCase ) || name.Equals( "box_wood.w2mesh", StringComparison.OrdinalIgnoreCase ) || path.Contains( "interior_window_distance_block", StringComparison.OrdinalIgnoreCase );
	}
}

/// <summary>One placed mesh: depot path of the .w2mesh and its RED world matrix (see <see cref="WorldPlacement.ToEngine"/>).</summary>
sealed record PlacedObject( string Mesh, float[] Matrix, PlacementSource Source, byte SectorType );

/// <summary>The placement table of one world, built once on first use: layers parsed, rows filtered, objects sorted into the terrain tiles.</summary>
sealed class WorldPlacementSet( string folder, BundleEntry worldEntry, int registeredRows, int registeredCols )
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	public string Folder => folder;
	public int RegisteredRows => registeredRows;
	public int RegisteredCols => registeredCols;

	readonly Dictionary<(int Row, int Col), List<PlacedObject>> _cells = new();
	readonly List<PlacedObject> _outside = new();
	readonly Dictionary<(int Row, int Col), Dictionary<ulong, List<PlacedObject>>> _seen = new();
	readonly Dictionary<string, Model?> _models = new( StringComparer.OrdinalIgnoreCase );
	public List<string> Report { get; } = new();
	public float CornerX, CornerY, TileSize;
	public int Tiles;
	bool _built;

	/// <summary>Counts per outcome (skipped and spawned), for the stats prefab and the log.</summary>
	public SortedDictionary<string, int> Counts { get; } = new();

	void Count( string key, int n = 1 ) => Counts[key] = Counts.GetValueOrDefault( key ) + n;

	public List<PlacedObject> Cell( int row, int col ) => row == -1 ? _outside : _cells.GetValueOrDefault( (row, col) ) ?? new List<PlacedObject>();

	public void EnsureBuilt( Witcher3Mount host )
	{
		if ( _built )
			return;

		var timer = System.Diagnostics.Stopwatch.StartNew();
		Counts.Clear();
		Report.Clear();
		_cells.Clear();
		_outside.Clear();
		var index = host.Index;
		var world = W2World.Parse( worldEntry.Bundle.Read( worldEntry ) );
		CornerX = world.Terrain.CornerX;
		CornerY = world.Terrain.CornerY;
		Tiles = (int)world.Terrain.NumTilesPerEdge;
		TileSize = Tiles > 0 ? world.Terrain.TerrainSize / Tiles : 0;

		var hashes = new Dictionary<ulong, string>( index.Files.Count );
		foreach ( var path in index.Files.Keys )
			hashes[PathHash( path )] = path;

		var hidden = ReadHiddenGroups( index, world );
		var skipHidden = Witcher3Mount.Switch( "skiphidden" );
		var library = new EntityLibrary( p => index.TryGet( p, out var e ) ? e.Bundle.Read( e ) : null );
		var tableStats = new PlacementStats();
		var layers = 0;
		foreach ( var (group, info) in world.AllLayers() )
		{
			var layerPath = BundleIndex.NormalizePath( info.DepotPath );
			if ( !index.TryGet( layerPath, out var layerEntry ) )
			{
				Count( "layers missing" );
				continue;
			}

			var isHidden = IsHidden( group, hidden );
			if ( isHidden )
				Count( "layers in initially hidden groups" );
			if ( isHidden && skipHidden )
				continue;

			W2Layer layer;
			try { layer = W2Layer.Parse( layerEntry.Bundle.Read( layerEntry ) ); }
			catch ( Exception ex )
			{
				Count( "layers failed to parse" );
				Log.Warning( $"placement: layer {layerPath}: {ex.Message}" );
				continue;
			}

			layers++;
			var rows = PlacementTable.Build( layerPath, layer, library, h => hashes.GetValueOrDefault( h ), tableStats );
			Count( "rows (table)", rows.Count );
			if ( isHidden )
				Count( "rows in initially hidden groups", rows.Count );
			foreach ( var row in rows )
				Place( index, row );
		}

		Count( "layers parsed", layers );
		Count( "unresolved sector resources (hash not in bundles)", tableStats.UnresolvedSectorResources );
		Count( "entities", tableStats.Entities );
		Count( "entities with template", tableStats.EntitiesWithTemplate );
		Count( "entities with missing template", tableStats.MissingTemplates );
		Count( "entities without a mesh component", tableStats.TemplateWithoutMesh );
		Count( "distinct meshes placed", _cells.Values.Append( _outside ).SelectMany( l => l ).Select( o => o.Mesh ).Distinct( StringComparer.OrdinalIgnoreCase ).Count() );
		foreach ( var (k, n) in tableStats.NonMeshComponents.OrderByDescending( x => x.Value ).Take( 8 ) )
			Count( $"non-mesh component skipped: {k}", n );

		_built = true;
		Report.Add( $"built in {timer.ElapsedMilliseconds} ms" );
		Log.Info( $"placement {folder}: {Counts.GetValueOrDefault( "placed" )} objects placed, {Counts.GetValueOrDefault( "placed outside the terrain square" )} of them outside the terrain square, in {timer.ElapsedMilliseconds} ms" );
		foreach ( var (k, n) in Counts )
			Log.Info( $"  {k}: {n}" );
	}

	void Place( BundleIndex index, PlacementRow row )
	{
		if ( row.Source == PlacementSource.SectorObject )
		{
			if ( row.SectorType == 2 ) { Count( "skipped: sector type 2 (collision twin)" ); return; }
			if ( row.SectorType is 3 or 10 ) { Count( $"skipped: sector type {row.SectorType} (decal or particle resource)" ); return; }
		}

		if ( row.DuplicatesSector ) { Count( $"skipped: {row.Source} duplicating a sector row" ); return; }
		if ( row.BoneAttached ) { Count( "skipped: bone-attached (needs a pose)" ); return; }
		if ( row.Resource is null ) { Count( "skipped: unresolved resource" ); return; }

		var mesh = BundleIndex.NormalizePath( row.Resource );
		if ( !mesh.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) { Count( "skipped: not a .w2mesh" ); return; }
		if ( !index.TryGet( mesh, out _ ) ) { Count( "skipped: mesh not in bundles" ); return; }
		if ( WorldPlacement.IsHelperVolume( mesh ) ) { Count( "skipped: helper volume mesh" ); return; }
		if ( !Witcher3Mount.Switch( "keephelpers" ) && WorldPlacement.IsEditorHelper( mesh ) ) { Count( "skipped: editor/blockout helper mesh" ); return; }
		if ( !Witcher3Mount.Switch( "keepproxies" ) && WorldPlacement.IsEntityProxy( mesh ) ) { Count( "skipped: entity proxy mesh" ); return; }
		if ( row.Matrix.Length != 12 ) { Count( "skipped: bad matrix" ); return; }

		var placed = new PlacedObject( mesh, row.Matrix, row.Source, row.SectorType );
		var col = TileSize > 0 ? (int)MathF.Floor( (row.Matrix[9] - CornerX) / TileSize ) : -1;
		var tileRow = TileSize > 0 ? (int)MathF.Floor( (row.Matrix[10] - CornerY) / TileSize ) : -1;
		var outside = col < 0 || tileRow < 0 || col >= Tiles || tileRow >= Tiles || tileRow >= registeredRows || col >= registeredCols;
		if ( !Witcher3Mount.Switch( "keepdupes" ) && IsDuplicate( outside ? (-1, -1) : (tileRow, col), placed ) )
		{
			Count( "skipped: exact duplicate placement" );
			return;
		}

		Count( "placed" );
		Count( row.Source == PlacementSource.SectorObject ? $"placed: sector type {row.SectorType}" : $"placed: {row.Source}" );

		if ( outside )
		{
			_outside.Add( placed );
			Count( "placed outside the terrain square" );
			return;
		}

		if ( !_cells.TryGetValue( (tileRow, col), out var list ) )
			_cells[(tileRow, col)] = list = new List<PlacedObject>();
		list.Add( placed );
	}

	/// <summary>
	/// True when an object with the same mesh and a world matrix within 0.01 of every component is already placed in the cell (-1, -1 for outside). The buckets use a hash of
	/// the mesh and the matrix quantised to 0.01; a bucket hit is confirmed component by component. Two matrices that straddle a quantisation boundary can land in different buckets and both be kept.
	/// </summary>
	bool IsDuplicate( (int Row, int Col) cell, PlacedObject placed )
	{
		if ( !_seen.TryGetValue( cell, out var buckets ) )
			_seen[cell] = buckets = new Dictionary<ulong, List<PlacedObject>>();

		var hash = QuantisedHash( placed );
		if ( !buckets.TryGetValue( hash, out var list ) )
			buckets[hash] = list = new List<PlacedObject>();

		foreach ( var other in list )
			if ( string.Equals( other.Mesh, placed.Mesh, StringComparison.OrdinalIgnoreCase ) && SameMatrix( other.Matrix, placed.Matrix ) )
				return true;

		list.Add( placed );
		return false;
	}

	static bool SameMatrix( float[] a, float[] b )
	{
		for ( var i = 0; i < 12; i++ )
			if ( MathF.Abs( a[i] - b[i] ) > 0.01f )
				return false;

		return true;
	}

	static ulong QuantisedHash( PlacedObject placed )
	{
		ulong h = 0xCBF29CE484222325;
		foreach ( var ch in placed.Mesh )
		{
			h ^= (byte)char.ToLowerInvariant( ch );
			h *= 0x100000001B3;
		}

		foreach ( var v in placed.Matrix )
		{
			h ^= unchecked( (ulong)(long)Math.Round( v * 100.0 ) );
			h *= 0x100000001B3;
		}

		return h;
	}

	/// <summary>Path hash used by sector resource records: FNV-1a 64 of the lower-case path with backslashes.</summary>
	static ulong PathHash( string path )
	{
		ulong h = 0xCBF29CE484222325;
		foreach ( var ch in path )
		{
			var c = ch == '/' ? '\\' : char.ToLowerInvariant( ch );
			h ^= (byte)c;
			h *= 0x100000001B3;
		}

		return h;
	}

	/// <summary>The group paths of the world's initially hidden list ("world\...", lower case); empty when the world has none.</summary>
	static HashSet<string> ReadHiddenGroups( BundleIndex index, W2World world )
	{
		var set = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		if ( world.InitiallyHiddenGroups is { } csv && index.TryGet( csv, out var entry ) )
			foreach ( var line in System.Text.Encoding.Latin1.GetString( entry.Bundle.Read( entry ) ).Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).Skip( 1 ) )
				set.Add( line );

		return set;
	}

	/// <summary>A layer is hidden at the start when its group or an enclosing group is in the world's list.</summary>
	static bool IsHidden( W2LayerGroup group, HashSet<string> hidden )
	{
		if ( hidden.Count == 0 )
			return false;

		for ( var g = group; g is not null; g = g.Parent )
			if ( hidden.Contains( "world" + ( g.Parent is null ? "" : "\\" + g.Path ) ) )
				return true;

		return false;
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

	/// <summary>Root "tw3_place_stats"; each child's name is one line: first "grid|cornerX|cornerY|tileSize|tiles|registeredRows|registeredCols", then "key: value" counts.</summary>
	PrefabFile BuildStats( PrefabBuilder builder )
	{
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
		int spawned = 0, failed = 0, mirrored = 0, sheared = 0;
		using ( builder.Scope() )
		{
			var root = new GameObject( true, "tw3_place" );
			foreach ( var placed in objects )
			{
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
				if ( WorldPlacement.IsShadowProxy( placed.Mesh ) )
					renderer.RenderType = ModelRenderer.ShadowRenderType.ShadowsOnly;
				spawned++;
			}

			root.Name = row == -1 ? $"tw3_place outside: {spawned} objects, {failed} failed, {mirrored} mirrored, {sheared} sheared" : $"tw3_place tile {row}_{col}: {spawned} objects, {failed} failed, {mirrored} mirrored, {sheared} sheared";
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
