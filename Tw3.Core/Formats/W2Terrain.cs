using System.Buffers.Binary;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>One resolution level of a terrain tile: the deferred buffer entries (zero-based into <see cref="Cr2wFile.Buffers"/>) for height, control and colour maps.</summary>
/// <param name="ColorBuffer">Zero-based buffer entry of the BC1 colour map, or -1 when this level has none (the large levels of 512 and 1024 tiles).</param>
/// <param name="Resolution">Pixels per edge of the height and control maps (256, then 128).</param>
public sealed record TerrainLevel( int Resolution, int HeightBuffer, int ControlBuffer, int ColorBuffer );

/// <summary>
/// A cooked terrain tile (<c>.w2ter</c>, CTerrainTile). Layout verified on real files (see docs\FORMATS.md): the chunk has four properties, then a trailer
/// of u32 level count and, per level, three u16 buffer indices (height, control, colour; one-based like <see cref="Cr2wBuffer.Index"/>) and a u32 resolution,
/// then a u32 tile resolution. The maps sit in the deferred buffer files <c>&lt;tile path&gt;.&lt;n&gt;.buffer</c>.
/// Height and control maps are <c>Resolution</c> x <c>Resolution</c> little-endian u16, row-major; the colour map is BC1 of the same size.
/// </summary>
public sealed class W2Terrain
{
	public Cr2wFile File { get; }
	public int FileVersion { get; }
	public string CollisionType { get; }
	/// <summary>Smallest and largest u16 height value in the tile (stored as properties).</summary>
	public int MinHeightValue { get; }
	public int MaxHeightValue { get; }
	public IReadOnlyList<TerrainLevel> Levels { get; }
	public int TileResolution { get; }

	W2Terrain( Cr2wFile file, int version, string collision, int min, int max, List<TerrainLevel> levels, int tileRes )
	{
		File = file;
		FileVersion = version;
		CollisionType = collision;
		MinHeightValue = min;
		MaxHeightValue = max;
		Levels = levels;
		TileResolution = tileRes;
	}

	public static W2Terrain Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		if ( file.Chunks.Count != 1 || file.Chunks[0].TypeName != "CTerrainTile" )
			throw new InvalidDataException( "not a CTerrainTile" );

		var chunk = file.Chunks[0];
		var tile = Cr2wReader.ReadChunk( file, chunk, out var end );
		var version = (int)(tile.Get<Cr2wScalar>( "tileFileVersion" )?.Integer ?? throw new InvalidDataException( "no tileFileVersion" ));
		var collision = tile.Get<Cr2wScalar>( "collisionType" )?.Text ?? "";
		var min = (int)(tile.Get<Cr2wScalar>( "minHeightValue" )?.Integer ?? 0);
		var max = (int)(tile.Get<Cr2wScalar>( "maxHeightValue" )?.Integer ?? 0);

		var span = data.AsMemory( end, chunk.DataOffset + chunk.DataSize - end ).ToArray().AsSpan();
		if ( span.Length < 8 )
			throw new InvalidDataException( "terrain trailer too short" );

		var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( span );
		if ( count < 1 || count > 16 || span.Length != 8 + count * 10 )
			throw new InvalidDataException( $"unexpected terrain trailer: {span.Length} bytes, {count} levels" );

		var levels = new List<TerrainLevel>( count );
		var at = 4;
		for ( var i = 0; i < count; i++ )
		{
			var res = (int)BinaryPrimitives.ReadUInt32LittleEndian( span[(at + 6)..] );
			var level = new TerrainLevel( res, BinaryPrimitives.ReadUInt16LittleEndian( span[at..] ) - 1, BinaryPrimitives.ReadUInt16LittleEndian( span[(at + 2)..] ) - 1, BinaryPrimitives.ReadUInt16LittleEndian( span[(at + 4)..] ) - 1 );
			foreach ( var b in new[] { level.HeightBuffer, level.ControlBuffer, level.ColorBuffer } )
				if ( b >= file.Buffers.Count || b < (b == level.ColorBuffer ? -1 : 0) || (b >= 0 && file.Buffers[b].Index != b + 1) )
					throw new InvalidDataException( "terrain buffer index out of range" );
			if ( file.Buffers[level.HeightBuffer].MemorySize != res * res * 2 || file.Buffers[level.ControlBuffer].MemorySize != res * res * 2 || (level.ColorBuffer >= 0 && file.Buffers[level.ColorBuffer].MemorySize != res * res / 2) )
				throw new InvalidDataException( "terrain map size does not match its resolution" );
			levels.Add( level );
			at += 10;
		}

		return new W2Terrain( file, version, collision, min, max, levels, (int)BinaryPrimitives.ReadUInt32LittleEndian( span[at..] ) );
	}

	/// <summary>Path of a deferred buffer file for the given zero-based entry.</summary>
	public string BufferPath( string tilePath, int bufferEntry ) => $"{tilePath}.{File.Buffers[bufferEntry].Index}.buffer";

	/// <summary>Reads a res x res little-endian u16 map.</summary>
	public static ushort[] ReadU16Map( byte[] buffer, int resolution )
	{
		if ( buffer.Length != resolution * resolution * 2 )
			throw new InvalidDataException( "map buffer has the wrong size" );
		var map = new ushort[resolution * resolution];
		for ( var i = 0; i < map.Length; i++ )
			map[i] = BinaryPrimitives.ReadUInt16LittleEndian( buffer.AsSpan( i * 2 ) );
		return map;
	}
}


