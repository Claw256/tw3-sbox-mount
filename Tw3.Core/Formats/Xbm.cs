using System.Buffers.Binary;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>One entry of an xbm's mip table. <paramref name="Pitch"/> is the byte length of one row of pixels (or of blocks).</summary>
public sealed record XbmMip( uint Width, uint Height, uint Pitch );

/// <summary>
/// A cooked CBitmapTexture (.xbm). Most are small headers whose pixels live in texture.cache (found by
/// <see cref="CacheKey"/>, which equals the cache entry's hash); a few hundred carry their pixels inline as "resident" data.
/// After the property list the chunk holds: u32 unknown, u32 mipCount, mipCount x (width, height, row pitch) u32,
/// u32 residentSize, u16, u16, then residentSize bytes of pixels (the mips back to back, largest first).
/// </summary>
public sealed class Xbm
{
	public int Width { get; init; }
	public int Height { get; init; }
	public string Compression { get; init; } = "";
	public string RawFormat { get; init; } = "";
	public string TextureGroup { get; init; } = "";
	public uint CacheKey { get; init; }
	public byte ResidentMipIndex { get; init; }
	public IReadOnlyList<XbmMip> Mips { get; init; } = [];

	/// <summary>Inline pixel bytes (empty when the pixels are only in texture.cache).</summary>
	public byte[] ResidentData { get; init; } = [];

	/// <summary>
	/// The texture.cache format byte for this bitmap's compression setting, or null when it isn't one we can upload.
	/// The compression to format table was measured on the 14,095 xbm that have a texture.cache entry.
	/// </summary>
	public byte? FormatByte()
	{
		switch ( Compression )
		{
			case "TCM_DXTAlpha":
			case "TCM_NormalsGloss":
			case "TCM_NormalsHigh":
				return 0x08;
			case "TCM_DXTNoAlpha":
			case "TCM_Normals":
				return 0x07;
			case "TCM_QualityColor": return 0x0A;
			case "TCM_QualityR": return 0x0E;
			case "TCM_QualityRG": return 0x0F;
			case "":
			{
				// Uncompressed: the row pitch tells us the pixel size (4 = RGBA8, 1 = grayscale, 8 = RGBA16 float).
				if ( Mips.Count == 0 || Mips[0].Width == 0 ) return null;
				var bytesPerPixel = Mips[0].Pitch / Mips[0].Width;
				// Rows can be padded to 4 bytes (a 1-byte-per-pixel 2x2 mip has a pitch of 4), so only the first, wide mip is reliable.
				return Mips[0].Pitch % Mips[0].Width != 0 ? null : bytesPerPixel switch
				{
					4 => TextureLayout.Rgba8FormatByte,
					1 => TextureLayout.Gray8FormatByte,
					8 => TextureLayout.Rgba16FFormatByte,
					16 => TextureLayout.Rgba32FFormatByte,
					_ => null,
				};
			}
			default:
				return null;
		}
	}

	/// <summary>
	/// Describes the inline pixels as a texture entry so they go through the same loader as texture.cache textures.
	/// Fails (with a reason) when there is no inline data, the format isn't supported, or the sizes don't add up.
	/// </summary>
	public bool TryToTextureEntry( string name, out TextureCacheEntry entry, out string reason )
	{
		entry = null!;

		if ( Mips.Count == 0 || ResidentData.Length == 0 )
		{
			reason = "no inline pixel data";
			return false;
		}

		if ( FormatByte() is not byte format )
		{
			reason = $"unsupported format {(Compression == "" ? $"uncompressed/{RawFormat}" : Compression)}";
			return false;
		}

		var w0 = (int)Mips[0].Width;
		var h0 = (int)Mips[0].Height;
		long total = 0;

		var isRaw = format is TextureLayout.Rgba8FormatByte or TextureLayout.Gray8FormatByte or TextureLayout.Rgba16FFormatByte or TextureLayout.Rgba32FFormatByte;
		var isBlock = !isRaw;
		long stored = 0; // bytes as stored (raw rows may be padded), for checking against the resident data

		for ( var i = 0; i < Mips.Count; i++ )
		{
			// Each mip halves the previous one; for block formats the table clamps the small ones to 4x4.
			int ew = Math.Max( 1, w0 >> i ), eh = Math.Max( 1, h0 >> i );
			var okW = Mips[i].Width == ew || (isBlock && Mips[i].Width == Math.Max( 4, ew ));
			var okH = Mips[i].Height == eh || (isBlock && Mips[i].Height == Math.Max( 4, eh ));
			if ( !okW || !okH )
			{
				reason = "mip dimensions don't halve";
				return false;
			}

			total += TextureLayout.MipSize( format, ew, eh );
			stored += isRaw ? (long)Mips[i].Pitch * Mips[i].Height : TextureLayout.MipSize( format, ew, eh );
		}

		if ( stored != ResidentData.Length )
		{
			reason = $"mip sizes add up to {stored}, resident data is {ResidentData.Length}";
			return false;
		}

		// UncompressedSize is the tightly packed size, which differs from the resident data when rows are padded.
		entry = new TextureCacheEntry( name, CacheKey, 0, 0, (uint)total, (ushort)w0, (ushort)h0, (ushort)Mips.Count, 1, 0, 0, format, 0, false );
		reason = "";
		return true;
	}

