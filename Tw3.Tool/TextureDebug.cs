using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using Tw3.Archive;

/// <summary>Debug helpers: sweep the texture cache and dump a texture to PNG (BC1/BC3 only).</summary>
static class TextureDebug
{
	public static int Sweep( string cachePath )
	{
		using var cache = TextureCache.Open( cachePath );
		Console.WriteLine( $"texture.cache v{cache.Version}: {cache.Entries.Count} textures" );

		var formats = cache.Entries.GroupBy( e => $"{e.FormatByte:X2}/{e.Type2:X2}" )
			.OrderByDescending( g => g.Count() );
		foreach ( var g in formats )
			Console.WriteLine( $"  format/type2 {g.Key}: {g.Count()}" );

		var watch = Stopwatch.StartNew();
		long ok = 0, bad = 0;
		foreach ( var e in cache.Entries )
		{
			try
			{
				cache.ReadPixels( e );
				ok++;
			}
			catch ( Exception ex )
			{
				if ( ++bad <= 10 )
					Console.WriteLine( $"  FAIL {e.Name}: {ex.Message}" );
			}

			if ( (ok + bad) % 5000 == 0 )
				Console.WriteLine( $"  ... {ok + bad} [{watch.Elapsed:mm\\:ss}]" );
		}

		Console.WriteLine( $"inflated ok {ok}, failed {bad}" );
		return bad == 0 ? 0 : 1;
	}

	/// <summary>Writes contact sheets (six mip-0 faces in a row) of an RGBA8 cube under the slice-major and mip-major layouts.</summary>
	public static int CubeSheets( string cachePath, string needle, string outPrefix )
	{
		using var cache = TextureCache.Open( cachePath );
		var e = cache.Entries.First( x => x.FormatByte == 0xFD && x.SliceCount == 6 && x.Name.Contains( needle, StringComparison.OrdinalIgnoreCase ) );
		var data = cache.ReadPixels( e );
		Console.WriteLine( $"{e.Name} {e.Width}x{e.Height} mips={e.MipCount}" );

		var chain = TextureLayout.ChainSize( e );
		var mip0 = e.Width * e.Height * 4;

		foreach ( var (label, offsetOf) in new (string, Func<int, int>)[] { ("slicemajor", s => s * chain), ("mipmajor", s => s * mip0) } )
		{
			var w = e.Width;
			var sheet = new byte[w * 6 * w * 4];
			for ( var s = 0; s < 6; s++ )
			for ( var y = 0; y < w; y++ )
				Buffer.BlockCopy( data, offsetOf( s ) + y * w * 4, sheet, (y * w * 6 + s * w) * 4, w * 4 );

			File.WriteAllBytes( $"{outPrefix}_{label}.png", EncodePng( sheet, w * 6, w ) );
		}
		return 0;
	}

