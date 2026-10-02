using System.Buffers.Binary;

namespace Tw3.Formats;

/// <summary>
/// Software decoders for the block-compressed formats (BC1 to BC5) to RGBA8. Used where the engine refuses to
/// create a compressed texture (cube maps). BC6H and BC7 aren't implemented.
/// </summary>
public static class BcDecoder
{
	public enum Kind { Bc1, Bc2, Bc3, Bc4, Bc5 }

	public static int BlockBytes( Kind kind ) => kind is Kind.Bc1 or Kind.Bc4 ? 8 : 16;

	public static bool TryGetKind( byte formatByte, out Kind kind )
	{
		switch ( formatByte )
		{
			case 0x07: kind = Kind.Bc1; return true;
			case 0x0D: kind = Kind.Bc2; return true;
			case 0x08: kind = Kind.Bc3; return true;
			case 0x0E: kind = Kind.Bc4; return true;
			case 0x0F: kind = Kind.Bc5; return true;
			default: kind = default; return false;
		}
	}

	/// <summary>Decodes one mip level (width x height, tightly packed blocks) to RGBA8.</summary>
	public static byte[] Decode( Kind kind, int width, int height, ReadOnlySpan<byte> data )
	{
		var blocksX = (width + 3) / 4;
		var blocksY = (height + 3) / 4;
		var size = BlockBytes( kind );
		if ( data.Length < blocksX * blocksY * size )
			throw new InvalidDataException( $"Need {blocksX * blocksY * size} bytes for {width}x{height} {kind}, got {data.Length}" );

		var rgba = new byte[width * height * 4];
		Span<byte> block = stackalloc byte[64]; // 4x4 RGBA

		for ( var by = 0; by < blocksY; by++ )
		for ( var bx = 0; bx < blocksX; bx++ )
		{
			var src = data.Slice( (by * blocksX + bx) * size, size );
			block.Clear();

			switch ( kind )
			{
				case Kind.Bc1:
					DecodeColour( src, block, allowOneBitAlpha: true );
					break;
				case Kind.Bc2:
					DecodeColour( src[8..], block, allowOneBitAlpha: false );
					for ( var i = 0; i < 16; i++ )
					{
						var nibble = (src[i >> 1] >> ((i & 1) * 4)) & 0xF;
						block[i * 4 + 3] = (byte)(nibble * 17);
					}
					break;
				case Kind.Bc3:
					DecodeColour( src[8..], block, allowOneBitAlpha: false );
					DecodeAlphaBlock( src, block, 3 );
					break;
				case Kind.Bc4:
					DecodeAlphaBlock( src, block, 0 );
					for ( var i = 0; i < 16; i++ )
					{
						block[i * 4 + 1] = block[i * 4];
						block[i * 4 + 2] = block[i * 4];
						block[i * 4 + 3] = 255;
					}
					break;
				case Kind.Bc5:
					DecodeAlphaBlock( src, block, 0 );
					DecodeAlphaBlock( src[8..], block, 1 );
					for ( var i = 0; i < 16; i++ )
					{
						block[i * 4 + 2] = 0;
						block[i * 4 + 3] = 255;
					}
					break;
			}

			for ( var py = 0; py < 4; py++ )
			{
				var y = by * 4 + py;
				if ( y >= height ) break;

				for ( var px = 0; px < 4; px++ )
				{
					var x = bx * 4 + px;
					if ( x >= width ) break;
					block.Slice( (py * 4 + px) * 4, 4 ).CopyTo( rgba.AsSpan( (y * width + x) * 4 ) );
				}
			}
		}

		return rgba;
	}

	/// <summary>The 8-byte colour half of BC1/BC2/BC3: two RGB565 endpoints and 2-bit indices.</summary>
	static void DecodeColour( ReadOnlySpan<byte> src, Span<byte> block, bool allowOneBitAlpha )
	{
		int c0 = BinaryPrimitives.ReadUInt16LittleEndian( src );
		int c1 = BinaryPrimitives.ReadUInt16LittleEndian( src[2..] );

		Span<int> palette = stackalloc int[16]; // 4 colours x RGBA
		Expand565( c0, palette[..4] );
		Expand565( c1, palette[4..8] );

		var fourColour = c0 > c1 || !allowOneBitAlpha;
		for ( var i = 0; i < 3; i++ )
		{
			if ( fourColour )
			{
				palette[8 + i] = (2 * palette[i] + palette[4 + i]) / 3;
				palette[12 + i] = (palette[i] + 2 * palette[4 + i]) / 3;
			}
			else
			{
				palette[8 + i] = (palette[i] + palette[4 + i]) / 2;
				palette[12 + i] = 0;
			}
		}
		palette[11] = 255;
		palette[15] = fourColour ? 255 : 0;

		var indices = BinaryPrimitives.ReadUInt32LittleEndian( src[4..] );
		for ( var i = 0; i < 16; i++ )
		{
			var index = (int)((indices >> (2 * i)) & 3);
			block[i * 4] = (byte)palette[index * 4];
			block[i * 4 + 1] = (byte)palette[index * 4 + 1];
			block[i * 4 + 2] = (byte)palette[index * 4 + 2];
			block[i * 4 + 3] = (byte)palette[index * 4 + 3];
		}
	}

	static void Expand565( int c, Span<int> rgba )
	{
		var r = (c >> 11) & 31;
		var g = (c >> 5) & 63;
		var b = c & 31;
		rgba[0] = (r << 3) | (r >> 2);
		rgba[1] = (g << 2) | (g >> 4);
		rgba[2] = (b << 3) | (b >> 2);
		rgba[3] = 255;
	}

	/// <summary>An 8-byte single-channel block (BC3 alpha, BC4, one half of BC5), written into <paramref name="channel"/>.</summary>
	static void DecodeAlphaBlock( ReadOnlySpan<byte> src, Span<byte> block, int channel )
	{
		int a0 = src[0], a1 = src[1];
		Span<int> values = stackalloc int[8];
		values[0] = a0;
		values[1] = a1;

		if ( a0 > a1 )
		{
			for ( var i = 1; i < 7; i++ ) values[1 + i] = ((7 - i) * a0 + i * a1) / 7;
		}
		else
		{
			for ( var i = 1; i < 5; i++ ) values[1 + i] = ((5 - i) * a0 + i * a1) / 5;
			values[6] = 0;
			values[7] = 255;
		}

		ulong bits = 0;
		for ( var i = 0; i < 6; i++ ) bits |= (ulong)src[2 + i] << (8 * i);

		for ( var i = 0; i < 16; i++ )
			block[i * 4 + channel] = (byte)values[(int)((bits >> (3 * i)) & 7)];
	}
}