	/// <summary>
	/// The inline pixels with any row padding removed (every mip tightly packed). Only raw formats can be padded;
	/// block-compressed data is returned as it is.
	/// </summary>
	public byte[] TightPixels()
	{
		if ( Compression != "" || Mips.Count == 0 )
			return ResidentData;

		// Is any mip padded? Compare each pitch with the tight row size.
		var bytesPerPixel = Mips[0].Pitch / Mips[0].Width;
		if ( Mips.All( m => m.Pitch == m.Width * bytesPerPixel ) )
			return ResidentData;

		var tight = new List<byte>( ResidentData.Length );
		var at = 0;
		foreach ( var mip in Mips )
		{
			var row = (int)mip.Width * (int)bytesPerPixel;
			for ( var y = 0; y < mip.Height; y++ )
			{
				for ( var i = 0; i < row; i++ ) tight.Add( ResidentData[at + i] );
				at += (int)mip.Pitch;
			}
		}
		return [.. tight];
	}

	public static Xbm Parse( byte[] file )
	{
		var cr2w = Cr2wFile.Parse( file );
		var chunk = cr2w.Chunks.FirstOrDefault( c => c.TypeName == "CBitmapTexture" )
			?? throw new InvalidDataException( "No CBitmapTexture chunk" );

		var props = cr2w.ReadProperties( chunk, out var at );

		uint U32( string name ) => props.FirstOrDefault( p => p.Name == name ) is { } p ? BinaryPrimitives.ReadUInt32LittleEndian( p.Value( file ) ) : 0;
		string NameOf( string name ) => props.FirstOrDefault( p => p.Name == name ) is { } p ? cr2w.Names[BinaryPrimitives.ReadUInt16LittleEndian( p.Value( file ) )] : "";

		var end = chunk.DataOffset + chunk.DataSize;
		var mips = new List<XbmMip>();
		var resident = Array.Empty<byte>();

		// Trailer: skip the unknown u32, then the mip table, then the resident bytes.
		at += 4;
		var mipCount = (int)BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( at ) );
		at += 4;
		if ( mipCount < 0 || mipCount > 32 || at + mipCount * 12 + 8 > end )
			throw new InvalidDataException( $"Implausible mip table ({mipCount} mips)" );

		for ( var i = 0; i < mipCount; i++, at += 12 )
		{
			mips.Add( new XbmMip(
				BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( at ) ),
				BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( at + 4 ) ),
				BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( at + 8 ) ) ) );
		}


		var residentSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( at ) );
		at += 8; // size + two u16
		if ( residentSize < 0 || at + residentSize > end )
			throw new InvalidDataException( $"Resident size {residentSize} overruns the chunk" );

		resident = file.AsSpan( at, residentSize ).ToArray();

		var tailBytes = end - (at + residentSize);
		if ( tailBytes != 0 )
			throw new InvalidDataException( $"{tailBytes} unexplained bytes after the resident data" );

		return new Xbm
		{
			Width = (int)U32( "width" ),
			Height = (int)U32( "height" ),
			Compression = NameOf( "compression" ),
			RawFormat = NameOf( "format" ),
			TextureGroup = NameOf( "textureGroup" ),
			CacheKey = U32( "textureCacheKey" ),
			ResidentMipIndex = props.FirstOrDefault( p => p.Name == "residentMipIndex" ) is { } r ? r.Value( file )[0] : (byte)0,
			Mips = mips,
			ResidentData = resident,
		};
	}
}
