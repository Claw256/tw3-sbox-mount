using System.Buffers.Binary;

namespace Tw3.Archive;

/// <summary>Wraps raw texture.cache pixel data in a DDS container (DX10 header) so the engine can load it.</summary>
public static class Dds
{
	const uint DdsMagic = 0x20534444; // "DDS "

	static uint DxgiFormat( TextureFormat format ) => format switch
	{
		TextureFormat.Bc1 => 71,
		TextureFormat.Bc2 => 74,
		TextureFormat.Bc3 => 77,
		TextureFormat.Bc4 => 80,
		TextureFormat.Bc5 => 83,
		TextureFormat.Bc7 => 98,
		(TextureFormat)TextureLayout.Rgba16FFormatByte => 10, // DXGI_FORMAT_R16G16B16A16_FLOAT
		(TextureFormat)TextureLayout.Rgba32FFormatByte => 2, // DXGI_FORMAT_R32G32B32A32_FLOAT
		TextureFormat.Rgba8 or TextureFormat.Rgba8Alt => 28,
		_ => 0,
	};

	/// <param name="pixels">Output of <see cref="TextureCache.ReadPixels"/>: mip 0 first, tightly packed.</param>
	public static byte[] Build( TextureCacheEntry entry, byte[] pixels )
	{
		var dxgi = DxgiFormat( entry.Format );
		if ( dxgi == 0 || entry.SliceCount != 1 || entry.IsCube )
			throw new NotSupportedException( $"{entry.Name}: {entry.Format} slices={entry.SliceCount} cube={entry.IsCube}" );

		var file = new byte[4 + 124 + 20 + pixels.Length];
		var h = file.AsSpan();

		BinaryPrimitives.WriteUInt32LittleEndian( h, DdsMagic );
		var header = h[4..];
		BinaryPrimitives.WriteUInt32LittleEndian( header, 124 );
		// CAPS | HEIGHT | WIDTH | PIXELFORMAT | MIPMAPCOUNT | LINEARSIZE
		BinaryPrimitives.WriteUInt32LittleEndian( header[4..], 0x1 | 0x2 | 0x4 | 0x1000 | 0x20000 | 0x80000 );
		BinaryPrimitives.WriteUInt32LittleEndian( header[8..], entry.Height );
		BinaryPrimitives.WriteUInt32LittleEndian( header[12..], entry.Width );
		BinaryPrimitives.WriteUInt32LittleEndian( header[16..], 0 );
		BinaryPrimitives.WriteUInt32LittleEndian( header[24..], entry.MipCount );

		// DDS_PIXELFORMAT at header+72: size 32, flags FOURCC, fourCC "DX10"
		BinaryPrimitives.WriteUInt32LittleEndian( header[72..], 32 );
		BinaryPrimitives.WriteUInt32LittleEndian( header[76..], 0x4 );
		"DX10"u8.CopyTo( header[80..] );

		BinaryPrimitives.WriteUInt32LittleEndian( header[104..], 0x1000 | 0x400000 ); // caps: TEXTURE | MIPMAP

		// DDS_HEADER_DXT10
		var dx10 = h[128..]; // directly after the 4-byte magic + 124-byte header
		BinaryPrimitives.WriteUInt32LittleEndian( dx10, dxgi );
		BinaryPrimitives.WriteUInt32LittleEndian( dx10[4..], 3 ); // TEXTURE2D
		BinaryPrimitives.WriteUInt32LittleEndian( dx10[12..], 1 ); // array size

		pixels.CopyTo( file, 4 + 124 + 20 );
		return file;
	}
}
