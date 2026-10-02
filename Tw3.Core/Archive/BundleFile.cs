using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tw3.Archive;

public enum BundleCompression : uint
{
	None = 0,
	Zlib = 1,
	Snappy = 2,
	Doboz = 3,
	Lz4 = 4,
	Lz4Hc = 5,
}

public sealed record BundleEntry(
	BundleFile Bundle,
	string Name,
	ulong Offset,
	uint Size,
	uint CompressedSize,
	uint Crc32,
	BundleCompression Compression );

/// <summary>
/// A Witcher 3 .bundle archive, version 5 (Remastered). Layout:
/// 0x00 "POTATO70", 0x08 u64 file size, 0x10 u32 TOC size, 0x14 u16 version, 0x16 u64 data start (unaligned),
/// then 0x130-byte TOC entries from 0x20.
/// </summary>
public sealed class BundleFile : IDisposable
{
	const int HeaderSize = 0x20;
	const int EntrySize = 0x130;

	static readonly byte[] Magic = "POTATO70"u8.ToArray();

	SafeFileHandle? _handle;

	public string Path { get; }
	public long Length { get; }
	public uint Version { get; }
	public ulong DataStart { get; }
	public IReadOnlyList<BundleEntry> Entries { get; }

	BundleFile( string path, long length, uint version, ulong dataStart, List<BundleEntry> entries )
	{
		Path = path;
		Length = length;
		Version = version;
		DataStart = dataStart;
		Entries = entries;
	}

	public static BundleFile Open( string path )
	{
		using var handle = File.OpenHandle( path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess );
		var length = RandomAccess.GetLength( handle );

		Span<byte> header = stackalloc byte[HeaderSize];
		if ( RandomAccess.Read( handle, header, 0 ) != HeaderSize || !header[..8].SequenceEqual( Magic ) )
			throw new InvalidDataException( $"{path}: not a POTATO70 bundle" );

		var fileSize = BinaryPrimitives.ReadUInt64LittleEndian( header[0x08..] );
		var tocSize = BinaryPrimitives.ReadUInt32LittleEndian( header[0x10..] );
		var version = (uint)BinaryPrimitives.ReadUInt16LittleEndian( header[0x14..] );
		var dataStart = BinaryPrimitives.ReadUInt64LittleEndian( header[0x16..] );

		if ( version != 5 )
			throw new NotSupportedException( $"{path}: unsupported bundle version {version}" );
		if ( fileSize != (ulong)length )
			throw new InvalidDataException( $"{path}: header size {fileSize} != file length {length}" );
		if ( tocSize % EntrySize != 0 || dataStart != HeaderSize + tocSize )
			throw new InvalidDataException( $"{path}: inconsistent TOC (size {tocSize}, data start {dataStart})" );

		var toc = new byte[tocSize];
		if ( RandomAccess.Read( handle, toc, HeaderSize ) != toc.Length )
			throw new InvalidDataException( $"{path}: truncated TOC" );

		var entries = new List<BundleEntry>( (int)(tocSize / EntrySize) );
		var bundle = new BundleFile( path, length, version, dataStart, entries );

		for ( var i = 0; i < toc.Length; i += EntrySize )
		{
			var e = toc.AsSpan( i, EntrySize );

			var nameBytes = e[..256];
			var nameLength = nameBytes.IndexOf( (byte)0 );
			var name = Encoding.Latin1.GetString( nameBytes[..(nameLength < 0 ? 256 : nameLength)] );

			entries.Add( new BundleEntry(
				bundle,
				name,
				BinaryPrimitives.ReadUInt64LittleEndian( e[0x110..] ),
				BinaryPrimitives.ReadUInt32LittleEndian( e[0x118..] ),
				BinaryPrimitives.ReadUInt32LittleEndian( e[0x11C..] ),
				BinaryPrimitives.ReadUInt32LittleEndian( e[0x120..] ),
				(BundleCompression)BinaryPrimitives.ReadUInt32LittleEndian( e[0x124..] ) ) );
		}

		return bundle;
	}

	/// <summary>Reads and decompresses one entry. Safe to call from multiple threads.</summary>
	public byte[] Read( BundleEntry entry )
	{
		if ( entry.Bundle != this )
			throw new ArgumentException( "Entry belongs to another bundle", nameof( entry ) );

		var compressed = new byte[entry.CompressedSize];
		var handle = _handle ??= OpenHandle();

		if ( RandomAccess.Read( handle, compressed, (long)entry.Offset ) != compressed.Length )
			throw new InvalidDataException( $"{Path}: truncated payload for {entry.Name}" );

		var output = new byte[entry.Size];

		switch ( entry.Compression )
		{
			case BundleCompression.None:
				if ( entry.Size != entry.CompressedSize )
					throw new InvalidDataException( $"{entry.Name}: stored entry with mismatched sizes" );
				return compressed;

			case BundleCompression.Zlib:
			{
				using var zlib = new ZLibStream( new MemoryStream( compressed ), CompressionMode.Decompress );
				zlib.ReadExactly( output );
				return output;
			}

			default:
				throw new NotSupportedException( $"{entry.Name}: compression {entry.Compression} is not supported yet" );
		}
	}

	SafeFileHandle OpenHandle() =>
		File.OpenHandle( Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess );

	public void Dispose()
	{
		_handle?.Dispose();
		_handle = null;
	}
}
