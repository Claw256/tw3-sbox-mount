using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tw3.Archive;

/// <summary>What a collision.cache entry was cooked from (the byte at entry offset 0x3C; equals the file extension in every entry).</summary>
public enum CollisionKind : byte
{
	Terrain = 1,     // .w2ter: 64 PhysX height fields per tile
	Mesh = 2,        // .w2mesh: primitives, cooked convex and triangle meshes
	Cloth = 3,       // .redcloth: one APEX NxParameterized blob (ClothingAssetParameters)
	Apex = 4,        // .redapex: one APEX NxParameterized blob (DestructibleAssetParameters)
	Destruction = 5, // .reddest: boxes, capsules and cooked convex meshes, like Mesh
}

/// <summary>
/// One entry. <see cref="Hash"/> is FNV-1a 64 of the compressed bytes (so entries sharing a payload share it).
/// <see cref="MinX"/>..<see cref="MaxY"/> is a horizontal box in the resource's local space; it equals the exact XY bounds of the shapes for
/// about half of the mesh entries and differs for the rest (meaning not pinned down, do not rely on it).
/// </summary>
public sealed record CollisionCacheEntry( string Name, long Offset, int CompressedSize, int Size, ulong Hash, float MinX, float MinY, float MaxX, float MaxY, CollisionKind Kind );

/// <summary>
/// content0/collision.cache, version 11 ("CC3W"): cooked collision for meshes, terrain tiles, cloth and destructibles, keyed by depot path.
/// File order: [64-byte header][zlib payloads, back to back from 0x40][name table][entry table, to EOF].
/// Header: magic, u32 version = 11, u64 0, u64 entry-table offset, u32 entry count, u64 name-table offset (unaligned, at 0x1C),
/// u32 name-table size, u32 largest compressed size and u32 largest inflated size (each rounded up to 4 KiB), u64 FNV-1a 64 of
/// [name table + entry table], u64 0.
/// Entry (64 bytes): u32 name offset, u64 0, u64 payload offset (unaligned, at 0x0C), u32 compressed size, u32 inflated size,
/// u64 FNV-1a 64 of the compressed bytes, u64 0, 4 x f32 box, u8 kind, u8 1, u16 0.
/// Every payload is one zlib stream (78 DA); identical payloads are stored once and shared by several entries. Verified on all 13,363 entries.
/// </summary>
public sealed class CollisionCache : IDisposable
{
	readonly SafeFileHandle _handle;

	public string Path { get; }
	public IReadOnlyList<CollisionCacheEntry> Entries { get; }
	public IReadOnlyDictionary<string, CollisionCacheEntry> ByName { get; }
	public ulong TableChecksum { get; }
	public long NameOffset { get; }
	public int MaxCompressedSize { get; }
	public int MaxSize { get; }

