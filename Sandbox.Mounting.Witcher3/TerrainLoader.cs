using System.Numerics;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Builds one terrain tile (<c>.w2ter</c>) into a model whose vertices are already in world space (the tile's place in its world), so every tile of a world is spawned at the origin.
/// Layout measured in docs\FORMATS.md: a tile is tileSize metres wide, image column = world +X and image row = world +Y from the world's terrain corner (checked against 14,935 placed meshes,
/// Tw3.Tool terrain-orient), height = lowest + h / 65535 * (highest - lowest). The mesh is a grid of at most 256 quads per edge with three coarser LODs; the last row and column of vertices
/// come from the neighbouring tiles so tiles join without cracks.
/// <para>
/// Tiles with at most <see cref="MaxTileGrounds"/> (15) unique ground texture IDs build a single mesh + single material with zero overhead.
/// Over-budget tiles (&gt;15 ground IDs — 572 tiles across 8 worlds, up to 31 IDs/tile in Novigrad) are recursively subdivided into adaptive
/// quadtree sub-meshes (2×2 or 4×4, max 16 sub-meshes) at LOD 0 inside the same <see cref="Model"/>, each with its own compacted 15-slot control texture and
/// <c>terrain_material_2105</c> material, keeping every draw within 32 texture slots with zero shader changes. LOD 1–3 use a single 15-slot mesh.
/// </para>
/// </summary>
partial class TerrainTileLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	static new readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	const float MetresToInches = 39.3700787f;
	const int FullGrid = 256;
	const int CollisionLod = 2;

	/// <summary>Maximum recursive quadtree split depth for over-budget tiles (depth 2 = 4×4 grid, max 16 sub-meshes per over-budget tile, LOD 0 only).</summary>
	public const int MaxSplitDepth = 2;
	const int SplitGrid = 1 << MaxSplitDepth; // 4

	[GeneratedRegex( @"^(?<dir>.*/)tile_(?<row>\d+)_x_(?<col>\d+)_res(?<res>\d+)\.w2ter$", RegexOptions.IgnoreCase )]
	private static partial Regex TileName();

	static Vector3 Engine( float x, float y, float z ) => new Vector3( y, -x, z ) * MetresToInches;

	/// <summary>One adaptive quadtree region of a terrain tile in <see cref="SplitGrid"/> (0..4) coordinates.</summary>
	internal readonly record struct SubRegion( int GridX0, int GridY0, int GridSize, int DistinctGrounds, int LossySamples );

	protected override async Task<object> LoadAsync()
	{
		Witcher3Mount.Trace( "terrain", Path );
		var path = BundleIndex.NormalizePath( file.Name );
		var match = TileName().Match( path );
		if ( !match.Success )
			throw new NotSupportedException( $"{path}: not a tile name" );

		int row = int.Parse( match.Groups["row"].Value ), col = int.Parse( match.Groups["col"].Value );
		var world = Host.TerrainFor( path ) ?? throw new NotSupportedException( $"{path}: no world definition for this tile" );
		var tiles = (int)world.NumTilesPerEdge;
		var tileSize = world.TileSize;
		var originX = world.CornerX + col * tileSize;
		var originY = world.CornerY + row * tileSize;
		var scale = (world.HighestElevation - world.LowestElevation) / 65535f;

		string Neighbour( int r, int c ) => $"{match.Groups["dir"].Value}tile_{r}_x_{c}_res{match.Groups["res"].Value}.w2ter";

		var tile = W2Terrain.Parse( file.Bundle.Read( file ) );
		var heights = ReadHeights( path, tile );
		var res = tile.Levels[0].Resolution;

		// The neighbours' first row and column close the last quad row and column (the tile's own samples stop one step short of the edge).
		ushort[]? right = col + 1 < tiles ? TryReadHeights( Neighbour( row, col + 1 ) ) : null;
		ushort[]? below = row + 1 < tiles ? TryReadHeights( Neighbour( row + 1, col ) ) : null;
		ushort[]? corner = row + 1 < tiles && col + 1 < tiles ? TryReadHeights( Neighbour( row + 1, col + 1 ) ) : null;
		float Height( int px, int py )
		{
			ushort h;
			if ( px < res && py < res ) h = heights[py * res + px];
			else if ( px >= res && py < res ) h = right is { } r ? r[py * res] : heights[py * res + res - 1];
			else if ( px < res ) h = below is { } b ? b[px] : heights[(res - 1) * res + px];
			else h = corner is { } c ? c[0] : heights[res * res - 1];
			return world.LowestElevation + h * scale;
		}

		var macro = ReadColour( path, tile );
		var level0 = tile.Levels[0];
		var controlRes = level0.Resolution;
		var controlWords = W2Terrain.ReadU16Map( Host.Index.Read( tile.BufferPath( path, level0.ControlBuffer ) ), controlRes );
		var (groundPath, normalPath) = Host.GroundArraysFor( path );
		int Slices( string? arrayPath ) => arrayPath is not null && Host.Textures.ByPath.TryGetValue( arrayPath, out var entry ) ? entry.SliceCount : 0;
		var groundSlices = Slices( groundPath );
		var normalSlices = Slices( normalPath );

		// Plan adaptive quadtree regions: 1 region when <= 15 unique ground IDs (fast path), or recursive 2x2 splits when > 15 (LOD 0 only).
		var regions = PlanSubRegions( controlWords, controlRes );
		var materials = new Material[regions.Count];
		for ( var r = 0; r < regions.Count; r++ )
		{
			var reg = regions[r];
			var controlTex = BuildControlTexture( controlWords, controlRes, reg, out var usedIds );
			var matName = regions.Count == 1 ? $"{path}.vmat" : $"{path}.q{r}.vmat";
			materials[r] = await MeshMaterials.CreateTerrainAsync( Host, matName, macro, controlTex, controlRes, groundPath, groundSlices, normalPath, normalSlices, world.TextureParams, usedIds );
		}

		// LOD 1-3 always use a single 15-slot mesh/material to keep draw calls, Materials, and VRAM control textures low.
		Material lodMaterial;
		if ( regions.Count == 1 )
		{
			lodMaterial = materials[0];
		}
		else
		{
			var fullRegion = new SubRegion( 0, 0, SplitGrid, 0, 0 );
			var lodControlTex = BuildControlTexture( controlWords, controlRes, fullRegion, out var lodUsedIds );
			lodMaterial = await MeshMaterials.CreateTerrainAsync( Host, $"{path}.lod.vmat", macro, lodControlTex, controlRes, groundPath, groundSlices, normalPath, normalSlices, world.TextureParams, lodUsedIds );
		}

		if ( !ThreadSafe.IsMainThread )
			await GameTask.MainThread();

		var builder = Model.Builder.WithName( Path );
		BBox? all = null;
		var lodDistances = new[] { 0f, 250f, 500f, 1000f };
		for ( var lod = 0; lod < 4; lod++ )
		{
			var cells = FullGrid >> lod;
			// Source pixels per grid cell: the tile's resolution over the grid size.
			var step = res / cells;
			var n = cells + 1;
			var vertices = new Vertex[n * n];
			var low = new Vector3( float.MaxValue );
			var high = new Vector3( float.MinValue );
			var cell = tileSize / cells;
			for ( var j = 0; j < n; j++ )
			{
				for ( var i = 0; i < n; i++ )
				{
					var z = Height( i * step, j * step );
					// Slope from the neighbouring samples (central difference, one step each side), in metres.
					var zl = Height( Math.Max( i - 1, 0 ) * step, j * step );
					var zr = Height( Math.Min( i + 1, n - 1 ) * step, j * step );
					var zd = Height( i * step, Math.Max( j - 1, 0 ) * step );
					var zu = Height( i * step, Math.Min( j + 1, n - 1 ) * step );
					var dx = (zr - zl) / ((Math.Min( i + 1, n - 1 ) - Math.Max( i - 1, 0 )) * cell);
					var dy = (zu - zd) / ((Math.Min( j + 1, n - 1 ) - Math.Max( j - 1, 0 )) * cell);
					var normal = System.Numerics.Vector3.Normalize( new System.Numerics.Vector3( -dx, -dy, 1 ) );

					var position = Engine( originX + i * cell, originY + j * cell, z );
					vertices[j * n + i] = new Vertex( position, new Vector3( normal.Y, -normal.X, normal.Z ), new Vector3( 0, -1, 0 ), new Vector4( (float)i / cells, (float)j / cells, 0, 0 ) );
					low = Vector3.Min( low, position );
					high = Vector3.Max( high, position );
				}
			}

			if ( regions.Count == 1 || lod > 0 )
			{
				// Fast path (<= 15 unique ground IDs) or coarser LODs (LOD 1-3): 1 mesh + 1 15-slot material.
				var indices = BuildGridIndices( cells, cells, n );
				var mesh = new Mesh( lod == 0 ? materials[0] : lodMaterial );
				mesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
				mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
				var box = new BBox( low, high );
				mesh.Bounds = box;
				all = all is { } existing ? new BBox( Vector3.Min( existing.Mins, box.Mins ), Vector3.Max( existing.Maxs, box.Maxs ) ) : box;
				builder.AddMesh( mesh, lod );

				if ( lod == CollisionLod && !Witcher3Mount.Switch( "nocollision" ) )
					builder.AddCollisionMesh( vertices.Select( v => v.Position ).ToList(), indices.ToList() );
			}
			else
			{
				// Over-budget tile (>15 ground IDs) at LOD 0: emit one sub-mesh per adaptive quadtree region inside the same Model.
				// Vertices retain their exact full-tile positions, normals, and UVs so adjacent sub-meshes join with zero seams.
				var cellScale = cells / SplitGrid;
				for ( var r = 0; r < regions.Count; r++ )
				{
					var reg = regions[r];
					var i0 = reg.GridX0 * cellScale;
					var j0 = reg.GridY0 * cellScale;
					var subCells = reg.GridSize * cellScale;
					var subN = subCells + 1;
					var subVerts = new Vertex[subN * subN];
					var subLow = new Vector3( float.MaxValue );
					var subHigh = new Vector3( float.MinValue );

					for ( var sj = 0; sj < subN; sj++ )
					{
						var srcRow = (j0 + sj) * n + i0;
						var dstRow = sj * subN;
						for ( var si = 0; si < subN; si++ )
						{
							var v = vertices[srcRow + si];
							subVerts[dstRow + si] = v;
							subLow = Vector3.Min( subLow, v.Position );
							subHigh = Vector3.Max( subHigh, v.Position );
						}
					}

					var subIndices = BuildGridIndices( subCells, subCells, subN );
					var mesh = new Mesh( materials[r] );
					mesh.CreateVertexBuffer( subVerts.Length, subVerts.AsSpan() );
					mesh.CreateIndexBuffer( subIndices.Length, subIndices.AsSpan() );
					var box = new BBox( subLow, subHigh );
					mesh.Bounds = box;
					all = all is { } existing ? new BBox( Vector3.Min( existing.Mins, box.Mins ), Vector3.Max( existing.Maxs, box.Maxs ) ) : box;
					builder.AddMesh( mesh, lod );
				}
			}

			if ( lod > 0 )
				builder.WithLodDistance( lod, lodDistances[lod] * MetresToInches );
		}

		var bounds = all!.Value;
		builder.WithViewBounds( bounds ).WithHullBounds( bounds );
		return builder.Create();
	}

	// Counter-clockwise seen from above (the axis change is a rotation, so this stays the front face in the engine).
	static int[] BuildGridIndices( int cellsX, int cellsY, int rowStride )
	{
		var indices = new int[cellsX * cellsY * 6];
		var k = 0;
		for ( var j = 0; j < cellsY; j++ )
		{
			for ( var i = 0; i < cellsX; i++ )
			{
				int a = j * rowStride + i, b = a + 1, c = a + rowStride, d = c + 1;
				indices[k++] = a; indices[k++] = b; indices[k++] = c;
				indices[k++] = b; indices[k++] = d; indices[k++] = c;
			}
		}

		return indices;
	}

	ushort[] ReadHeights( string path, W2Terrain tile )
	{
		var level = tile.Levels[0];
		return W2Terrain.ReadU16Map( Host.Index.Read( tile.BufferPath( path, level.HeightBuffer ) ), level.Resolution );
	}

	ushort[]? TryReadHeights( string path )
	{
		if ( !Host.Index.TryGet( path, out var entry ) )
			return null;

		try
		{
			var tile = W2Terrain.Parse( entry.Bundle.Read( entry ) );
			return ReadHeights( BundleIndex.NormalizePath( path ), tile );
		}
		catch ( InvalidDataException )
		{
			return null;
		}
	}

	/// <summary>Most ground textures one tile material binds (2 * 15 + control + macro = 32 textures; the engine's per-draw slot table has a 64-bit mask, so the old 64 inputs crashed it).</summary>
	public const int MaxTileGrounds = 15;

	/// <summary>
	/// Plans adaptive quadtree sub-regions for a tile's level-0 control map.
	/// Returns a single full-tile region when distinct ground IDs &lt;= <see cref="MaxTileGrounds"/>; otherwise recursively
	/// subdivides over-budget quadrants (2×2 or 4×4 at <see cref="MaxSplitDepth"/>) including a 1-texel right/bottom border
	/// so bilinear boundary taps stay within the region's ground palette.
	/// </summary>
	internal static List<SubRegion> PlanSubRegions( ushort[] words, int controlRes )
	{
		var result = new List<SubRegion>();
		SplitRecursive( words, controlRes, 0, 0, SplitGrid, 0, result );
		return result;
	}

	static void SplitRecursive( ushort[] words, int controlRes, int gx0, int gy0, int gSize, int depth, List<SubRegion> output )
	{
		var (distinct, lossy) = AnalyzeRegion( words, controlRes, gx0, gy0, gSize );
		if ( distinct <= MaxTileGrounds || depth >= MaxSplitDepth || gSize <= 1 )
		{
			output.Add( new SubRegion( gx0, gy0, gSize, distinct, lossy ) );
			return;
		}

		var half = gSize >> 1;
		SplitRecursive( words, controlRes, gx0, gy0, half, depth + 1, output );
		SplitRecursive( words, controlRes, gx0 + half, gy0, half, depth + 1, output );
		SplitRecursive( words, controlRes, gx0, gy0 + half, half, depth + 1, output );
		SplitRecursive( words, controlRes, gx0 + half, gy0 + half, half, depth + 1, output );
	}

	static (int Distinct, int LossySamples) AnalyzeRegion( ushort[] words, int controlRes, int gx0, int gy0, int gSize )
	{
		var counts = new int[32];
		var texScale = controlRes / SplitGrid;
		var x0 = gx0 * texScale;
		var y0 = gy0 * texScale;
		// Include 1-texel right/bottom border so shader taps at the sub-mesh boundary stay inside this region's palette.
		var xEnd = Math.Min( (gx0 + gSize) * texScale, controlRes - 1 );
		var yEnd = Math.Min( (gy0 + gSize) * texScale, controlRes - 1 );

		uint mask = 0;
		for ( var y = y0; y <= yEnd; y++ )
		{
			var rowBase = y * controlRes;
			for ( var x = x0; x <= xEnd; x++ )
			{
				int w = words[rowBase + x];
				var b = Math.Max( (w & 31) - 1, 0 );
				var o = Math.Max( ((w >> 5) & 31) - 1, 0 );
				counts[b]++;
				counts[o]++;
				mask |= (1u << b) | (1u << o);
			}
		}

		var distinct = BitOperations.PopCount( mask );
		if ( distinct <= MaxTileGrounds )
			return (distinct, 0);

		Array.Sort( counts );
		var lossy = 0;
		for ( var i = 0; i < 32 - MaxTileGrounds; i++ )
			lossy += counts[i];
		return (distinct, lossy);
	}

	/// <summary>
	/// Builds the compacted RGBA8 control texture (R = low byte, G = high byte of each 16-bit word; read with Load, no filtering)
	/// for one <see cref="SubRegion"/>. Ground IDs are ranked by texel count inside the region (plus its 1-texel boundary);
	/// when the region has &lt;= <see cref="MaxTileGrounds"/> distinct IDs every texel in the region maps losslessly.
	/// </summary>
	static Texture BuildControlTexture( ushort[] words, int controlRes, SubRegion region, out int[] usedIds )
	{
		var counts = new long[32];
		var texScale = controlRes / SplitGrid;
		var x0 = region.GridX0 * texScale;
		var y0 = region.GridY0 * texScale;
		var xEnd = Math.Min( (region.GridX0 + region.GridSize) * texScale, controlRes - 1 );
		var yEnd = Math.Min( (region.GridY0 + region.GridSize) * texScale, controlRes - 1 );

		for ( var y = y0; y <= yEnd; y++ )
		{
			var rowBase = y * controlRes;
			for ( var x = x0; x <= xEnd; x++ )
			{
				int w = words[rowBase + x];
				counts[Math.Max( (w & 31) - 1, 0 )]++;
				counts[Math.Max( ((w >> 5) & 31) - 1, 0 )]++;
			}
		}

		var ranked = Enumerable.Range( 0, 32 ).Where( id => counts[id] > 0 ).OrderByDescending( id => counts[id] ).ThenBy( id => id ).ToArray();
		var kept = Math.Min( ranked.Length, MaxTileGrounds );
		usedIds = ranked.Take( kept ).ToArray();
		var remap = new int[32];
		for ( var id = 0; id < 32; id++ )
			remap[id] = 0;

		for ( var rank = 0; rank < ranked.Length; rank++ )
		{
			var id = ranked[rank];
			if ( rank < kept )
			{
				remap[id] = rank;
				continue;
			}

			var best = 0;
			for ( var k = 1; k < kept; k++ )
				if ( Math.Abs( counts[usedIds[k]] - counts[id] ) < Math.Abs( counts[usedIds[best]] - counts[id] ) )
					best = k;
			remap[id] = best;
		}

		var pixels = new byte[words.Length * 4];
		for ( var i = 0; i < words.Length; i++ )
		{
			int w = words[i];
			var baseValue = remap[Math.Max( (w & 31) - 1, 0 )] + 1;
			var overlayValue = remap[Math.Max( ((w >> 5) & 31) - 1, 0 )] + 1;
			var compact = (w & ~0x3FF) | (overlayValue << 5) | baseValue;
			pixels[i * 4] = (byte)(compact & 0xFF);
			pixels[i * 4 + 1] = (byte)(compact >> 8);
			pixels[i * 4 + 3] = 255;
		}

		return Texture.Create( controlRes, controlRes, ImageFormat.RGBA8888 ).WithData( pixels ).WithMips( 1 ).WithStaticUsage().Finish();
	}

	/// <summary>The largest colour map of the tile (BC1) as an RGBA8 texture, or white when the tile has none.</summary>
	Texture ReadColour( string path, W2Terrain tile )
	{
		var level = tile.Levels.FirstOrDefault( l => l.ColorBuffer >= 0 );
		if ( level is null )
			return Texture.White;

		var pixels = BcDecoder.Decode( BcDecoder.Kind.Bc1, level.Resolution, level.Resolution, Host.Index.Read( tile.BufferPath( path, level.ColorBuffer ) ) );
		return Texture.Create( level.Resolution, level.Resolution, ImageFormat.RGBA8888 ).WithData( pixels ).WithMips( 1 ).WithStaticUsage().Finish();
	}

	/// <summary>
	/// Audits White Orchard and Novigrad over-budget terrain tiles (&gt;15 unique ground IDs), reports adaptive quadrant split results,
	/// and loads one &gt;15-slot White Orchard tile live to verify multi-submesh Model generation.
	/// </summary>
	[ConCmd( "witcher3_terrain_audit", Help = "Audit >15-slot terrain tiles in White Orchard and Novigrad and load one split White Orchard tile live." )]
	public static void TerrainAuditCommand()
	{
		if ( Sandbox.Mounting.Directory.Get( "witcher3" ) is not Witcher3Mount mount || !mount.IsMounted )
		{
			Log.Warning( "[witcher3_terrain_audit] Witcher 3 mount is not mounted." );
			return;
		}

		string? sampleOverBudgetWhiteOrchard = null;
		var sampleGrounds = 0;

		foreach ( var (worldName, prefix) in new[] { ("prolog_village", "levels/prolog_village/"), ("novigrad", "levels/novigrad/") } )
		{
			int total = 0, over15 = 0, cleanSplit = 0, totalSubMeshes = 0, maxGrounds = 0;
			long lossyBefore = 0, lossyAfter = 0;

			foreach ( var (path, entry) in mount.Index.Files )
			{
				if ( !path.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) || !path.EndsWith( ".w2ter", StringComparison.OrdinalIgnoreCase ) )
					continue;

				total++;
				var tile = W2Terrain.Parse( entry.Bundle.Read( entry ) );
				var lvl = tile.Levels[0];
				var words = W2Terrain.ReadU16Map( mount.Index.Read( tile.BufferPath( path, lvl.ControlBuffer ) ), lvl.Resolution );
				var (distinct, lossy0) = AnalyzeRegion( words, lvl.Resolution, 0, 0, SplitGrid );
				if ( distinct > maxGrounds )
					maxGrounds = distinct;

				if ( distinct <= MaxTileGrounds )
					continue;

				over15++;
				lossyBefore += lossy0;
				var regions = PlanSubRegions( words, lvl.Resolution );
				totalSubMeshes += regions.Count;
				var after = regions.Sum( r => (long)r.LossySamples );
				lossyAfter += after;
				if ( after == 0 )
					cleanSplit++;

				if ( worldName == "prolog_village" && (sampleOverBudgetWhiteOrchard is null || distinct > sampleGrounds) )
				{
					sampleOverBudgetWhiteOrchard = path;
					sampleGrounds = distinct;
				}
			}

			var pctEliminated = lossyBefore > 0 ? 100.0 * (1.0 - (double)lossyAfter / lossyBefore) : 100.0;
			Log.Info(
				$"[witcher3_terrain_audit] {worldName}: total={total}, over15={over15} (maxGrounds={maxGrounds}), " +
				$"zeroLossyTiles={cleanSplit}/{over15}, totalSubMeshes={totalSubMeshes}, lossySamples={lossyBefore} -> {lossyAfter} ({pctEliminated:F2}% eliminated)" );
		}

		if ( sampleOverBudgetWhiteOrchard is null )
		{
			Log.Warning( "[witcher3_terrain_audit] No >15-slot White Orchard tile found." );
			return;
		}

		var tileModelPath = $"{sampleOverBudgetWhiteOrchard}.vmdl";
		var mountUrl = $"mount://witcher3/{tileModelPath}";
		Log.Info( $"[witcher3_terrain_audit] Loading >15-slot White Orchard tile live ({sampleGrounds} grounds): {mountUrl}" );
		var model = Model.Load( mountUrl );
		if ( model is not null && model.IsValid() && !model.IsError )
		{
			Log.Info( $"[witcher3_terrain_audit] OK: loaded {tileModelPath} | MeshCount={model.MeshCount}, Bounds={model.Bounds.Mins}..{model.Bounds.Maxs}" );
		}
		else
		{
			Log.Warning( $"[witcher3_terrain_audit] FAILED to load {tileModelPath} as Model." );
		}
	}
}
