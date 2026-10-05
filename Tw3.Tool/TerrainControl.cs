using Tw3.Archive;
using Tw3.Formats;

/// <summary>Checks the bit layout of terrain control maps against the colour map and the world's ground texture array.</summary>
static class TerrainControl
{
	const string Content0 = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0";

	// Tw3.Tool terrain-control <array path> <tile path>...: for each tile, histograms of the three bit fields (0-4, 5-9, 10-15) of the level-0 control map and, for each value of the low field,
	// the mean colour-map colour of the pixels carrying it next to the mean colour of that slice of the ground texture array (slice = value and value - 1 are both shown).
	public static int Run( string arrayPath, string[] tiles )
	{
		using var index = BundleIndex.Open( Path.Combine( Content0, "bundles" ) );
		using var cache = TextureCache.Open( Path.Combine( Content0, "texture.cache" ) );
		var entry = cache.ByPath[BundleIndex.NormalizePath( arrayPath )];
		Console.WriteLine( $"{arrayPath}: {entry.Width}x{entry.Height}, {entry.SliceCount} slices, format {entry.FormatByte:X2}" );
		var slices = TextureLayout.ArrayMip0( entry, cache.ReadPixels( entry ) );
		var sliceBytes = slices.Length / entry.SliceCount;
		var means = new (double R, double G, double B)[entry.SliceCount];
		for ( var s = 0; s < entry.SliceCount; s++ )
		{
			var rgba = BcDecoder.Decode( BcDecoder.Kind.Bc1, entry.Width, entry.Height, slices.AsSpan( s * sliceBytes, sliceBytes ) );
			double r = 0, g = 0, b = 0;
			var n = rgba.Length / 4;
			for ( var i = 0; i < n; i += 7 ) { r += rgba[i * 4]; g += rgba[i * 4 + 1]; b += rgba[i * 4 + 2]; }
			var m = (n + 6) / 7;
			means[s] = (r / m, g / m, b / m);
		}

		var low = new long[32];
		var mid = new long[32];
		var high = new long[64];
		var colour = new (double R, double G, double B, long N)[32];
		foreach ( var tilePath in tiles )
		{
			var path = BundleIndex.NormalizePath( tilePath );
			var tile = W2Terrain.Parse( index.Read( path ) );
			var level = tile.Levels.First( l => l.ColorBuffer >= 0 );
			var control = W2Terrain.ReadU16Map( index.Read( tile.BufferPath( path, level.ControlBuffer ) ), level.Resolution );
			var rgba = BcDecoder.Decode( BcDecoder.Kind.Bc1, level.Resolution, level.Resolution, index.Read( tile.BufferPath( path, level.ColorBuffer ) ) );
			for ( var i = 0; i < control.Length; i++ )
			{
				int c = control[i], a = c & 31;
				low[a]++; mid[(c >> 5) & 31]++; high[c >> 10]++;
				var t = colour[a];
				colour[a] = (t.R + rgba[i * 4], t.G + rgba[i * 4 + 1], t.B + rgba[i * 4 + 2], t.N + 1);
			}
		}

		if ( Environment.GetEnvironmentVariable( "TW3_PATCH" ) is { } patch )
		{
			// TW3_PATCH=x,y: a 12 x 8 window of the first tile's control map as base/overlay/top fields.
			var xy = patch.Split( ',' ).Select( int.Parse ).ToArray();
			var path = BundleIndex.NormalizePath( tiles[0] );
			var tile = W2Terrain.Parse( index.Read( path ) );
			var level = tile.Levels[0];
			var control = W2Terrain.ReadU16Map( index.Read( tile.BufferPath( path, level.ControlBuffer ) ), level.Resolution );
			for ( var y = xy[1]; y < xy[1] + 8; y++ )
				Console.WriteLine( string.Join( " ", Enumerable.Range( xy[0], 12 ).Select( x => { int c = control[y * level.Resolution + x]; return $"{c & 31:00}/{(c >> 5) & 31:00}/{c >> 10:00}"; } ) ) );
		}

		// Is the top field a blend weight? It should only vary where base and overlay differ, and vary smoothly.
		{
			var same = new long[64];
			var diff = new long[64];
			double dC = 0, dA = 0, dB = 0;
			long pairs = 0;
			foreach ( var tilePath in tiles )
			{
				var path = BundleIndex.NormalizePath( tilePath );
				var tile = W2Terrain.Parse( index.Read( path ) );
				var level = tile.Levels[0];
				var control = W2Terrain.ReadU16Map( index.Read( tile.BufferPath( path, level.ControlBuffer ) ), level.Resolution );
				var r = level.Resolution;
				for ( var y = 0; y < r; y++ )
				{
					for ( var x = 0; x < r; x++ )
					{
						int c = control[y * r + x];
						if ( (c & 31) == ((c >> 5) & 31) ) same[c >> 10]++; else diff[c >> 10]++;
						if ( x + 1 < r )
						{
							int n = control[y * r + x + 1];
							dC += Math.Abs( (c >> 10) - (n >> 10) ); dA += (c & 31) != (n & 31) ? 1 : 0; dB += ((c >> 5) & 31) != ((n >> 5) & 31) ? 1 : 0; pairs++;
						}
					}
				}
			}

			Console.WriteLine( "top field where base == overlay: " + string.Join( " ", same.Select( ( n, i ) => n > 0 ? $"{i}:{n}" : null ).Where( s => s is not null ) ) );
			Console.WriteLine( "top field where base != overlay: " + string.Join( " ", diff.Select( ( n, i ) => n > 0 ? $"{i}:{n}" : null ).Where( s => s is not null ) ) );
			Console.WriteLine( $"horizontal neighbours: mean |top field difference| {dC / pairs:F3}, base changes {dA / pairs:P2}, overlay changes {dB / pairs:P2}" );
		}

		Console.WriteLine( "bits 0-4  : " + string.Join( " ", low.Select( ( n, i ) => n > 0 ? $"{i}:{n}" : null ).Where( s => s is not null ) ) );
		Console.WriteLine( "bits 5-9  : " + string.Join( " ", mid.Select( ( n, i ) => n > 0 ? $"{i}:{n}" : null ).Where( s => s is not null ) ) );
		Console.WriteLine( "bits 10-15: " + string.Join( " ", high.Select( ( n, i ) => n > 0 ? $"{i}:{n}" : null ).Where( s => s is not null ) ) );
		Console.WriteLine( "value  pixels   colour map mean (R G B)     slice[value] mean          slice[value-1] mean" );
		for ( var a = 0; a < 32; a++ )
		{
			if ( colour[a].N == 0 ) continue;
			var c = colour[a];
			string S( int s ) => s >= 0 && s < means.Length ? $"{means[s].R,4:F0} {means[s].G,4:F0} {means[s].B,4:F0}" : "     -     ";
			Console.WriteLine( $"{a,5} {c.N,8}   {c.R / c.N,4:F0} {c.G / c.N,4:F0} {c.B / c.N,4:F0}          {S( a )}         {S( a - 1 )}" );
		}

		return 0;
	}
}

