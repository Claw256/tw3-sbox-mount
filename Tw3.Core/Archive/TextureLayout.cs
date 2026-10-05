namespace Tw3.Archive;

public enum TextureKind
{
	Unsupported,
	Texture2D,
	Cube,
	Array,
}

/// <summary>
/// Turns a texture.cache entry's raw pixel data (<see cref="TextureCache.ReadPixels"/>) into the byte order the
/// engine's texture builders want.
///
/// Cache layout, mip 0 first in every case: arrays are slice-major (each slice holds its own full mip chain, slices one after
/// another); cube maps are mip-major (all six faces of mip 0, then all six of mip 1, ...). Both were checked against real files.
/// Engine layout, measured in the live editor (build 26.09.29):
///   2D    - whole-chain reversed, smallest mip first (what TextureLoader.FromDds does)
///   cube  - mip-major, smallest mip first, the six faces in order inside each mip
///   array - this build shrinks the slice count per mip (like a volume), so we upload mip 0 of every slice only
/// </summary>
public static class TextureLayout
{
	/// <summary>
	/// The format byte of the 778 environment-probe textures: one 16-bit half float per pixel, values in 0..1. Established from the
	/// data: the low byte wraps whenever the high byte steps by one, and every value decodes to a finite half with a maximum of exactly 1.0.
	/// </summary>
	public const byte R16FFormatByte = 0x10;

	public const byte Rgba8FormatByte = 0xFD;

	// Synthetic format bytes (not in texture.cache) for uncompressed inline .xbm data.
	public const byte Gray8FormatByte = 0xF0; // 1 byte per pixel
	public const byte Rgba16FFormatByte = 0xF8; // 8 bytes per pixel, half floats
	public const byte Rgba32FFormatByte = 0xF9; // 16 bytes per pixel, floats

	public static TextureKind Classify( TextureCacheEntry e )
	{
		if ( !IsKnownFormat( e.FormatByte ) )
			return TextureKind.Unsupported;

		if ( e.SliceCount <= 1 && !e.IsCube )
			return TextureKind.Texture2D;

		// Probe cubemaps come through as six plain slices keyed by their level layer (.w2l) name.
		if ( e.IsCube || (e.SliceCount == 6 && e.Name.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase )) )
			return e.SliceCount == 6 ? TextureKind.Cube : TextureKind.Unsupported;

