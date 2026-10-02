using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tw3.Archive;

public sealed record SoundCacheEntry( string Name, long Offset, long Size );

/// <summary>
/// content0/soundspc.cache, version 2 ("CS3W"): Wwise soundbanks (.bnk) and loose audio (.wem), stored uncompressed.
/// Header (64 bytes): magic, u32 version, u64 checksum, u64 info-table offset, u32 entry count, u32 pad,
/// u64 name-table offset, u32 name-table size, u32 unknown, u64 payload size, u64 checksum.
/// The name table (null-terminated strings) comes right before the info table, which is the end of the file.
/// Each info entry is 24 bytes: u32 name offset, u32 pad, u64 absolute payload offset, u64 payload size.
/// </summary>
public sealed class SoundCache : IDisposable
{
	readonly SafeFileHandle _handle;

	public string Path { get; }
	public IReadOnlyList<SoundCacheEntry> Entries { get; }
	public IReadOnlyDictionary<string, SoundCacheEntry> ByName { get; }

	SoundCache( string path, SafeFileHandle handle, List<SoundCacheEntry> entries )
	{
		Path = path;
		_handle = handle;
		Entries = entries;
		ByName = entries.ToDictionary( e => e.Name, StringComparer.OrdinalIgnoreCase );
	}

	public static SoundCache Open( string path )
	{
		var handle = File.OpenHandle( path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess );

		try
		{
			var length = RandomAccess.GetLength( handle );

			Span<byte> header = stackalloc byte[0x40];
			RandomAccess.Read( handle, header, 0 );

			if ( !header[..4].SequenceEqual( "CS3W"u8 ) )
				throw new InvalidDataException( $"{path}: not a CS3W sound cache" );

			var version = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
			if ( version != 2 )
				throw new NotSupportedException( $"{path}: unsupported sound cache version {version}" );

			var infoOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian( header[0x10..] );
			var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( header[0x18..] );
			var nameOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian( header[0x20..] );
			var nameSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( header[0x28..] );

			if ( infoOffset + (long)count * 24 != length || nameOffset + nameSize != infoOffset )
				throw new InvalidDataException( $"{path}: inconsistent table layout" );

			var names = new byte[nameSize];
			var info = new byte[count * 24];
			RandomAccess.Read( handle, names, nameOffset );
			RandomAccess.Read( handle, info, infoOffset );

			var entries = new List<SoundCacheEntry>( count );
			for ( var i = 0; i < count; i++ )
			{
				var e = info.AsSpan( i * 24, 24 );
				var start = (int)BinaryPrimitives.ReadUInt32LittleEndian( e );
				var end = Array.IndexOf( names, (byte)0, start );

				var offset = (long)BinaryPrimitives.ReadUInt64LittleEndian( e[8..] );
				var size = (long)BinaryPrimitives.ReadUInt64LittleEndian( e[16..] );
				if ( offset < 0x40 || offset + size > nameOffset )
					throw new InvalidDataException( $"{path}: entry {i} points outside the payload area" );

				entries.Add( new SoundCacheEntry( Encoding.Latin1.GetString( names, start, end - start ), offset, size ) );
			}

			return new SoundCache( path, handle, entries );
		}
		catch
		{
			handle.Dispose();
			throw;
		}
	}

	/// <summary>Reads part of an entry (<paramref name="offset"/> is relative to the entry's start).</summary>
	public byte[] Read( SoundCacheEntry entry, long offset, int length )
	{
		if ( offset < 0 || length < 0 || offset + length > entry.Size )
			throw new ArgumentOutOfRangeException( nameof( length ) );

		var data = new byte[length];
		if ( RandomAccess.Read( _handle, data, entry.Offset + offset ) != data.Length )
			throw new InvalidDataException( $"{entry.Name}: truncated" );
		return data;
	}

	public byte[] Read( SoundCacheEntry entry )
	{
		var data = new byte[entry.Size];
		if ( RandomAccess.Read( _handle, data, entry.Offset ) != data.Length )
			throw new InvalidDataException( $"{entry.Name}: truncated" );
		return data;
	}

	public void Dispose() => _handle.Dispose();
}