	/// <summary>For every RGBA8 cube map, scores four possible data layouts by how stable each face's mean colour is across mips.</summary>
	public static int CubeLayouts( string cachePath )
	{
		using var cache = TextureCache.Open( cachePath );
		var names = new[] { "slice-major, big mip first", "mip-major, big mip first", "slice-major, small mip first", "mip-major, small mip first" };
		var totals = new double[4];
		var cubes = cache.Entries.Where( e => e.FormatByte == 0xFD && e.SliceCount == 6 && Path.GetExtension( e.Name ) is ".w2cube" ).ToList();

		foreach ( var e in cubes )
		{
			var data = cache.ReadPixels( e );
			var sizes = new int[e.MipCount];
			var dims = new (int w, int h)[e.MipCount];
			int w = e.Width, h = e.Height;
			for ( var m = 0; m < e.MipCount; m++ ) { dims[m] = (w, h); sizes[m] = w * h * 4; w = Math.Max( 1, w / 2 ); h = Math.Max( 1, h / 2 ); }
			var chain = sizes.Sum();

			// Offset of (slice, mip) under each hypothesis.
			int Offset( int hyp, int slice, int mip )
			{
				var order = Enumerable.Range( 0, e.MipCount ).ToList();
				if ( hyp >= 2 ) order.Reverse();
				if ( hyp is 0 or 2 )
				{
					var at = slice * chain;
					foreach ( var k in order ) { if ( k == mip ) return at; at += sizes[k]; }
				}
				else
				{
					var at = 0;
					foreach ( var k in order ) { if ( k == mip ) return at + slice * sizes[k]; at += 6 * sizes[k]; }
				}
				return -1;
			}

			for ( var hyp = 0; hyp < 4; hyp++ )
			{
				double worst = 0;
				for ( var s = 0; s < 6; s++ )
				{
					double[] mean0 = new double[3];
					for ( var m = 0; m < e.MipCount; m++ )
					{
						var at = Offset( hyp, s, m );
						double r = 0, g = 0, b = 0;
						var n = dims[m].w * dims[m].h;
						for ( var p = 0; p < n; p++ ) { r += data[at + p * 4]; g += data[at + p * 4 + 1]; b += data[at + p * 4 + 2]; }
						var mean = new[] { r / n, g / n, b / n };
						if ( m == 0 ) mean0 = mean;
						else worst = Math.Max( worst, new[] { Math.Abs( mean[0] - mean0[0] ), Math.Abs( mean[1] - mean0[1] ), Math.Abs( mean[2] - mean0[2] ) }.Max() );
					}
				}
				totals[hyp] += worst;
				if ( hyp == 1 ) Console.WriteLine( $"  mip-major/big-first drift {worst,6:0.0}  {e.Width}x{e.Height} mips={e.MipCount}  {e.Name}" );
			}
		}

		Console.WriteLine( $"{cubes.Count} RGBA8 cube maps; average worst mean-colour drift across mips (0-255):" );
		for ( var i = 0; i < 4; i++ ) Console.WriteLine( $"  {names[i],-30} {totals[i] / Math.Max( 1, cubes.Count ):0.0}" );
		return 0;
	}

	/// <summary>Per-face mean of a format-0x10 texture decoded as half floats, scaled to 0-255 (what an R16F to RGBA8 readback should show).</summary>
	public static int HalfMeans( string cachePath, string hashHex )
	{
		using var cache = TextureCache.Open( cachePath );
		var hash = Convert.ToUInt32( hashHex, 16 );
		var e = cache.Entries.First( x => x.FormatByte == 0x10 && x.Hash == hash );
		var d = cache.ReadPixels( e );
		var face = e.Width * e.Height;
		Console.WriteLine( $"{e.Name} hash={hash:X8} {e.Width}x{e.Height}" );
		for ( var s = 0; s < 6; s++ )
		{
			double sum = 0;
			for ( var i = 0; i < face; i++ )
				sum += (double)BitConverter.UInt16BitsToHalf( (ushort)(d[(s * face + i) * 2] | (d[(s * face + i) * 2 + 1] << 8)) ) * 255;
			ushort Raw( int i ) => (ushort)(d[(s * face + i) * 2] | (d[(s * face + i) * 2 + 1] << 8));
			Console.WriteLine( $"face {s}: R mean {sum / face:0.0}, first raw {Raw( 0 ):X4} {Raw( 1 ):X4} {Raw( 2 ):X4}, mid raw {Raw( face / 2 ):X4}" );
		}
		return 0;
	}

	/// <summary>Prints each cube face's mean RGB at every mip from the cache data, read mip-major (the verified cube layout).</summary>
	public static int CubeMeans( string cachePath, string needle )
	{
		using var cache = TextureCache.Open( cachePath );
		var e = cache.Entries.First( x => x.FormatByte == 0xFD && x.SliceCount == 6 && x.Name.Contains( needle, StringComparison.OrdinalIgnoreCase ) );
		var data = cache.ReadPixels( e );
		Console.WriteLine( $"{e.Name} {e.Width}x{e.Height} mips={e.MipCount}" );

		for ( var s = 0; s < 6; s++ )
		{
			var parts = new List<string>();
			int w = e.Width, h = e.Height, mipStart = 0;
			for ( var m = 0; m < e.MipCount; m++ )
			{
				var size = w * h * 4;
				var at = mipStart + s * size;
				double r = 0, g = 0, b = 0;
				for ( var p = 0; p < w * h; p++ ) { r += data[at + p * 4]; g += data[at + p * 4 + 1]; b += data[at + p * 4 + 2]; }
				parts.Add( $"{r / (w * h):0}/{g / (w * h):0}/{b / (w * h):0}" );
				mipStart += 6 * size;
				w = Math.Max( 1, w / 2 );
				h = Math.Max( 1, h / 2 );
			}
			Console.WriteLine( $"face {s}: {string.Join( "  ", parts )}" );
		}
		return 0;
	}

