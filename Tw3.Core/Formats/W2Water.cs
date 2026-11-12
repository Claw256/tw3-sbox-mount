using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>What a water surface is, judged from its material graph (see docs/S4_WORLD.md for the sweep behind the names).</summary>
public enum WaterSurfaceKind
{
	/// <summary>No water material.</summary>
	None,
	/// <summary>Standing water (the game's <c>transparent_reflective</c> water graph; lakes, ponds, sea inlets).</summary>
	Still,
	/// <summary>Flowing water (the <c>m_river_vertex_offset</c> graph family; river and stream meshes, some with a foam parameter).</summary>
	River,
	/// <summary>Waterfall (<c>m_waterfall_mesh_2</c> and related graphs).</summary>
	Waterfall,
	/// <summary>A water-named mesh whose graph is not one of the above.</summary>
	Other,
}

/// <summary>One water plane of a world: a whole terrain tile standing at a constant water height.</summary>
/// <param name="Row">Tile row (image row of the stitched heightmap, row 0 at the terrain corner).</param>
/// <param name="Col">Tile column.</param>
/// <param name="Height">Water height in world Z metres (the tile's minWaterHeight).</param>
public sealed record WaterPlane( int Row, int Col, float Height );

/// <summary>
/// The water system as the world data describes it. Two parts, both verified by sweep (Tw3.Tool water water-sweep):
/// (1) standing water is a per-terrain-tile height from the .w2w CClipMap's <c>minWaterHeight</c> array
/// (index = row * numTilesPerEdge + col, same order as the tile list; non-zero = the tile has water) and the
/// material graph decides what a placed surface looks like; (2) flowing and falling water are ordinary
/// .w2mesh resources (environment\water\..., fx\environment\rivers\...) placed like other meshes.
/// </summary>
public static class W2Water
{
	/// <summary>Classifies a material graph path (e.g. "engine\materials\graphs\transparent_reflective").</summary>
	public static WaterSurfaceKind ClassifyGraph( string? graphPath )
	{
		if ( string.IsNullOrEmpty( graphPath ) ) return WaterSurfaceKind.None;
		var g = graphPath.Replace( '/', '\\' );
		if ( g.Contains( "waterfall", StringComparison.OrdinalIgnoreCase ) ) return WaterSurfaceKind.Waterfall;
		if ( g.Contains( "river", StringComparison.OrdinalIgnoreCase ) ) return WaterSurfaceKind.River;
		if ( g.Contains( "transparent_reflective", StringComparison.OrdinalIgnoreCase ) ) return WaterSurfaceKind.Still;
		return WaterSurfaceKind.None;
	}

	/// <summary>Classifies a mesh by its material graphs, falling back to water words in its own path.</summary>
	public static WaterSurfaceKind ClassifyMesh( string meshPath, IEnumerable<string?> graphPaths )
	{
		var best = WaterSurfaceKind.None;
		foreach ( var g in graphPaths )
		{
			var kind = ClassifyGraph( g );
			if ( kind == WaterSurfaceKind.Waterfall ) return kind;
			if ( kind != WaterSurfaceKind.None ) best = kind;
		}

		if ( best != WaterSurfaceKind.None ) return best;
		var p = meshPath.Replace( '/', '\\' );
		return p.Contains( "water", StringComparison.OrdinalIgnoreCase ) || p.Contains( "river", StringComparison.OrdinalIgnoreCase )
			? WaterSurfaceKind.Other
			: WaterSurfaceKind.None;
	}

	/// <summary>The tiles of a world that carry standing water (minWaterHeight != 0), in row-major tile order.</summary>
	public static List<WaterPlane> WaterTiles( W2WorldTerrain terrain )
	{
		var planes = new List<WaterPlane>();
		var perEdge = (int)terrain.NumTilesPerEdge;
		for ( var i = 0; i < terrain.MinWaterHeight.Count && i < perEdge * perEdge; i++ )
		{
			var h = terrain.MinWaterHeight[i];
			if ( h != 0 )
				planes.Add( new WaterPlane( i / perEdge, i % perEdge, h ) );
		}

		return planes;
	}
}