		return TextureKind.Array;
	}

	static bool IsKnownFormat( byte f ) =>
		f is 0x00 or 0xFD or 0x07 or 0x08 or 0x0A or 0x0D or 0x0E or 0x0F or R16FFormatByte;

	/// <summary>Bytes in one mip level.</summary>
	public static int MipSize( byte formatByte, int width, int height )
	{
		var blocks = ((width + 3) / 4) * ((height + 3) / 4);
		return formatByte switch
		{
			0x07 or 0x0E => blocks * 8,
			0x08 or 0x0A or 0x0D or 0x0F => blocks * 16,
			R16FFormatByte => width * height * 2,
			Gray8FormatByte => width * height,
			Rgba16FFormatByte => width * height * 8,
			Rgba32FFormatByte => width * height * 16,
			_ => width * height * 4,
		};
	}

	/// <summary>Bytes in one slice's full mip chain.</summary>
	public static int ChainSize( TextureCacheEntry e )
	{
		var size = 0;
		int w = e.Width, h = e.Height;
		for ( var i = 0; i < e.MipCount; i++ )
		{
			size += MipSize( e.FormatByte, w, h );
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
		}
		return size;
	}

	/// <summary>
	/// Cube data in engine order: for each mip from smallest to largest, face 0 to 5.
	/// The cache stores cubes mip-major (all six faces of mip 0, then all six of mip 1, ...), unlike arrays which are
	/// slice-major; found by rendering real cube maps under both layouts.
	/// </summary>
	public static byte[] ToEngineCube( TextureCacheEntry e, byte[] pixels )
	{
		var chain = ChainSize( e );
		if ( e.SliceCount != 6 || pixels.Length != chain * 6 )
			throw new InvalidDataException( $"{e.Name}: {pixels.Length} bytes isn't 6 x {chain}" );

		// Where each mip's six faces start in the cache data, and how big one face is.
		var starts = new int[e.MipCount];
		var sizes = new int[e.MipCount];
		int w = e.Width, h = e.Height, at = 0;
		for ( var m = 0; m < e.MipCount; m++ )
		{
			starts[m] = at;
			sizes[m] = MipSize( e.FormatByte, w, h );
			at += 6 * sizes[m];
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
		}

		// The engine wants the same mip-major order but with the smallest mip first.
		var output = new byte[pixels.Length];
		var dst = 0;
		for ( var m = e.MipCount - 1; m >= 0; m-- )
		{
			Buffer.BlockCopy( pixels, starts[m], output, dst, 6 * sizes[m] );
			dst += 6 * sizes[m];
		}

		return output;
	}

	/// <summary>
	/// Mip 0 of every slice, back to back. The cache stores arrays mip-major, like cubes (measured with Tw3.Tool array-layout: for the 31-slice world ground array the mip 1 of slice s
	/// matches the mean colour of its mip 0 only at byte 31 * mip0 + s * mip1): all slices of mip 0 first, then all slices of mip 1, and so on. So mip 0 is simply the first n * mip0 bytes.
	/// </summary>
	public static byte[] ArrayMip0( TextureCacheEntry e, byte[] pixels )
	{
		var chain = ChainSize( e );
		var mip0 = MipSize( e.FormatByte, e.Width, e.Height );
		if ( pixels.Length != chain * e.SliceCount )
			throw new InvalidDataException( $"{e.Name}: {pixels.Length} bytes isn't {e.SliceCount} x {chain}" );

		return pixels.AsSpan( 0, mip0 * e.SliceCount ).ToArray();
	}

	/// <summary>One slice of an array with its whole mip chain (mip 0 first), picked out of the mip-major cache layout.</summary>
	public static byte[] ArraySlice( TextureCacheEntry e, byte[] pixels, int slice )
	{
		var chain = ChainSize( e );
		if ( pixels.Length != chain * e.SliceCount || slice < 0 || slice >= e.SliceCount )
			throw new InvalidDataException( $"{e.Name}: {pixels.Length} bytes isn't {e.SliceCount} x {chain}, or slice {slice} is out of range" );

		var output = new byte[chain];
		int w = e.Width, h = e.Height, planeStart = 0, at = 0;
		for ( var m = 0; m < e.MipCount; m++ )
		{
			var size = MipSize( e.FormatByte, w, h );
			Buffer.BlockCopy( pixels, planeStart + slice * size, output, at, size );
			planeStart += e.SliceCount * size;
			at += size;
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
		}

		return output;
	}

	/// <summary>
	/// True when <see cref="Decompress"/> can turn this entry's blocks into RGBA8 (BC1 to BC5). Used for cube maps, which the
	/// engine won't create in a compressed format.
	/// </summary>
	public static bool CanDecompress( TextureCacheEntry e ) => Formats.BcDecoder.TryGetKind( e.FormatByte, out _ );

	/// <summary>
	/// Decodes every mip of every slice of a block-compressed entry to RGBA8, keeping the cache layout, which is
	/// mip-major for cubes (<paramref name="mipMajor"/>) and slice-major otherwise. Returns an entry describing the
	/// result (format 0xFD).
	/// </summary>
	public static (TextureCacheEntry Entry, byte[] Pixels) Decompress( TextureCacheEntry e, byte[] pixels, bool mipMajor )
	{
		if ( !Formats.BcDecoder.TryGetKind( e.FormatByte, out var kind ) )
			throw new NotSupportedException( $"{e.Name}: can't decompress format 0x{e.FormatByte:X2}" );

		var slices = Math.Max( 1, (int)e.SliceCount );
		var sourceChain = ChainSize( e );
		if ( pixels.Length != sourceChain * slices )
			throw new InvalidDataException( $"{e.Name}: {pixels.Length} bytes isn't {slices} x {sourceChain}" );

		var rgbaEntry = e with { FormatByte = 0xFD };
		var targetChain = ChainSize( rgbaEntry );
		var output = new byte[targetChain * slices];

		// Start of each mip level (in a slice's chain, or of all slices' copies of it when mip-major), source and target.
		int srcBase = 0, dstBase = 0, w = e.Width, h = e.Height;
		for ( var m = 0; m < e.MipCount; m++ )
		{
			var sourceSize = MipSize( e.FormatByte, w, h );
			var targetSize = w * h * 4;

			for ( var s = 0; s < slices; s++ )
			{
				var src = mipMajor ? srcBase + s * sourceSize : s * sourceChain + srcBase;
				var dst = mipMajor ? dstBase + s * targetSize : s * targetChain + dstBase;
				Formats.BcDecoder.Decode( kind, w, h, pixels.AsSpan( src, sourceSize ) ).CopyTo( output, dst );
			}

			srcBase += mipMajor ? slices * sourceSize : sourceSize;
			dstBase += mipMajor ? slices * targetSize : targetSize;
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
		}

		return (rgbaEntry, output);
	}

	/// <summary>Widens one-channel 8-bit pixels to opaque grey RGBA8.</summary>
	public static byte[] ExpandGray8( byte[] gray )
	{
		var rgba = new byte[gray.Length * 4];
		for ( int i = 0, o = 0; i < gray.Length; i++, o += 4 )
		{
			rgba[o] = rgba[o + 1] = rgba[o + 2] = gray[i];
			rgba[o + 3] = 255;
		}
		return rgba;
	}
}