	/// <summary>Prints each slice's mean RGB at every mip, straight from the cache data (RGBA8 textures only).</summary>
	public static int Means( string cachePath, string needle )
	{
		using var cache = TextureCache.Open( cachePath );
		var e = cache.Entries.First( x => x.Name.Contains( needle, StringComparison.OrdinalIgnoreCase ) );
		var data = cache.ReadPixels( e );
		Console.WriteLine( $"{e.Name} {e.Width}x{e.Height} mips={e.MipCount} slices={e.SliceCount} fmt={e.FormatByte:X2}" );

		var chain = TextureLayout.ChainSize( e );
		for ( var s = 0; s < Math.Min( (int)e.SliceCount, 6 ); s++ )
		{
			var at = s * chain;
			int w = e.Width, h = e.Height;
			var line = new List<string>();
			for ( var m = 0; m < e.MipCount; m++ )
			{
				var size = TextureLayout.MipSize( e.FormatByte, w, h );
				double r = 0, g = 0, b = 0;
				for ( var p = 0; p < w * h; p++ ) { r += data[at + p * 4]; g += data[at + p * 4 + 1]; b += data[at + p * 4 + 2]; }
				line.Add( $"{r / (w * h):0}/{g / (w * h):0}/{b / (w * h):0}" );
				at += size;
				w = Math.Max( 1, w / 2 );
				h = Math.Max( 1, h / 2 );
			}
			Console.WriteLine( $"  slice {s}: {string.Join( "  ", line )}" );
		}
		return 0;
	}

	/// <summary>Lists cache textures whose name ends with <paramref name="ext"/>, with format, size and mips.</summary>
	public static int List( string cachePath, string ext )
	{
		using var cache = TextureCache.Open( cachePath );
		foreach ( var e in cache.Entries.Where( x => x.Name.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ) )
			Console.WriteLine( $"{e.FormatByte:X2} {e.Width}x{e.Height} mips={e.MipCount} slices={e.SliceCount} cube={e.IsCube} hash={e.Hash:X8}  {e.Name}" );
		return 0;
	}

