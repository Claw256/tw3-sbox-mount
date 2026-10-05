using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Builds one terrain tile (<c>.w2ter</c>) into a model whose vertices are already in world space (the tile's place in its world), so every tile of a world is spawned at the origin.
/// Layout measured in docs\FORMATS.md: a tile is tileSize metres wide, image column = world +X and image row = world +Y from the world's terrain corner (checked against 14,935 placed meshes,
/// Tw3.Tool terrain-orient), height = lowest + h / 65535 * (highest - lowest). The mesh is a grid of at most 256 quads per edge with three coarser LODs; the last row and column of vertices
/// come from the neighbouring tiles so tiles join without cracks. The diffuse is the tile's colour map (a macro colour map, not the real splatted terrain material).
/// </summary>
partial class TerrainTileLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	const float MetresToInches = 39.3700787f;
	const int FullGrid = 256;

	[GeneratedRegex( @"^(?<dir>.*/)tile_(?<row>\d+)_x_(?<col>\d+)_res(?<res>\d+)\.w2ter$", RegexOptions.IgnoreCase )]
	private static partial Regex TileName();

	static Vector3 Engine( float x, float y, float z ) => new Vector3( y, -x, z ) * MetresToInches;

	protected override object Load()
	{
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
		var control = ReadControl( path, tile, out var controlRes );
		var groundPath = Host.GroundArrayFor( path );

		var material = MeshMaterials.CreateTerrain( $"{path}.vmat", macro, control, controlRes, groundPath, groundPath is not null && Host.Textures.ByPath.TryGetValue( groundPath, out var groundEntry ) ? groundEntry.SliceCount : 0, world.TextureParams );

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

			// Counter-clockwise seen from above (the axis change is a rotation, so this stays the front face in the engine).
			var indices = new int[cells * cells * 6];
			var k = 0;
			for ( var j = 0; j < cells; j++ )
			{
				for ( var i = 0; i < cells; i++ )
				{
					int a = j * n + i, b = a + 1, c = a + n, d = c + 1;
					indices[k++] = a; indices[k++] = b; indices[k++] = c;
					indices[k++] = b; indices[k++] = d; indices[k++] = c;
				}
			}

			var mesh = new Mesh( material );
			mesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() );
			mesh.CreateIndexBuffer( indices.Length, indices.AsSpan() );
			var box = new BBox( low, high );
			mesh.Bounds = box;
			all = all is { } existing ? new BBox( Vector3.Min( existing.Mins, box.Mins ), Vector3.Max( existing.Maxs, box.Maxs ) ) : box;
			builder.AddMesh( mesh, lod );
			if ( lod > 0 )
				builder.WithLodDistance( lod, lodDistances[lod] * MetresToInches );
		}

		var bounds = all!.Value;
		builder.WithViewBounds( bounds ).WithHullBounds( bounds );
		return builder.Create();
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

	/// <summary>The level-0 control map as an RGBA8 texture (R = low byte, G = high byte of each 16-bit word; the shader reads it with Load, no filtering).</summary>
	Texture ReadControl( string path, W2Terrain tile, out int resolution )
	{
		var level = tile.Levels[0];
		resolution = level.Resolution;
		var words = W2Terrain.ReadU16Map( Host.Index.Read( tile.BufferPath( path, level.ControlBuffer ) ), level.Resolution );
		var pixels = new byte[words.Length * 4];
		for ( var i = 0; i < words.Length; i++ )
		{
			pixels[i * 4] = (byte)(words[i] & 0xFF);
			pixels[i * 4 + 1] = (byte)(words[i] >> 8);
			pixels[i * 4 + 3] = 255;
		}

		return Texture.Create( level.Resolution, level.Resolution, ImageFormat.RGBA8888 ).WithData( pixels ).WithMips( 1 ).WithStaticUsage().Finish();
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
}
