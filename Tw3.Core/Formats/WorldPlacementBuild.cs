using Tw3.Archive;

namespace Tw3.Formats;

// Inside the namespace so they win over the engine's global types when this file is linked into the mount.
using Vector3 = System.Numerics.Vector3;
using Quaternion = System.Numerics.Quaternion;
using Matrix4x4 = System.Numerics.Matrix4x4;

/// <summary>One placed mesh: depot path of the .w2mesh and its RED world matrix (see <see cref="PlacementTransform.ToEngine"/>).</summary>
public sealed record PlacedObject( string Mesh, float[] Matrix, PlacementSource Source, byte SectorType );

/// <summary>Switches of <see cref="WorldPlacementWorld.Build"/>; the mount fills them from its debug switches (same names).</summary>
public sealed class WorldPlacementOptions
{
	/// <summary>Leave out the layers of the world's initially hidden groups (<c>skiphidden</c>).</summary>
	public bool SkipHidden { get; init; }
	/// <summary>Keep the editor and blockout helper meshes (<c>keephelpers</c>).</summary>
	public bool KeepHelpers { get; init; }
	/// <summary>Keep the low-detail entity proxy meshes (<c>keepproxies</c>).</summary>
	public bool KeepProxies { get; init; }
	/// <summary>Keep exact duplicate placements (<c>keepdupes</c>).</summary>
	public bool KeepDupes { get; init; }
	/// <summary>Receives warnings (layers that fail to parse).</summary>
	public Action<string>? Warn { get; init; }
}

/// <summary>Filters of placed meshes by depot path (shared by the mount's placement prefabs, its instance data and Tw3.Tool).</summary>
public static class PlacementRules
{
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

/// <summary>RED world matrix to engine transform (System.Numerics; the mount wraps it into an engine Transform).</summary>
public static class PlacementTransform
{
	public const float MetresToInches = 39.3700787f;

	/// <summary>
	/// RED world matrix (12 floats: three row vectors with the scale folded in, row-vector convention, then the translation; metres, X east, Y north, Z up) to an engine transform:
	/// the mesh's vertices are already converted with (y, -x, z) * 39.37, so the matrix is conjugated by the same axis change. The image of the engine X axis is the RED Y row,
	/// of the engine Y axis the negated RED X row, of Z the RED Z row, each with its components converted as (y, -x, z). Lengths are the scale; a mirrored matrix
	/// (negative determinant) gets a negative X scale. Position in inches, rotation as a unit quaternion (X, Y, Z, W as the engine's Rotation).
	/// </summary>
	public static void ToEngine( float[] m, out Vector3 position, out Quaternion rotation, out Vector3 scale, out bool mirrored, out bool sheared )
	{
		static Vector3 Axis( float[] m, int row ) => new( m[row * 3 + 1], -m[row * 3], m[row * 3 + 2] );

		var cx = Axis( m, 1 );
		var cy = -Axis( m, 0 );
		var cz = Axis( m, 2 );
		var sx = cx.Length();
		var sy = cy.Length();
		var sz = cz.Length();
		mirrored = Vector3.Dot( Vector3.Cross( cx, cy ), cz ) < 0;
		var ax = sx > 0 ? cx / sx : Vector3.UnitX;
		var ay = sy > 0 ? cy / sy : Vector3.UnitY;
		var az = sz > 0 ? cz / sz : Vector3.UnitZ;
		if ( mirrored )
		{
			ax = -ax;
			sx = -sx;
		}

		sheared = MathF.Abs( Vector3.Dot( ax, ay ) ) > 0.01f || MathF.Abs( Vector3.Dot( ay, az ) ) > 0.01f || MathF.Abs( Vector3.Dot( ax, az ) ) > 0.01f;

		// A proper rotation from the (possibly slightly off) axes: the Z and X axes are kept, Y is rebuilt as Z cross X.
		var fixedY = Vector3.Normalize( Vector3.Cross( az, ax ) );
		var fixedX = Vector3.Normalize( Vector3.Cross( fixedY, az ) );
		var basis = new Matrix4x4( fixedX.X, fixedX.Y, fixedX.Z, 0, fixedY.X, fixedY.Y, fixedY.Z, 0, az.X, az.Y, az.Z, 0, 0, 0, 0, 1 );
		rotation = Quaternion.Normalize( Quaternion.CreateFromRotationMatrix( basis ) );
		position = new Vector3( m[10], -m[9], m[11] ) * MetresToInches;
		scale = new Vector3( sx, sy, sz );
	}