	/// <summary>
	/// Scores how smooth the 0x10 textures look under several readings of their 2 bytes per pixel. Smoothness is the mean
	/// absolute difference between horizontally adjacent pixels divided by the standard deviation (about 1.1 for noise, near 0 for smooth images).
	/// </summary>
	public static int Probe10Stats( string cachePath )
	{
		using var cache = TextureCache.Open( cachePath );
		var names = new[] { "byte0 alone", "byte1 alone", "u16 little-endian", "u16 big-endian", "RGB565 red", "RGB565 green", "RGB565 blue" };
		var sums = new double[names.Length];
		var count = 0;

		foreach ( var e in cache.Entries.Where( x => x.FormatByte == 0x10 ).Take( 200 ) )
		{
			var d = cache.ReadPixels( e );
			int w = e.Width, h = e.Height;
			var views = new Func<int, double>[]
			{
				i => d[i * 2],
				i => d[i * 2 + 1],
				i => d[i * 2] | (d[i * 2 + 1] << 8),
				i => (d[i * 2] << 8) | d[i * 2 + 1],
				i => ((d[i * 2] | (d[i * 2 + 1] << 8)) >> 11) & 31,
				i => ((d[i * 2] | (d[i * 2 + 1] << 8)) >> 5) & 63,
				i => (d[i * 2] | (d[i * 2 + 1] << 8)) & 31,
			};

			// Face 0 only.
			for ( var v = 0; v < views.Length; v++ )
			{
				double mean = 0, sq = 0, grad = 0;
				var n = w * h;
				for ( var i = 0; i < n; i++ ) { var x = views[v]( i ); mean += x; sq += x * x; }
				mean /= n;
				var sd = Math.Sqrt( Math.Max( 1e-9, sq / n - mean * mean ) );
				for ( var y = 0; y < h; y++ )
				for ( var x = 1; x < w; x++ )
					grad += Math.Abs( views[v]( y * w + x ) - views[v]( y * w + x - 1 ) );
				sums[v] += sd < 0.5 ? 0 : grad / (h * (w - 1)) / sd;
			}
			count++;
		}

		Console.WriteLine( $"{count} textures; mean smoothness score (lower = smoother; noise is about 1.1):" );
		for ( var v = 0; v < names.Length; v++ ) Console.WriteLine( $"  {names[v],-20} {sums[v] / count:0.000}" );

		// One 16-bit number or two 8-bit channels? If one number, a +1 step in the high byte between neighbours
		// forces the low byte to wrap (a large negative step), and a -1 step forces a large positive one.
		double upSum = 0, downSum = 0, flatSum = 0;
		long up = 0, down = 0, flat = 0;
		foreach ( var e in cache.Entries.Where( x => x.FormatByte == 0x10 ).Take( 200 ) )
		{
			var d = cache.ReadPixels( e );
			for ( var y = 0; y < e.Height; y++ )
			for ( var x = 1; x < e.Width; x++ )
			{
				var i = y * e.Width + x;
				int dHigh = d[i * 2 + 1] - d[(i - 1) * 2 + 1];
				int dLow = d[i * 2] - d[(i - 1) * 2];
				if ( dHigh == 1 ) { upSum += dLow; up++; }
				else if ( dHigh == -1 ) { downSum += dLow; down++; }
				else if ( dHigh == 0 ) { flatSum += dLow; flat++; }
			}
		}

		Console.WriteLine( $"\nmean low-byte step when the high byte steps +1: {upSum / Math.Max( 1, up ):0.0} (n={up}), -1: {downSum / Math.Max( 1, down ):0.0} (n={down}), 0: {flatSum / Math.Max( 1, flat ):0.0} (n={flat})" );
		Console.WriteLine( "  one 16-bit number predicts about -128 / +128 / 0; two independent channels predict about 0 / 0 / 0" );

		// Integer or half float? Look at the raw values and at them decoded as halves.
		var raw = new List<int>();
		foreach ( var e in cache.Entries.Where( x => x.FormatByte == 0x10 ).Take( 200 ) )
		{
			var d = cache.ReadPixels( e );
			for ( var i = 0; i < e.Width * e.Height; i += 7 ) raw.Add( d[i * 2] | (d[i * 2 + 1] << 8) );
		}

		var halves = raw.Select( v => (double)BitConverter.UInt16BitsToHalf( (ushort)v ) ).ToList();
		var finite = halves.Where( double.IsFinite ).ToList();
		Console.WriteLine( $"\n{raw.Count} sampled values. As u16: min {raw.Min()} max {raw.Max()} mean {raw.Average():0}; mean/max of 65535 = {raw.Average() / 65535:0.00}/{raw.Max() / 65535.0:0.00}" );
		Console.WriteLine( $"  as half floats: finite {100.0 * finite.Count / halves.Count:0.0}%, min {finite.Min():0.####}, max {finite.Max():0.####}, mean {finite.Average():0.####}" );
		var buckets = raw.GroupBy( v => v >> 12 ).OrderBy( g => g.Key ).Select( g => $"{g.Key:X}:{100.0 * g.Count() / raw.Count:0}%" );
		Console.WriteLine( $"  top-nibble histogram: {string.Join( " ", buckets )}" );
		return 0;
	}

	/// <summary>Dumps one face of the first 0x10-format texture as RGB565, gray16 and RG8, to work out what it is.</summary>
	public static int Probe10( string cachePath, string outPrefix )
	{
		using var cache = TextureCache.Open( cachePath );
		var e = cache.Entries.First( x => x.FormatByte == 0x10 );
		var data = cache.ReadPixels( e );
		int w = e.Width, h = e.Height, face = w * h * 2;
		Console.WriteLine( $"{e.Name} {w}x{h} slices={e.SliceCount} bytes={data.Length}" );

		for ( var s = 0; s < 2; s++ )
		{
			var o = s * face;
			var rgb565 = new byte[w * h * 4];
			var gray = new byte[w * h * 4];
			var rg = new byte[w * h * 4];
			for ( var i = 0; i < w * h; i++ )
			{
				int v = data[o + i * 2] | (data[o + i * 2 + 1] << 8);
				rgb565[i * 4] = (byte)(((v >> 11) & 31) * 255 / 31);
				rgb565[i * 4 + 1] = (byte)(((v >> 5) & 63) * 255 / 63);
				rgb565[i * 4 + 2] = (byte)((v & 31) * 255 / 31);
				rgb565[i * 4 + 3] = 255;
				gray[i * 4] = gray[i * 4 + 1] = gray[i * 4 + 2] = (byte)(v >> 8);
				gray[i * 4 + 3] = 255;
				rg[i * 4] = data[o + i * 2];
				rg[i * 4 + 1] = data[o + i * 2 + 1];
				rg[i * 4 + 2] = 0;
				rg[i * 4 + 3] = 255;
			}
			File.WriteAllBytes( $"{outPrefix}_s{s}_565.png", EncodePng( rgb565, w, h ) );
			File.WriteAllBytes( $"{outPrefix}_s{s}_gray.png", EncodePng( gray, w, h ) );
			File.WriteAllBytes( $"{outPrefix}_s{s}_rg8.png", EncodePng( rg, w, h ) );
		}
		return 0;
	}

