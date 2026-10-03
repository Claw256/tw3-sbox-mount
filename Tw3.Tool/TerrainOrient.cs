using Tw3.Archive;
using Tw3.Formats;

/// <summary>Finds the orientation of terrain tiles in the world by comparing placed static objects with the heightmap.</summary>
static class TerrainOrient
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool terrain-orient <w2w path> [max objects]: stitches the world's level-0 height maps, then for each of the eight ways to lay the image on the world (flips and a transpose)
	// reports how well placed mesh instances (sector type 1) sit on the ground: objects stand on the terrain, so the right orientation gives small, mostly non-negative height differences.
	public static int Run( string worldPath, int maxObjects )
	{
		using var index = BundleIndex.Open( Bundles );
		var world = W2World.Parse( index.Read( worldPath ) );
		var t = world.Terrain;
		var n = (int)t.NumTilesPerEdge;
		var res = (int)t.TileRes;
		var size = n * res;
		var heights = new float[size * size];
		var scale = (t.HighestElevation - t.LowestElevation) / 65535f;
		for ( var i = 0; i < t.TilePaths.Count; i++ )
		{
			var tilePath = BundleIndex.NormalizePath( t.TilePaths[i] );
			var tile = W2Terrain.Parse( index.Read( tilePath ) );
			var level = tile.Levels[0];
			var map = W2Terrain.ReadU16Map( index.Read( tile.BufferPath( tilePath, level.HeightBuffer ) ), level.Resolution );
			int row = i / n, col = i % n;
			for ( var y = 0; y < res; y++ )
				for ( var x = 0; x < res; x++ )
					heights[(row * res + y) * size + col * res + x] = t.LowestElevation + map[y * res + x] * scale;
		}

		Console.WriteLine( $"{worldPath}: {n}x{n} tiles of {res}px, {size}x{size} heights, {t.TerrainSize} m, corner ({t.CornerX}, {t.CornerY})" );

		// Static mesh positions inside the terrain rectangle.
		var points = new List<(float X, float Y, float Z)>();
		foreach ( var (_, layer) in world.AllLayers() )
		{
			if ( layer.DepotPath.Contains( "distant", StringComparison.OrdinalIgnoreCase ) || points.Count >= maxObjects ) continue;
			byte[] data;
			try { data = index.Read( BundleIndex.NormalizePath( layer.DepotPath ) ); }
			catch ( Exception ) { continue; }
			W2Layer parsed;
			try { parsed = W2Layer.Parse( data ); }
			catch ( Exception ) { continue; }
			if ( parsed.Sector is null ) continue;
			foreach ( var o in parsed.Sector.Objects.Where( o => o.Type == 1 ) )
			{
				var (x, y, z) = o.Translation;
				if ( x > t.CornerX && x < t.CornerX + t.TerrainSize && y > t.CornerY && y < t.CornerY + t.TerrainSize )
					points.Add( (x, y, z) );
			}
		}

		Console.WriteLine( $"{points.Count} static mesh instances inside the terrain" );

		// Hypotheses: u = fraction along world X, v = fraction along world Y; image column/row = f( u, v ).
		var names = new[] { "col=+X row=+Y", "col=+X row=-Y", "col=-X row=+Y", "col=-X row=-Y", "col=+Y row=+X", "col=+Y row=-X", "col=-Y row=+X", "col=-Y row=-X" };
		for ( var h = 0; h < 8; h++ )
		{
			var diffs = new List<float>( points.Count );
			foreach ( var (x, y, z) in points )
			{
				float u = (x - t.CornerX) / t.TerrainSize, v = (y - t.CornerY) / t.TerrainSize;
				var (cu, rv) = h switch
				{
					0 => (u, v), 1 => (u, 1 - v), 2 => (1 - u, v), 3 => (1 - u, 1 - v),
					4 => (v, u), 5 => (1 - v, u), 6 => (v, 1 - u), _ => (1 - v, 1 - u)
				};
				var px = Math.Clamp( (int)(cu * size), 0, size - 1 );
				var py = Math.Clamp( (int)(rv * size), 0, size - 1 );
				diffs.Add( z - heights[py * size + px] );
			}

			diffs.Sort();
			var abs = diffs.Select( Math.Abs ).OrderBy( a => a ).ToList();
			Console.WriteLine( $"  {names[h],-14} median |dz| {abs[abs.Count / 2],7:F2} m   within 1 m {abs.Count( a => a < 1 ) * 100.0 / abs.Count,5:F1} %   within 3 m {abs.Count( a => a < 3 ) * 100.0 / abs.Count,5:F1} %   median dz {diffs[diffs.Count / 2],7:F2}" );
		}

		return 0;
	}
}