	/// <summary>Relative tolerance of <see cref="IsUniform"/>.</summary>
	public const float UniformTolerance = 0.001f;

	/// <summary>True when the three scale factors agree within <see cref="UniformTolerance"/> of the largest (all positive).</summary>
	public static bool IsUniform( Vector3 scale )
	{
		var max = MathF.Max( scale.X, MathF.Max( scale.Y, scale.Z ) );
		var min = MathF.Min( scale.X, MathF.Min( scale.Y, scale.Z ) );
		return min > 0 && max - min <= UniformTolerance * max;
	}

	/// <summary>
	/// A plain transform: position, rotation and one positive uniform scale (not mirrored, not sheared, the three axis lengths equal within <see cref="UniformTolerance"/>).
	/// Only those go through the instanced draw (an engine Transform carries a per-axis scale, but the instanced path with a non-uniform or negative scale is not verified).
	/// </summary>
	public static bool IsPlain( float[] m, out Vector3 position, out Quaternion rotation, out float uniformScale )
	{
		ToEngine( m, out position, out rotation, out var scale, out var mirrored, out var sheared );
		uniformScale = ( scale.X + scale.Y + scale.Z ) / 3;
		return !mirrored && !sheared && IsUniform( scale );
	}
}

/// <summary>
/// The placement table of one world (docs\PLACEMENT.md): every layer parsed, rows resolved (<see cref="PlacementTable"/>), filtered and sorted into the terrain tiles.
/// Engine-free, shared by the mount (WorldPlacementLoader: tile prefabs and the instance data) and Tw3.Tool (<c>place-instancing</c>), so both see the same objects.
/// </summary>
public sealed class WorldPlacementWorld
{
	public required string Folder { get; init; }
	public int RegisteredRows { get; init; }
	public int RegisteredCols { get; init; }
	public float CornerX { get; private set; }
	public float CornerY { get; private set; }
	public float TileSize { get; private set; }
	public int Tiles { get; private set; }

	/// <summary>Counts per outcome (skipped and placed), for the stats prefab and the log.</summary>
	public SortedDictionary<string, int> Counts { get; } = new();

	/// <summary>Placed objects per terrain tile (row = RED +Y, column = RED +X).</summary>
	public Dictionary<(int Row, int Col), List<PlacedObject>> Cells { get; } = new();

	/// <summary>Placed objects outside the terrain square (or outside the registered tiles).</summary>
	public List<PlacedObject> Outside { get; } = new();

	readonly Dictionary<(int Row, int Col), Dictionary<ulong, List<PlacedObject>>> _seen = new();
	WorldPlacementOptions _options = new();

	void Count( string key, int n = 1 ) => Counts[key] = Counts.GetValueOrDefault( key ) + n;

	/// <summary>The objects of a tile, or of the outside list when <paramref name="row"/> is -1 (empty when the tile has none).</summary>
	public List<PlacedObject> Cell( int row, int col ) => row == -1 ? Outside : Cells.GetValueOrDefault( (row, col) ) ?? new List<PlacedObject>();

	/// <summary>
	/// World folders (ending in '/') that have terrain tiles (<c>&lt;folder&gt;/terrain_tiles/tile_R_x_C_res*.w2ter</c>) and a .w2w in the folder, with the world file and the tile grid
	/// (rows and columns = largest index + 1). Reads only the bundle table of contents.
	/// </summary>
	public static List<(string Folder, BundleEntry World, int Rows, int Cols)> FindWorlds( BundleIndex index )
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