	/// <summary>Dumps mip 0 of one slice of a multi-slice BC1/BC3 texture, assuming each slice holds a full mip chain.</summary>
	public static int DumpSlice( string cachePath, string needle, int slice, string outPath )
	{
		using var cache = TextureCache.Open( cachePath );
		var e = cache.Entries.First( x => x.Name.Contains( needle, StringComparison.OrdinalIgnoreCase ) && x.SliceCount > 1 );
		var data = cache.ReadPixels( e );
		var perSlice = data.Length / e.SliceCount;
		Console.WriteLine( $"{e.Name} {e.Width}x{e.Height} mips={e.MipCount} slices={e.SliceCount} fmt={e.Format} perSlice={perSlice}" );

		var span = data.AsSpan( slice * perSlice, perSlice ).ToArray();
		var rgba = e.Format == TextureFormat.Bc3 ? DecodeBc( span, e.Width, e.Height, true ) : DecodeBc( span, e.Width, e.Height, false );
		File.WriteAllBytes( outPath, EncodePng( rgba, e.Width, e.Height ) );
		return 0;
	}

	public static int DumpPng( string cachePath, string needle, string outPath )
	{
		using var cache = TextureCache.Open( cachePath );
		// "fmt:FD" or "fmt:FD:3" picks the first (or Nth) texture with that format byte, single-slice only.
		var entry = needle.StartsWith( "fmt:" )
			? cache.Entries.Where( e => e.FormatByte == Convert.ToByte( needle.Split( ':' )[1], 16 ) && e.SliceCount == 1 && !e.IsCube )
				.Skip( needle.Split( ':' ).Length > 2 ? int.Parse( needle.Split( ':' )[2] ) : 0 ).FirstOrDefault()
			: cache.Entries.FirstOrDefault( e => e.Name.Contains( needle, StringComparison.OrdinalIgnoreCase ) );
		if ( entry is null )
		{
			Console.Error.WriteLine( $"no texture matching '{needle}'" );
			return 2;
		}

		Console.WriteLine( $"{entry.Name}  {entry.Width}x{entry.Height} mips={entry.MipCount} slices={entry.SliceCount} fmt={entry.Format} cube={entry.IsCube}" );
		var data = cache.ReadPixels( entry );

		int w = entry.Width, h = entry.Height;
		var rgba = entry.Format switch
		{
			TextureFormat.Bc1 => DecodeBc( data, w, h, alpha: false ),
			TextureFormat.Bc3 => DecodeBc( data, w, h, alpha: true ),
			TextureFormat.Rgba8 or TextureFormat.Rgba8Alt => data.AsSpan( 0, w * h * 4 ).ToArray(),
			_ => null,
		};

		if ( rgba is null )
		{
			Console.Error.WriteLine( $"debug decoder doesn't support {entry.Format}" );
			return 2;
		}

		File.WriteAllBytes( outPath, EncodePng( rgba, w, h ) );
		Console.WriteLine( $"wrote {outPath}" );
		return 0;
	}

