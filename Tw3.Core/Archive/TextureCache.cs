using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tw3.Archive;

/// <summary>GPU pixel format as stored in a texture.cache entry (the first type byte).</summary>
public enum TextureFormat : byte
{
	Rgba8 = 0x00,
	Bc1 = 0x07,
	Bc3 = 0x08,
	Bc7 = 0x0A,
	Bc2 = 0x0D,
	Bc4 = 0x0E,
	Bc5 = 0x0F,
	Rgba8Alt = 0xFD,
}

public sealed record TextureCacheEntry(
	string Name,
	uint Hash,
	long Offset,
	uint CompressedSize,
	uint UncompressedSize,
	ushort Width,
	ushort Height,
	ushort MipCount,
	ushort SliceCount,
	int MipOffsetIndex,
	int MipOffsetCount,
	byte FormatByte,
	byte Type2,
	bool IsCube )
{
	public TextureFormat Format => (TextureFormat)FormatByte;
}

/// <summary>
/// content0/texture.cache, version 7. Layout from the end of the file backwards:
/// footer(32) | entryTable(n*52) | stringTable | mipOffsets(m*4). Pages are 4096 bytes.
/// Each texture is a run of chunks: zsize u32, size u32, remaining u8, then zlib data.
/// </summary>
public sealed class TextureCache : IDisposable
{
	const int FooterSize = 32;
	const int EntrySize = 52;
	const int PageSize = 4096;

	readonly SafeFileHandle _handle;

	public string Path { get; }
	public uint Version { get; }
	public IReadOnlyList<TextureCacheEntry> Entries { get; }

	/// <summary>
	/// A unique virtual path for each entry, parallel to <see cref="Entries"/> (forward slashes). Several entries can
	/// share a name (all the probe cubemaps of a level layer do), so repeats get the entry's hash appended.
	/// </summary>
	public IReadOnlyList<string> Paths { get; }

	/// <summary>Entries by <see cref="Paths"/> (case-insensitive).</summary>
	public IReadOnlyDictionary<string, TextureCacheEntry> ByPath { get; }

	TextureCache( string path, SafeFileHandle handle, uint version, List<TextureCacheEntry> entries )
	{
		Path = path;
		_handle = handle;
		Version = version;
		Entries = entries;

		var counts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e in entries )
		{
			var name = BundleIndex.NormalizePath( e.Name );
			counts[name] = counts.GetValueOrDefault( name ) + 1;
		}

