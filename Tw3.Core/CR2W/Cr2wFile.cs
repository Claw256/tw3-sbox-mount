using System.Buffers.Binary;
using System.Text;

namespace Tw3.CR2W;

public sealed record Cr2wChunk( string TypeName, ushort Flags, uint ParentId, int DataOffset, int DataSize );

/// <summary>An imported (referenced) resource: its depot path, class name and flags.</summary>
public sealed record Cr2wImport( string Path, string ClassName, ushort Flags );

/// <summary>A buffer table entry. Deferred buffers live in a separate "<mesh path>.<Index>.buffer" file, embedded ones inside this file at <see cref="Offset"/>.</summary>
public sealed record Cr2wBuffer( uint Flags, int Index, int Offset, int DiskSize, int MemorySize, uint Crc );

/// <summary>One serialized property: its name, type name and the raw value bytes (without the size prefix).</summary>
public sealed record Cr2wProperty( string Name, string TypeName, int Offset, int Size )
{
	public ReadOnlySpan<byte> Value( byte[] file ) => file.AsSpan( Offset, Size );
}

/// <summary>
/// A cooked CR2W container (Witcher 3 resource, version 163+). Layout, verified on real files:
/// "CR2W", then a 36-byte header (version, flags, timestamp u64, build, fileSize, bufferSize, crc, chunkCount), then ten
/// 12-byte table headers (offset, count, crc): 0 strings (byte blob), 1 names (8 bytes each: string offset, hash),
/// 2 imports, 3 properties, 4 chunks (24 bytes each), 5 buffers, 6 embedded files.
/// Name index 0 is the empty name; type and property names are indices into the names table.
/// </summary>
public sealed class Cr2wFile
{
	public const int HeaderSize = 4 + 36 + 10 * 12;
	const int ChunkEntrySize = 24;

	public byte[] Data { get; }
	public uint Version { get; }
	public IReadOnlyList<string> Names { get; }
	public IReadOnlyList<Cr2wChunk> Chunks { get; }
	public IReadOnlyList<Cr2wImport> Imports { get; }
	public IReadOnlyList<Cr2wBuffer> Buffers { get; }

	Cr2wFile( byte[] data, uint version, List<string> names, List<Cr2wChunk> chunks, List<Cr2wImport> imports, List<Cr2wBuffer> buffers )
	{
		Data = data;
		Version = version;
		Names = names;
		Chunks = chunks;
		Imports = imports;
		Buffers = buffers;
	}

	public static bool IsCr2w( ReadOnlySpan<byte> data ) => data.Length >= HeaderSize && data[..4].SequenceEqual( "CR2W"u8 );

	public static Cr2wFile Parse( byte[] data )
	{
		if ( !IsCr2w( data ) )
			throw new InvalidDataException( "Not a CR2W file" );

		var version = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( 4 ) );
		var fileSize = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( 0x18 ) );
		if ( fileSize != data.Length && fileSize > data.Length )
			throw new InvalidDataException( $"CR2W header says {fileSize} bytes, file has {data.Length}" );

		(int offset, int count) Table( int index )
		{
			var at = 0x28 + index * 12;
			return ((int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) ), (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at + 4 ) ));
		}

		var strings = Table( 0 );
		var nameTable = Table( 1 );
		var chunkTable = Table( 4 );

		var names = new List<string>( nameTable.count );
		for ( var i = 0; i < nameTable.count; i++ )
		{
			var stringOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( nameTable.offset + i * 8 ) );
			var start = strings.offset + stringOffset;
			var end = Array.IndexOf( data, (byte)0, start );
			names.Add( Encoding.Latin1.GetString( data, start, end - start ) );
		}

		var chunks = new List<Cr2wChunk>( chunkTable.count );
		for ( var i = 0; i < chunkTable.count; i++ )
		{
			var e = data.AsSpan( chunkTable.offset + i * ChunkEntrySize, ChunkEntrySize );
			var typeId = BinaryPrimitives.ReadUInt16LittleEndian( e );
			chunks.Add( new Cr2wChunk(
				names[typeId],
				BinaryPrimitives.ReadUInt16LittleEndian( e[2..] ),
				BinaryPrimitives.ReadUInt32LittleEndian( e[4..] ),
				(int)BinaryPrimitives.ReadUInt32LittleEndian( e[12..] ),
				(int)BinaryPrimitives.ReadUInt32LittleEndian( e[8..] ) ) );
		}

		var importTable = Table( 2 );
		var imports = new List<Cr2wImport>( importTable.count );
		for ( var i = 0; i < importTable.count; i++ )
		{
			var e = data.AsSpan( importTable.offset + i * 8, 8 );
			var start = strings.offset + (int)BinaryPrimitives.ReadUInt32LittleEndian( e );
			var end = Array.IndexOf( data, (byte)0, start );
			imports.Add( new Cr2wImport( Encoding.Latin1.GetString( data, start, end - start ), names[BinaryPrimitives.ReadUInt16LittleEndian( e[4..] )], BinaryPrimitives.ReadUInt16LittleEndian( e[6..] ) ) );
		}

		var bufferTable = Table( 5 );
		var buffers = new List<Cr2wBuffer>( bufferTable.count );
		for ( var i = 0; i < bufferTable.count; i++ )
		{
			var e = data.AsSpan( bufferTable.offset + i * 24, 24 );
			buffers.Add( new Cr2wBuffer( BinaryPrimitives.ReadUInt32LittleEndian( e ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[4..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[8..] ),
				(int)BinaryPrimitives.ReadUInt32LittleEndian( e[12..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[16..] ), BinaryPrimitives.ReadUInt32LittleEndian( e[20..] ) ) );
		}

		return new Cr2wFile( data, version, names, chunks, imports, buffers );
	}

	/// <summary>
	/// Reads a chunk's property list. Chunk data starts with one leading byte; each property is
	/// nameIndex u16, typeIndex u16, size u32 (counting itself), value. A name index of 0 ends the list.
	/// </summary>
	/// <param name="endOffset">File offset just after the terminator.</param>
	public List<Cr2wProperty> ReadProperties( Cr2wChunk chunk, out int endOffset )
	{
		var props = new List<Cr2wProperty>();
		var at = chunk.DataOffset + 1;
		var limit = chunk.DataOffset + chunk.DataSize;

		while ( true )
		{
			if ( at + 2 > limit )
				throw new InvalidDataException( $"{chunk.TypeName}: property list runs past its chunk" );

			var nameId = BinaryPrimitives.ReadUInt16LittleEndian( Data.AsSpan( at ) );
			if ( nameId == 0 )
			{
				endOffset = at + 2;
				return props;
			}

			var typeId = BinaryPrimitives.ReadUInt16LittleEndian( Data.AsSpan( at + 2 ) );
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( Data.AsSpan( at + 4 ) );
			if ( size < 4 || at + 4 + size > limit )
				throw new InvalidDataException( $"{chunk.TypeName}: bad property size {size} at {at}" );

			props.Add( new Cr2wProperty( Names[nameId], Names[typeId], at + 8, size - 4 ) );
			at += 4 + size;
		}
	}
}