	static byte[] DecodeBc( byte[] data, int width, int height, bool alpha )
	{
		var rgba = new byte[width * height * 4];
		var blockSize = alpha ? 16 : 8;
		var bx = (width + 3) / 4;
		var by = (height + 3) / 4;
		Span<byte> colors = stackalloc byte[16];
		Span<byte> alphas = stackalloc byte[8];

		for ( var y = 0; y < by; y++ )
		for ( var x = 0; x < bx; x++ )
		{
			var block = data.AsSpan( (y * bx + x) * blockSize, blockSize );
			var c = alpha ? block[8..] : block;

			int c0 = BinaryPrimitives.ReadUInt16LittleEndian( c ), c1 = BinaryPrimitives.ReadUInt16LittleEndian( c[2..] );
			Expand565( c0, colors[..4] );
			Expand565( c1, colors[4..8] );
			for ( var i = 0; i < 3; i++ )
			{
				if ( c0 > c1 || alpha )
				{
					colors[8 + i] = (byte)((2 * colors[i] + colors[4 + i]) / 3);
					colors[12 + i] = (byte)((colors[i] + 2 * colors[4 + i]) / 3);
				}
				else
				{
					colors[8 + i] = (byte)((colors[i] + colors[4 + i]) / 2);
					colors[12 + i] = 0;
				}
			}
			colors[11] = 255;
			colors[15] = (!alpha && c0 <= c1) ? (byte)0 : (byte)255;

			if ( alpha )
			{
				alphas[0] = block[0];
				alphas[1] = block[1];
				if ( alphas[0] > alphas[1] )
					for ( var i = 1; i < 7; i++ ) alphas[1 + i] = (byte)(((7 - i) * alphas[0] + i * alphas[1]) / 7);
				else
				{
					for ( var i = 1; i < 5; i++ ) alphas[1 + i] = (byte)(((5 - i) * alphas[0] + i * alphas[1]) / 5);
					alphas[6] = 0;
					alphas[7] = 255;
				}
			}

			var bits = BinaryPrimitives.ReadUInt32LittleEndian( c[4..] );
			ulong abits = alpha ? BinaryPrimitives.ReadUInt64LittleEndian( block ) >> 16 : 0;

			for ( var py = 0; py < 4; py++ )
			for ( var px = 0; px < 4; px++ )
			{
				var sx = x * 4 + px;
				var sy = y * 4 + py;
				if ( sx >= width || sy >= height ) continue;

				var idx = (int)((bits >> (2 * (py * 4 + px))) & 3);
				var o = (sy * width + sx) * 4;
				rgba[o] = colors[idx * 4];
				rgba[o + 1] = colors[idx * 4 + 1];
				rgba[o + 2] = colors[idx * 4 + 2];
				rgba[o + 3] = alpha ? alphas[(int)((abits >> (3 * (py * 4 + px))) & 7)] : colors[idx * 4 + 3];
			}
		}

		return rgba;
	}

	static void Expand565( int c, Span<byte> rgba )
	{
		rgba[0] = (byte)(((c >> 11) & 31) * 255 / 31);
		rgba[1] = (byte)(((c >> 5) & 63) * 255 / 63);
		rgba[2] = (byte)((c & 31) * 255 / 31);
		rgba[3] = 255;
	}

	internal static byte[] EncodePng( byte[] rgba, int width, int height )
	{
		var raw = new byte[(width * 4 + 1) * height];
		for ( var y = 0; y < height; y++ )
			Buffer.BlockCopy( rgba, y * width * 4, raw, y * (width * 4 + 1) + 1, width * 4 );

		using var idat = new MemoryStream();
		using ( var z = new ZLibStream( idat, CompressionLevel.Fastest, leaveOpen: true ) )
			z.Write( raw );

		using var png = new MemoryStream();
		png.Write( [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A] );

		Span<byte> ihdr = stackalloc byte[13];
		BinaryPrimitives.WriteUInt32BigEndian( ihdr, (uint)width );
		BinaryPrimitives.WriteUInt32BigEndian( ihdr[4..], (uint)height );
		ihdr[8] = 8; // bit depth
		ihdr[9] = 6; // RGBA

		Chunk( png, "IHDR"u8, ihdr );
		Chunk( png, "IDAT"u8, idat.ToArray() );
		Chunk( png, "IEND"u8, [] );
		return png.ToArray();
	}

	static void Chunk( Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data )
	{
		Span<byte> n = stackalloc byte[4];
		BinaryPrimitives.WriteUInt32BigEndian( n, (uint)data.Length );
		s.Write( n );
		s.Write( type );
		s.Write( data );

		var crcInput = new byte[4 + data.Length];
		type.CopyTo( crcInput );
		data.CopyTo( crcInput.AsSpan( 4 ) );
		BinaryPrimitives.WriteUInt32BigEndian( n, Crc32.Compute( crcInput ) );
		s.Write( n );
	}
}