		var paths = new List<string>( entries.Count );
		var byPath = new Dictionary<string, TextureCacheEntry>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < entries.Count; i++ )
		{
			var name = BundleIndex.NormalizePath( entries[i].Name );
			var unique = counts[name] == 1 ? name : $"{name}.{entries[i].Hash:X8}";

			// Same name and same hash is possible in principle; fall back to the table index.
			if ( byPath.ContainsKey( unique ) )
				unique = $"{unique}.{i}";

			paths.Add( unique );
			byPath[unique] = entries[i];
		}

		Paths = paths;
		ByPath = byPath;
	}

	public static TextureCache Open( string path )
	{
		var handle = File.OpenHandle( path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess );

		try
		{
			var length = RandomAccess.GetLength( handle );

			Span<byte> footer = stackalloc byte[FooterSize];
			RandomAccess.Read( handle, footer, length - FooterSize );

			if ( !footer[24..28].SequenceEqual( "HCXT"u8 ) )
				throw new InvalidDataException( $"{path}: missing HCXT footer" );

			var usedPages = BinaryPrimitives.ReadUInt32LittleEndian( footer[8..] );
			var entryCount = (int)BinaryPrimitives.ReadUInt32LittleEndian( footer[12..] );
			var stringTableSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( footer[16..] );
			var mipEntryCount = (int)BinaryPrimitives.ReadUInt32LittleEndian( footer[20..] );
			var version = BinaryPrimitives.ReadUInt32LittleEndian( footer[28..] );

			if ( version != 7 )
				throw new NotSupportedException( $"{path}: unsupported texture.cache version {version}" );

			var entriesStart = length - FooterSize - (long)entryCount * EntrySize;
			var stringsStart = entriesStart - stringTableSize;
			var infoStart = stringsStart - (long)mipEntryCount * 4;

			if ( infoStart != (long)usedPages * PageSize )
				throw new InvalidDataException( $"{path}: info tables start at {infoStart}, expected {(long)usedPages * PageSize}" );

			var entryBytes = new byte[entryCount * EntrySize];
			var stringBytes = new byte[stringTableSize];
			RandomAccess.Read( handle, entryBytes, entriesStart );
			RandomAccess.Read( handle, stringBytes, stringsStart );

			var entries = new List<TextureCacheEntry>( entryCount );
			for ( var i = 0; i < entryCount; i++ )
			{
				var e = entryBytes.AsSpan( i * EntrySize, EntrySize );

				var nameOffset = BinaryPrimitives.ReadInt32LittleEndian( e[4..] );
				var nameEnd = Array.IndexOf( stringBytes, (byte)0, nameOffset );
				var name = Encoding.Latin1.GetString( stringBytes, nameOffset, nameEnd - nameOffset );

				entries.Add( new TextureCacheEntry(
					name,
					BinaryPrimitives.ReadUInt32LittleEndian( e ),
					(long)BinaryPrimitives.ReadUInt32LittleEndian( e[8..] ) * PageSize,
					BinaryPrimitives.ReadUInt32LittleEndian( e[12..] ),
					BinaryPrimitives.ReadUInt32LittleEndian( e[16..] ),
					BinaryPrimitives.ReadUInt16LittleEndian( e[24..] ),
					BinaryPrimitives.ReadUInt16LittleEndian( e[26..] ),
					BinaryPrimitives.ReadUInt16LittleEndian( e[28..] ),
					BinaryPrimitives.ReadUInt16LittleEndian( e[30..] ),
					BinaryPrimitives.ReadInt32LittleEndian( e[32..] ),
					BinaryPrimitives.ReadInt32LittleEndian( e[36..] ) & 0xFFFF,
					e[48],
					e[49],
					e[50] != 0 ) );
			}

			return new TextureCache( path, handle, version, entries );
		}
		catch
		{
			handle.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Reads and inflates one texture's chunk stream. The result is the raw GPU data for all
	/// mips and slices, exactly <see cref="TextureCacheEntry.UncompressedSize"/> bytes.
	/// </summary>
	public byte[] ReadPixels( TextureCacheEntry entry )
	{
		var stream = new byte[entry.CompressedSize];
		if ( RandomAccess.Read( _handle, stream, entry.Offset ) != stream.Length )
			throw new InvalidDataException( $"{entry.Name}: truncated texture stream" );

		var output = new byte[entry.UncompressedSize];
		int sp = 0, dp = 0;

		while ( sp < stream.Length )
		{
			var zsize = (int)BinaryPrimitives.ReadUInt32LittleEndian( stream.AsSpan( sp ) );
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( stream.AsSpan( sp + 4 ) );
			var remaining = stream[sp + 8];
			sp += 9;

			if ( zsize < 0 || size < 0 || zsize > stream.Length - sp || size > output.Length - dp )
				throw new InvalidDataException( $"{entry.Name}: bad chunk (zsize {zsize}, size {size})" );

			using var zlib = new ZLibStream( new MemoryStream( stream, sp, zsize ), CompressionMode.Decompress );
			zlib.ReadExactly( output.AsSpan( dp, size ) );

			sp += zsize;
			dp += size;

			if ( remaining == 0 )
				break;
		}

		if ( dp != output.Length )
			throw new InvalidDataException( $"{entry.Name}: inflated {dp} bytes, expected {output.Length}" );

		return output;
	}

	public void Dispose() => _handle.Dispose();
}