	CollisionCache( string path, SafeFileHandle handle, List<CollisionCacheEntry> entries, ulong checksum, long nameOffset, int maxCompressed, int maxSize )
	{
		Path = path;
		_handle = handle;
		Entries = entries;
		TableChecksum = checksum;
		NameOffset = nameOffset;
		MaxCompressedSize = maxCompressed;
		MaxSize = maxSize;
		var byName = new Dictionary<string, CollisionCacheEntry>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e in entries )
			byName.TryAdd( NormalizePath( e.Name ), e );
		ByName = byName;
	}

	/// <summary>Cache names are backslash depot paths; lookups accept either slash.</summary>
	public static string NormalizePath( string path ) => path.Replace( '/', '\\' ).Trim( '\\' );

	public bool TryGet( string depotPath, out CollisionCacheEntry entry ) => ByName.TryGetValue( NormalizePath( depotPath ), out entry! );

	public static CollisionCache Open( string path )
	{
		var handle = File.OpenHandle( path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess );

		try
		{
			var length = RandomAccess.GetLength( handle );

			Span<byte> header = stackalloc byte[0x40];
			RandomAccess.Read( handle, header, 0 );

			if ( !header[..4].SequenceEqual( "CC3W"u8 ) )
				throw new InvalidDataException( $"{path}: not a CC3W collision cache" );

			var version = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
			if ( version != 11 )
				throw new NotSupportedException( $"{path}: unsupported collision cache version {version}" );

			var entryOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian( header[0x10..] );
			var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( header[0x18..] );
			var nameOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian( header[0x1C..] );
			var nameSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( header[0x24..] );
			var maxCompressed = (int)BinaryPrimitives.ReadUInt32LittleEndian( header[0x28..] );
			var maxSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( header[0x2C..] );
			var checksum = BinaryPrimitives.ReadUInt64LittleEndian( header[0x30..] );

			if ( entryOffset + (long)count * 64 != length || nameOffset + nameSize != entryOffset )
				throw new InvalidDataException( $"{path}: inconsistent table layout" );

			var names = new byte[nameSize];
			var table = new byte[count * 64];
			RandomAccess.Read( handle, names, nameOffset );
			RandomAccess.Read( handle, table, entryOffset );

			var entries = new List<CollisionCacheEntry>( count );
			for ( var i = 0; i < count; i++ )
			{
				var e = table.AsSpan( i * 64, 64 );
				var start = (int)BinaryPrimitives.ReadUInt32LittleEndian( e );
				var end = Array.IndexOf( names, (byte)0, start );
				if ( end < 0 )
					throw new InvalidDataException( $"{path}: entry {i} name is not terminated" );

				var offset = (long)BinaryPrimitives.ReadUInt64LittleEndian( e[0x0C..] );
				var csize = (int)BinaryPrimitives.ReadUInt32LittleEndian( e[0x14..] );
				var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( e[0x18..] );
				if ( offset < 0x40 || offset + csize > nameOffset )
					throw new InvalidDataException( $"{path}: entry {i} points outside the payload area" );

				entries.Add( new CollisionCacheEntry(
					Encoding.Latin1.GetString( names, start, end - start ), offset, csize, size,
					BinaryPrimitives.ReadUInt64LittleEndian( e[0x1C..] ),
					BinaryPrimitives.ReadSingleLittleEndian( e[0x2C..] ), BinaryPrimitives.ReadSingleLittleEndian( e[0x30..] ),
					BinaryPrimitives.ReadSingleLittleEndian( e[0x34..] ), BinaryPrimitives.ReadSingleLittleEndian( e[0x38..] ),
					(CollisionKind)e[0x3C] ) );
			}

			return new CollisionCache( path, handle, entries, checksum, nameOffset, maxCompressed, maxSize );
		}
		catch
		{
			handle.Dispose();
			throw;
		}
	}

	/// <summary>The stored (zlib) bytes of an entry.</summary>
	public byte[] ReadCompressed( CollisionCacheEntry entry )
	{
		var data = new byte[entry.CompressedSize];
		if ( RandomAccess.Read( _handle, data, entry.Offset ) != data.Length )
			throw new InvalidDataException( $"{entry.Name}: truncated" );
		return data;
	}

	/// <summary>The inflated payload (parse it with <see cref="Tw3.Formats.CookedCollision.Parse"/>).</summary>
	public byte[] Read( CollisionCacheEntry entry )
	{
		var compressed = ReadCompressed( entry );
		var data = new byte[entry.Size];
		using var zlib = new ZLibStream( new MemoryStream( compressed ), CompressionMode.Decompress );
		zlib.ReadExactly( data );
		return data;
	}

	/// <summary>FNV-1a 64, the hash used for the entry hashes and the table checksum.</summary>
	public static ulong Fnv1a64( ReadOnlySpan<byte> data, ulong hash = 0xcbf29ce484222325 )
	{
		foreach ( var b in data )
			hash = (hash ^ b) * 0x100000001b3;
		return hash;
	}

	/// <summary>Recomputes the header checksum (FNV-1a 64 over the name table and the entry table).</summary>
	public ulong ComputeTableChecksum()
	{
		var length = RandomAccess.GetLength( _handle );
		var tables = new byte[length - NameOffset];
		RandomAccess.Read( _handle, tables, NameOffset );
		return Fnv1a64( tables );
	}

	public void Dispose() => _handle.Dispose();
}