		var list = new List<(string, BundleEntry, int, int)>();
		foreach ( var (folder, (rows, cols)) in tileGrid )
			if ( worlds.TryGetValue( folder, out var worldEntry ) )
				list.Add( (folder, worldEntry, rows, cols) );

		return list;
	}

	/// <summary>Parses the world and all its layers and sorts the placed objects into tiles. Report lines and counts go to <see cref="Counts"/>.</summary>
	public static WorldPlacementWorld Build( BundleIndex index, string folder, BundleEntry worldEntry, int registeredRows, int registeredCols, WorldPlacementOptions options )
	{
		var result = new WorldPlacementWorld { Folder = folder, RegisteredRows = registeredRows, RegisteredCols = registeredCols, _options = options };
		result.Fill( index, worldEntry );
		return result;
	}

	void Fill( BundleIndex index, BundleEntry worldEntry )
	{
		var world = W2World.Parse( worldEntry.Bundle.Read( worldEntry ) );
		CornerX = world.Terrain.CornerX;
		CornerY = world.Terrain.CornerY;
		Tiles = (int)world.Terrain.NumTilesPerEdge;
		TileSize = Tiles > 0 ? world.Terrain.TerrainSize / Tiles : 0;

		var hashes = new Dictionary<ulong, string>( index.Files.Count );
		foreach ( var path in index.Files.Keys )
			hashes[PathHash( path )] = path;

		var hidden = ReadHiddenGroups( index, world );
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
			if ( isHidden && _options.SkipHidden )
				continue;

			W2Layer layer;
			try { layer = W2Layer.Parse( layerEntry.Bundle.Read( layerEntry ) ); }
			catch ( Exception ex )
			{
				Count( "layers failed to parse" );
				_options.Warn?.Invoke( $"placement: layer {layerPath}: {ex.Message}" );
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
		Count( "distinct meshes placed", Cells.Values.Append( Outside ).SelectMany( l => l ).Select( o => o.Mesh ).Distinct( StringComparer.OrdinalIgnoreCase ).Count() );
		foreach ( var (k, n) in tableStats.NonMeshComponents.OrderByDescending( x => x.Value ).Take( 8 ) )
			Count( $"non-mesh component skipped: {k}", n );
		_seen.Clear();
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
		if ( PlacementRules.IsHelperVolume( mesh ) ) { Count( "skipped: helper volume mesh" ); return; }
		if ( !_options.KeepHelpers && PlacementRules.IsEditorHelper( mesh ) ) { Count( "skipped: editor/blockout helper mesh" ); return; }
		if ( !_options.KeepProxies && PlacementRules.IsEntityProxy( mesh ) ) { Count( "skipped: entity proxy mesh" ); return; }
		if ( row.Matrix.Length != 12 ) { Count( "skipped: bad matrix" ); return; }

		var placed = new PlacedObject( mesh, row.Matrix, row.Source, row.SectorType );
		var col = TileSize > 0 ? (int)MathF.Floor( (row.Matrix[9] - CornerX) / TileSize ) : -1;
		var tileRow = TileSize > 0 ? (int)MathF.Floor( (row.Matrix[10] - CornerY) / TileSize ) : -1;
		var outside = col < 0 || tileRow < 0 || col >= Tiles || tileRow >= Tiles || tileRow >= RegisteredRows || col >= RegisteredCols;
		if ( !_options.KeepDupes && IsDuplicate( outside ? (-1, -1) : (tileRow, col), placed ) )
		{
			Count( "skipped: exact duplicate placement" );
			return;
		}

		Count( "placed" );
		Count( row.Source == PlacementSource.SectorObject ? $"placed: sector type {row.SectorType}" : $"placed: {row.Source}" );

		if ( outside )
		{
			Outside.Add( placed );
			Count( "placed outside the terrain square" );
			return;
		}

		if ( !Cells.TryGetValue( (tileRow, col), out var list ) )
			Cells[(tileRow, col)] = list = new List<PlacedObject>();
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
}
