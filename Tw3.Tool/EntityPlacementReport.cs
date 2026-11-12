using Tw3.Archive;
using Tw3.Formats;

/// <summary>Terrain cross-check and TSV output of <c>entity-placements</c>.</summary>
static partial class EntityProbe
{
	/// <summary>Lays the stitched level-0 height maps on the world (image column = +X, row = +Y, row 0 at the terrain corner; FORMATS "Terrain tile orientation") and compares placement heights with the ground.</summary>
	static int TerrainCheck( BundleIndex index, W2World world, List<PlacementRow> all, string? tsv )
	{
		var t = world.Terrain;
		var n = (int)t.NumTilesPerEdge;
		var res = (int)t.TileRes;
		var size = n * res;
		var heights = new float[size * size];
		var scale = (t.HighestElevation - t.LowestElevation) / 65535f;
		for ( var i = 0; i < t.TilePaths.Count; i++ )
		{
			var tp = BundleIndex.NormalizePath( t.TilePaths[i] );
			var tile = W2Terrain.Parse( index.Read( tp ) );
			var level = tile.Levels[0];
			var map = W2Terrain.ReadU16Map( index.Read( tile.BufferPath( tp, level.HeightBuffer ) ), level.Resolution );
			int row = i / n, col = i % n;
			for ( var y = 0; y < res; y++ )
				for ( var x = 0; x < res; x++ )
					heights[(row * res + y) * size + col * res + x] = t.LowestElevation + map[y * res + x] * scale;
		}

		float Ground( float x, float y ) => heights[Math.Clamp( (int)((y - t.CornerY) / t.TerrainSize * size), 0, size - 1 ) * size + Math.Clamp( (int)((x - t.CornerX) / t.TerrainSize * size), 0, size - 1 )];
		bool Inside( PlacementRow r ) => r.Matrix[9] > t.CornerX && r.Matrix[9] < t.CornerX + t.TerrainSize && r.Matrix[10] > t.CornerY && r.Matrix[10] < t.CornerY + t.TerrainSize;
		void Check( string name, IEnumerable<PlacementRow> rows )
		{
			var diffs = rows.Where( Inside ).Select( r => Math.Abs( r.Matrix[11] - Ground( r.Matrix[9], r.Matrix[10] ) ) ).OrderBy( d => d ).ToList();
			if ( diffs.Count == 0 ) { Console.WriteLine( $"  {name,-48} none" ); return; }
			Console.WriteLine( $"  {name,-48} {diffs.Count,7} rows, median |dz| {diffs[diffs.Count / 2],6:F2} m, within 1 m {diffs.Count( d => d < 1 ) * 100.0 / diffs.Count,5:F1} %, within 3 m {diffs.Count( d => d < 3 ) * 100.0 / diffs.Count,5:F1} %" );
		}

		Console.WriteLine( "terrain cross-check (|z - ground height| under the row's origin; sector type 1 is the orientation ground truth, 61 % within 1 m):" );
		var notDistant = all.Where( r => !r.Layer.Contains( "distant", StringComparison.OrdinalIgnoreCase ) ).ToList();
		Check( "sector type 1 (no distant_mountains)", notDistant.Where( r => r.Source == PlacementSource.SectorObject && r.SectorType == 1 ) );
		Check( "sector type 7", notDistant.Where( r => r.Source == PlacementSource.SectorObject && r.SectorType == 7 ) );
		Check( "template mesh rows, not bone-attached", notDistant.Where( r => r.Source == PlacementSource.TemplateComponent && !r.BoneAttached ) );
		Check( "layer mesh components", notDistant.Where( r => r.Source == PlacementSource.LayerComponent ) );
		Check( "layer mesh components not duplicating a sector row", notDistant.Where( r => r.Source == PlacementSource.LayerComponent && !r.DuplicatesSector ) );

		if ( tsv is not null )
		{
			using var w = new StreamWriter( tsv );
			w.WriteLine( "layer\tsource\tsectorType\tentityChunk\tentityType\ttemplate\tcomponent\tcomponentType\tresource\tboneAttached\tduplicatesSector\tm00\tm01\tm02\tm10\tm11\tm12\tm20\tm21\tm22\tx\ty\tz" );
			foreach ( var r in all )
				w.WriteLine( string.Join( "\t", r.Layer, r.Source, r.SectorType, r.EntityChunk, r.EntityType, r.Template ?? "", r.ComponentName, r.ComponentType, r.Resource ?? "", r.BoneAttached ? 1 : 0, r.DuplicatesSector ? 1 : 0,
					string.Join( "\t", r.Matrix.Select( v => v.ToString( "G7", System.Globalization.CultureInfo.InvariantCulture ) ) ) ) );
			Console.WriteLine( $"wrote {all.Count} rows to {tsv}" );
		}

		return 0;
	}
}
