using System.Buffers.Binary;
using System.Text;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>
/// A SpeedTree tree resource (.srt): a CR2W file whose single chunk is a CSRTBaseTree with no properties.
/// Everything is in the chunk trailer: <c>u32 blobSize</c>, then <c>blobSize</c> bytes of SpeedTree RT data.
/// The blob starts with a 20-byte nul-padded version string ("SRT 07.0.0"), then the tree bounds as two
/// float3 (min, max), then a u32 that is 1 in every file (read as the SpeedTree "LOD enabled" flag by
/// <see cref="SrtGeometry"/>, which decodes the rest of the blob: strings, billboards, render states, LODs, draw calls, vertices).
/// Verified by sweep over all 546 .srt (Tw3.Tool foliage srt-sweep): blobSize equals the bytes left after
/// the u32 in every file, the signature is "SRT 07.0.0" in every file, the bounds are finite and
/// min &lt;= max in every component in every file. The reading of the six floats as a bounding box is
/// inferred from their values (centred on the origin, tree-shaped extents), not independently verified.
/// </summary>
public sealed class SrtTree
{
	public Cr2wFile File { get; }
	/// <summary>The version string up to the first nul, e.g. "SRT 07.0.0".</summary>
	public string Signature { get; }
	/// <summary>Smallest corner of the tree bounds (SpeedTree units, metres in practice; assumed).</summary>
	public (float X, float Y, float Z) BoundsMin { get; }
	/// <summary>Largest corner of the tree bounds.</summary>
	public (float X, float Y, float Z) BoundsMax { get; }
	/// <summary>The u32 after the bounds (1 in all 546 files; the LOD-enabled flag, see <see cref="SrtGeometry.LodEnabled"/>).</summary>
	public uint TrailerWord { get; }
	/// <summary>Offset of the SpeedTree blob inside <see cref="Cr2wFile.Data"/> (right after the u32 size).</summary>
	public int BlobOffset { get; }
	public int BlobSize { get; }

	SrtTree( Cr2wFile file, string signature, (float, float, float) min, (float, float, float) max, uint word, int blobOffset, int blobSize )
	{
		File = file;
		Signature = signature;
		BoundsMin = min;
		BoundsMax = max;
		TrailerWord = word;
		BlobOffset = blobOffset;
		BlobSize = blobSize;
	}

	/// <summary>Decodes the geometry and materials of the blob (see <see cref="SrtGeometry"/>).</summary>
	public SrtGeometry ReadGeometry() => SrtGeometry.Parse( this );

	/// <summary>Width (X), depth (Y) and height (Z) of the tree bounds.</summary>
	public (float X, float Y, float Z) Extent => (BoundsMax.X - BoundsMin.X, BoundsMax.Y - BoundsMin.Y, BoundsMax.Z - BoundsMin.Z);

	public static SrtTree Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		if ( file.Chunks.Count < 1 || file.Chunks[0].TypeName != "CSRTBaseTree" )
			throw new InvalidDataException( "not a CSRTBaseTree" );

		var chunk = file.Chunks[0];
		Cr2wReader.ReadChunk( file, chunk, out var end );
		var limit = chunk.DataOffset + chunk.DataSize;
		if ( limit - end < 4 )
			throw new InvalidDataException( "srt: no blob size word" );

		var blobSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( end ) );
		var blobOffset = end + 4;
		if ( blobSize != limit - blobOffset )
			throw new InvalidDataException( $"srt: blob size {blobSize} but {limit - blobOffset} bytes left" );
		if ( blobSize < 0x30 )
			throw new InvalidDataException( "srt: blob shorter than its header" );

		var nul = Array.IndexOf( data, (byte)0, blobOffset, 20 );
		var signature = Encoding.ASCII.GetString( data, blobOffset, nul < 0 ? 20 : nul - blobOffset );

		var b = data.AsSpan( blobOffset );
		var min = (BinaryPrimitives.ReadSingleLittleEndian( b[0x14..] ), BinaryPrimitives.ReadSingleLittleEndian( b[0x18..] ), BinaryPrimitives.ReadSingleLittleEndian( b[0x1C..] ));
		var max = (BinaryPrimitives.ReadSingleLittleEndian( b[0x20..] ), BinaryPrimitives.ReadSingleLittleEndian( b[0x24..] ), BinaryPrimitives.ReadSingleLittleEndian( b[0x28..] ));
		var word = BinaryPrimitives.ReadUInt32LittleEndian( b[0x2C..] );

		foreach ( var v in new[] { min.Item1, min.Item2, min.Item3, max.Item1, max.Item2, max.Item3 } )
			if ( !float.IsFinite( v ) )
				throw new InvalidDataException( "srt: non-finite bounds" );
		if ( min.Item1 > max.Item1 || min.Item2 > max.Item2 || min.Item3 > max.Item3 )
			throw new InvalidDataException( "srt: bounds min > max" );

		return new SrtTree( file, signature, min, max, word, blobOffset, blobSize );
	}
}