static class ArrayLayout
{
	// Tw3.Tool array-layout <array path> [slices to test]: decides whether a texture array's mips are stored slice-major (each slice's whole chain) or mip-major (all slices of mip 0, then mip 1, ...)
	// by comparing the mean colour of mip 1 read at the offset each layout implies with the mean colour of the slice's own mip 0 (a real mip 1 is a 2x downsample, so the means agree).
	public static int Run( string arrayPath, int count )
	{
		using var cache = TextureCache.Open( Path.Combine( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0", "texture.cache" ) );
		var entry = cache.ByPath[BundleIndex.NormalizePath( arrayPath )];
		var pixels = cache.ReadPixels( entry );
		int w = entry.Width, h = entry.Height, n = entry.SliceCount;
		var mip0 = TextureLayout.MipSize( entry.FormatByte, w, h );
		var mip1 = TextureLayout.MipSize( entry.FormatByte, w / 2, h / 2 );
		var chain = TextureLayout.ChainSize( entry );
		Console.WriteLine( $"{arrayPath}: {w}x{h}, {n} slices, {entry.MipCount} mips, format {entry.FormatByte:X2}, {pixels.Length} bytes, chain {chain}, mip0 {mip0}, mip1 {mip1}" );

		(double R, double G, double B) Mean( int offset, int width, int height )
		{
			var rgba = BcDecoder.Decode( BcDecoder.Kind.Bc1, width, height, pixels.AsSpan( offset, TextureLayout.MipSize( entry.FormatByte, width, height ) ) );
			double r = 0, g = 0, b = 0;
			var pixelCount = rgba.Length / 4;
			for ( var i = 0; i < pixelCount; i++ ) { r += rgba[i * 4]; g += rgba[i * 4 + 1]; b += rgba[i * 4 + 2]; }
			return (r / pixelCount, g / pixelCount, b / pixelCount);
		}

		if ( Environment.GetEnvironmentVariable( "TW3_SCAN" ) is { } scan )
		{
			// Where does a 1024 x 1024 block with the mean colour of slice s's mip 0 sit? (offsets in units of the mip 1 size)
			var s = int.Parse( scan );
			var target = Mean( s * chain, w, h );
			if ( Environment.GetEnvironmentVariable( "TW3_MIP0" ) == "1" ) target = Mean( s * mip0, w, h );
			Console.WriteLine( $"slice {s} mip0 mean {target.R:F1} {target.G:F1} {target.B:F1}" );
			for ( var k = 0; (long)(k + 1) * mip1 <= pixels.Length; k++ )
			{
				var m = Mean( k * mip1, w / 2, h / 2 );
				if ( Math.Abs( m.R - target.R ) < 2 && Math.Abs( m.G - target.G ) < 2 && Math.Abs( m.B - target.B ) < 2 )
					Console.WriteLine( $"  unit {k} (byte {(long)k * mip1}): {m.R:F1} {m.G:F1} {m.B:F1}" );
			}

			return 0;
		}

		for ( var s = 0; s < Math.Min( count, n ); s++ )
		{
			var a0 = Mean( s * chain, w, h );
			var slicemajor = Mean( s * chain + mip0, w / 2, h / 2 );
			var mipmajor = Mean( n * mip0 + s * mip1, w / 2, h / 2 );
			Console.WriteLine( $"slice {s,2}: mip0 mean {a0.R,5:F1} {a0.G,5:F1} {a0.B,5:F1} | slice-major mip1 {slicemajor.R,5:F1} {slicemajor.G,5:F1} {slicemajor.B,5:F1} | mip-major mip1 {mipmajor.R,5:F1} {mipmajor.G,5:F1} {mipmajor.B,5:F1}" );
		}

		return 0;
	}
}
