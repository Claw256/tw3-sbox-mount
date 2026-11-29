using System.Buffers.Binary;
using Tw3.CR2W;

namespace Tw3.Formats;

// Declared inside the namespace so they win over the engine's global Vector2/Vector3 when this file is linked into the mount.
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>One drawable piece of a mesh (an entry of <c>cookedData.renderChunks</c>).</summary>
/// <param name="LodMask">Bit n set = drawn in LOD n (1, 2, 4, 8).</param>
/// <param name="StreamOffsets">Byte offsets of the position, UV and normal/tangent streams inside the vertex buffer (0 for unused streams).</param>
/// <param name="IndexByteOffset">Byte offset of this chunk's u16 indices inside the index buffer (relative to its start).</param>
/// <param name="IsShadowOnly">True for the position-only entries that follow the real chunks.</param>
/// <param name="IsSkinned">True for skinned chunks: stream 0 holds 16 bytes per vertex (u16x4 position, four bone ids, four weights) and a fourth stream follows the normals.</param>
/// <param name="FirstEntryByte">Skinned entries only: byte 0 of the entry, which is 3 in nearly every chunk and is not the LOD mask there (meaning unknown).</param>
public sealed record MeshChunk( int LodMask, int[] StreamOffsets, int IndexByteOffset, int VertexCount, int IndexCount, int MaterialId, int Flags, bool IsShadowOnly, bool IsSkinned = false, int FirstEntryByte = 0 );

/// <summary>Where a mesh material points: a chunk of the same file (a CMaterialInstance) or an imported resource path.</summary>
public sealed record MaterialRef( int ChunkIndex, string? ImportPath );

/// <summary>Decoded geometry of one chunk. Positions are in mesh space (model units are metres).</summary>
public sealed class MeshGeometry
{
	public required Vector3[] Positions { get; init; }
	public required Vector2[] Uvs { get; init; }
	public required Vector3[] Normals { get; init; }
	public required Vector3[] Tangents { get; init; }
	public required int[] Indices { get; init; }
	/// <summary>Vertices whose normal was rebuilt from the geometry (zero stored normal, or a position-only chunk).</summary>
	public int RepairedNormals { get; init; }
	/// <summary>Skinned chunks only: four bone slots per vertex (indices into <see cref="W2Mesh.BoneNames"/>) and their weights, which sum to 1.</summary>
	public byte[]? BoneIndices { get; init; }
	public float[]? BoneWeights { get; init; }
	/// <summary>
	/// Per vertex, the sign the engine multiplies cross( normal, tangent ) by to get the bitangent, from the 2-bit w of the stored tangent word: <c>-1</c> when it is 0 (the engine's default for a vertex
	/// built without one) and <c>+1</c> when it is 3. The bit flags a mirrored UV island: the stored tangent follows dP/du in both cases and the bit tells which way the bitangent goes. Its meaning was
	/// measured, not documented: over 583 static meshes it agrees with the handedness of the UV mapping in 89 % to 95 % of the triangles (98 % by area for props), and the game's own
	/// shaders read it, so the mount follows the data. Null for position-only chunks.
	/// </summary>
	public float[]? TangentSigns { get; init; }
	/// <summary>Stream 3 (when present): four RGBA8 bytes per vertex (COLOR0 vertex colour).</summary>
	public byte[]? Colors { get; init; }
	/// <summary>Stream 3 (when present): second UV channel (UV1).</summary>
	public Vector2[]? Uvs1 { get; init; }
}

/// <summary>
/// A cooked static <c>.w2mesh</c> (CMesh). Layout verified on real files (see docs\FORMATS.md): <c>cookedData</c> carries the quantization box,
/// the buffer sizes and <c>renderChunks</c>, a byte array of one 37-byte entry per chunk behind a one-byte count; the vertex and index data sit in the
/// deferred buffer file <c>&lt;mesh path&gt;.&lt;n&gt;.buffer</c>.
/// </summary>
public sealed class W2Mesh
{
	const int EntrySize = 37;

	public Cr2wFile File { get; }
	public Vector3 BoundsMin { get; }
	public Vector3 BoundsMax { get; }
	public Vector3 QuantizationScale { get; }
	public Vector3 QuantizationOffset { get; }
	public IReadOnlyList<float> LodDistances { get; }
	public IReadOnlyList<MeshChunk> Chunks { get; }
	public IReadOnlyList<MaterialRef> Materials { get; }
	/// <summary>Index into <see cref="Cr2wFile.Buffers"/> (zero-based) of the geometry buffer, or -1.</summary>
	public int GeometryBufferEntry { get; }
	public int VertexBufferSize { get; }
	public int IndexBufferOffset { get; }
	public int IndexBufferSize { get; }

	W2Mesh( Cr2wFile file, Vector3 bmin, Vector3 bmax, Vector3 qscale, Vector3 qoffset, List<float> lods, List<MeshChunk> chunks, List<MaterialRef> materials, int bufferEntry, int vsize, int ioffset, int isize )
	{
		File = file;
		BoundsMin = bmin;
		BoundsMax = bmax;
		QuantizationScale = qscale;
		QuantizationOffset = qoffset;
		LodDistances = lods;
		Chunks = chunks;
		Materials = materials;
		GeometryBufferEntry = bufferEntry;
		VertexBufferSize = vsize;
		IndexBufferOffset = ioffset;
		IndexBufferSize = isize;
	}

	public static W2Mesh Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		if ( file.Chunks.Count == 0 || file.Chunks[0].TypeName != "CMesh" )
			throw new InvalidDataException( "not a CMesh" );

		var mesh = Cr2wReader.ReadChunk( file, file.Chunks[0], out var end );
		var cooked = mesh.Get<Cr2wStruct>( "cookedData" ) ?? throw new InvalidDataException( "no cookedData" );

		// Skinned meshes carry a per-chunk vertexType / numBonesPerVertex and use their own entry layout (four stream offsets) and a bone trailer.
		var skinned = mesh.Get<Cr2wArray>( "chunks" ) is { } packed && packed.Items.Any( c => c is Cr2wStruct s && (s.Get( "numBonesPerVertex" ) is not null || s.Get( "vertexType" ) is not null) );

		var renderChunks = cooked.Get<Cr2wArray>( "renderChunks" ) ?? throw new NotSupportedException( "no geometry (no renderChunks)" );
		var bytes = new byte[renderChunks.Items.Count];
		for ( var i = 0; i < bytes.Length; i++ )
			bytes[i] = (byte)((Cr2wScalar)renderChunks.Items[i]).Integer;

		var chunks = new List<MeshChunk>();
		if ( skinned )
		{
			// One count byte, then 37-byte entries: byte 0 (3 almost always), four stream offsets (u32), a vertex format id at 21 (5 = skinned with a fourth stream, 4 = skinned without one (offset 0), both with 16-byte positions; 3 = plain, 8-byte positions:
			// a skinned mesh can mix both), index byte offset at 22, vertex count (u16) at 27, index count (u32) at 29, material at 33.
			if ( bytes.Length == 0 || (bytes.Length - 1) % EntrySize != 0 || bytes[0] != (bytes.Length - 1) / EntrySize )
				throw new InvalidDataException( $"skinned renderChunks has an unexpected length: {bytes.Length} bytes" );

			var shadowOnly = false;
			for ( var i = 0; i < bytes[0]; i++ )
			{
				var e = bytes.AsSpan( 1 + i * EntrySize, EntrySize );
				var off = new[] { (int)BinaryPrimitives.ReadUInt32LittleEndian( e[1..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[5..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[9..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[13..] ) };
				if ( off[1] == 0 && off[2] == 0 )
					shadowOnly = true;

				// The LOD mask of a skinned entry is its last byte (1, 2, 4, ...), not byte 0.
				chunks.Add( new MeshChunk( e[36], off, (int)BinaryPrimitives.ReadUInt32LittleEndian( e[22..] ), BinaryPrimitives.ReadUInt16LittleEndian( e[27..] ),
					(int)BinaryPrimitives.ReadUInt32LittleEndian( e[29..] ), e[33], BinaryPrimitives.ReadUInt16BigEndian( e[34..] ), shadowOnly, e[21] is 4 or 5, e[0] ) );
			}
		}
		else if ( bytes.Length > 0 )
		{
			// Two framings occur: entries from byte 0, or a one-byte entry count first. Both end with one extra byte, so the length tells them apart.
			var body = bytes.Length - 1;
			int start, count;
			if ( body % EntrySize == 0 ) { start = 0; count = body / EntrySize; }
			else if ( (body - 1) % EntrySize == 0 && bytes[0] == (body - 1) / EntrySize ) { start = 1; count = bytes[0]; }
			else throw new InvalidDataException( $"renderChunks has an unexpected length: {bytes.Length} bytes" );

			var shadowOnly = false;
			for ( var i = 0; i < count; i++ )
			{
				var e = bytes.AsSpan( start + i * EntrySize, EntrySize );
				var off = new[] { (int)BinaryPrimitives.ReadUInt32LittleEndian( e[2..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[6..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[10..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[14..] ) };
				var flags = BinaryPrimitives.ReadUInt16BigEndian( e[35..] );
				// Shadow-only entries come after all real chunks and have only a position stream.
				if ( off[1] == 0 && off[2] == 0 )
					shadowOnly = true;

				chunks.Add( new MeshChunk( e[0], off, (int)BinaryPrimitives.ReadUInt32LittleEndian( e[23..] ), BinaryPrimitives.ReadUInt16LittleEndian( e[28..] ),
					(int)BinaryPrimitives.ReadUInt32LittleEndian( e[30..] ), e[34], flags, shadowOnly ) );
			}
		}

		var lods = new List<float>();
		if ( cooked.Get<Cr2wArray>( "renderLODs" ) is { } lodArray )
			foreach ( var item in lodArray.Items )
				lods.Add( (float)((Cr2wScalar)item).Real );

		var materials = new List<MaterialRef>();
		if ( mesh.Get<Cr2wArray>( "materials" ) is { } materialArray )
		{
			foreach ( var item in materialArray.Items )
			{
				var h = (int)((Cr2wScalar)item).Integer;
				if ( h > 0 ) materials.Add( new MaterialRef( h - 1, null ) );
				else if ( h < 0 && -h <= file.Imports.Count ) materials.Add( new MaterialRef( -1, file.Imports[-h - 1].Path ) );
				else materials.Add( new MaterialRef( -1, null ) );
			}
		}

		var bufferEntry = -1;
		if ( cooked.Get( "renderBuffer" ) is Cr2wScalar rb )
		{
			var n = (int)rb.Integer;
			if ( n >= 1 && n <= file.Buffers.Count ) bufferEntry = n - 1;
		}

		var result = new W2Mesh( file, Vec( mesh.Get<Cr2wStruct>( "boundingBox" )?.Get<Cr2wStruct>( "Min" ) ), Vec( mesh.Get<Cr2wStruct>( "boundingBox" )?.Get<Cr2wStruct>( "Max" ) ),
			Vec( cooked.Get<Cr2wStruct>( "quantizationScale" ) ), Vec( cooked.Get<Cr2wStruct>( "quantizationOffset" ) ), lods, chunks, materials, bufferEntry,
			(int)Int( cooked, "vertexBufferSize" ), (int)Int( cooked, "indexBufferOffset" ), (int)Int( cooked, "indexBufferSize" ) );

		if ( skinned )
		{
			// A few meshes carry numBonesPerVertex but no bones (plain chunks, format id 2 or 3); they have no trailer.
			var positions = cooked.Get<Cr2wArray>( "bonePositions" )?.Items.Cast<Cr2wStruct>().Select( Vec ).ToList() ?? new List<Vector3>();
			if ( positions.Count > 0 )
				result.ReadBoneTrailer( file, file.Chunks[0], end, positions );
		}

		return result;
	}

	/// <summary>Reads a block header (compressed-int count) at <paramref name="at"/>, checks the count, and moves past the block's <paramref name="unit"/> bytes per entry. <paramref name="dataAt"/> is where its data starts.</summary>
	static bool Block( ReadOnlySpan<byte> t, ref int at, int unit, Func<int, bool> accept, out int dataAt )
	{
		dataAt = 0;
		if ( at >= t.Length )
			return false;

		var count = t[at] & 0x3F;
		var next = at + 1;
		if ( (t[at] & 0x40) != 0 )
		{
			if ( next >= t.Length )
				return false;
			count |= (t[next] & 0x7F) << 6;
			if ( (t[next++] & 0x80) != 0 )
				return false;
		}

		dataAt = next;
		if ( !accept( count ) || (long)next + (long)count * unit > t.Length )
			return false;

		at = next + count * unit;
		return true;
	}

	/// <summary>Bone names (the mesh's bone list; the bone ids in the vertices index it). Empty for static meshes.</summary>
	public IReadOnlyList<string> BoneNames { get; private set; } = Array.Empty<string>();
	/// <summary>Per bone: the inverse bind matrix (row-vector convention, as <see cref="Matrix4x4"/>), which maps a bind-pose mesh-space point into the bone's local space.</summary>
	public IReadOnlyList<Matrix4x4> InverseBind { get; private set; } = Array.Empty<Matrix4x4>();
	/// <summary>Per bone: its bind-pose position in mesh space (<c>cookedData.bonePositions</c>).</summary>
	public IReadOnlyList<Vector3> BonePositions { get; private set; } = Array.Empty<Vector3>();
	public bool IsSkinned => Chunks.Any( c => c.IsSkinned );

	/// <summary>
	/// The bytes after the CMesh properties of a skinned mesh (verified on all skinned meshes): a short header of varying length, then four blocks, each a count byte
	/// followed by the data for that many bones: u16 name-table indices, 64-byte inverse bind matrices, one float per bone and one u32 per bone (a permutation, meaning unknown).
	/// The last block can hold fewer entries than there are bones, so the header is found by scanning: the first three blocks must carry the bone count and the fourth must end exactly at the chunk end.
	/// </summary>
	void ReadBoneTrailer( Cr2wFile file, Cr2wChunk chunk, int end, List<Vector3> positions )
	{
		var n = positions.Count;
		var t = file.Data.AsSpan( end, chunk.DataOffset + chunk.DataSize - end );

		var namesAt = -1;
		var matricesAt = -1;
		for ( var h = 0; h < Math.Min( 128, t.Length ) && namesAt < 0 && n > 0; h++ )
		{
			// Each block: a compressed-int count, then the data. Counts of 64 or more take two bytes (low 6 bits, then the rest), so a count of 81 reads 51 01.
			var pos = h;
			if ( !Block( t, ref pos, 2, c => c == n, out var nameData ) || !Block( t, ref pos, 64, c => c == n, out var matrixData ) || !Block( t, ref pos, 4, c => c == n, out _ ) || !Block( t, ref pos, 4, c => c <= n, out _ ) || pos != t.Length )
				continue;

			namesAt = nameData;
			matricesAt = matrixData;
		}

		if ( namesAt < 0 )
			throw new InvalidDataException( $"skinned mesh trailer does not match its {n} bones ({t.Length} bytes)" );

		var names = new string[n];
		for ( var i = 0; i < n; i++ )
		{
			var index = BinaryPrimitives.ReadUInt16LittleEndian( t[(namesAt + 2 * i)..] );
			names[i] = index < file.Names.Count ? file.Names[index] : throw new InvalidDataException( $"bone name index {index} is out of range" );
		}

		var matrices = new Matrix4x4[n];
		var at = matricesAt;
		for ( var i = 0; i < n; i++ )
		{
			var f = new float[16];
			for ( var k = 0; k < 16; k++ )
				f[k] = BitConverter.ToSingle( t[(at + i * 64 + k * 4)..] );
			matrices[i] = new Matrix4x4( f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12], f[13], f[14], f[15] );
		}

		BoneNames = names;
		InverseBind = matrices;
		BonePositions = positions;
	}

	static long Int( Cr2wStruct s, string name ) => (s.Get( name ) as Cr2wScalar)?.Integer ?? 0;

	static Vector3 Vec( Cr2wStruct? s )
	{
		static float F( Cr2wStruct? v, string n ) => v?.Get( n ) is Cr2wScalar c ? (float)c.Real : 0;
		return new Vector3( F( s, "X" ), F( s, "Y" ), F( s, "Z" ) );
	}

	/// <summary>The depot path of the geometry buffer for a mesh stored at <paramref name="meshPath"/>, or null if the mesh has none.</summary>
	public string? BufferPath( string meshPath ) =>
		GeometryBufferEntry < 0 ? null : $"{meshPath}.{File.Buffers[GeometryBufferEntry].Index}.buffer";

	/// <summary>Decodes one chunk from the geometry buffer: u16x4 positions (scaled into the quantization box), half UVs, 10:10:10:2 normals and tangents, u16 indices.</summary>
	public MeshGeometry Decode( MeshChunk chunk, byte[] buffer )
	{
		var n = chunk.VertexCount;
		var pos = new Vector3[n];
		var uv = new Vector2[n];
		var nrm = new Vector3[n];
		var tan = new Vector3[n];
		var tangentSigns = chunk.IsShadowOnly ? null : new float[n];

		var posAt = chunk.StreamOffsets[0];
		var stride = chunk.IsSkinned ? 16 : 8;
		var boneIds = chunk.IsSkinned ? new byte[n * 4] : null;
		var boneWeights = chunk.IsSkinned ? new float[n * 4] : null;
		for ( var i = 0; i < n; i++ )
		{
			var p = buffer.AsSpan( posAt + i * stride, stride );
			if ( boneIds is not null && boneWeights is not null )
			{
				// Bytes 8-11 are four bone ids, 12-15 their weights (0-255, summing to about 255; normalized here).
				var sum = p[12] + p[13] + p[14] + p[15];
				for ( var k = 0; k < 4; k++ )
				{
					boneIds[i * 4 + k] = p[8 + k];
					boneWeights[i * 4 + k] = sum > 0 ? p[12 + k] / (float)sum : (k == 0 ? 1 : 0);
				}
			}

			pos[i] = new Vector3(
				BinaryPrimitives.ReadUInt16LittleEndian( p ) / 65535f * QuantizationScale.X + QuantizationOffset.X,
				BinaryPrimitives.ReadUInt16LittleEndian( p[2..] ) / 65535f * QuantizationScale.Y + QuantizationOffset.Y,
				BinaryPrimitives.ReadUInt16LittleEndian( p[4..] ) / 65535f * QuantizationScale.Z + QuantizationOffset.Z );
		}

		if ( !chunk.IsShadowOnly )
		{
			var uvAt = chunk.StreamOffsets[1];
			var nrmAt = chunk.StreamOffsets[2];
			for ( var i = 0; i < n; i++ )
			{
				var t = buffer.AsSpan( uvAt + i * 4, 4 );
				uv[i] = new Vector2( (float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( t ) ), (float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( t[2..] ) ) );
				nrm[i] = Unpack1010102( BinaryPrimitives.ReadUInt32LittleEndian( buffer.AsSpan( nrmAt + i * 8 ) ) );
				var tangentWord = BinaryPrimitives.ReadUInt32LittleEndian( buffer.AsSpan( nrmAt + i * 8 + 4 ) );
				tan[i] = Unpack1010102( tangentWord );
				tangentSigns![i] = (tangentWord >> 30) >= 2 ? 1f : -1f;
			}
		}

		byte[]? colors = null;
		Vector2[]? uv1 = null;
		if ( !chunk.IsShadowOnly && chunk.StreamOffsets.Length > 3 && chunk.StreamOffsets[3] > 0 && chunk.StreamOffsets[3] + n * 8 <= buffer.Length )
		{
			colors = new byte[n * 4];
			uv1 = new Vector2[n];
			var extAt = chunk.StreamOffsets[3];
			for ( var i = 0; i < n; i++ )
			{
				var ext = buffer.AsSpan( extAt + i * 8, 8 );
				colors[i * 4] = ext[0];
				colors[i * 4 + 1] = ext[1];
				colors[i * 4 + 2] = ext[2];
				colors[i * 4 + 3] = ext[3];
				uv1[i] = new Vector2(
					(float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( ext[4..] ) ),
					(float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( ext[6..] ) ) );
			}
		}

		var idx = new int[chunk.IndexCount];
		var idxAt = IndexBufferOffset + chunk.IndexByteOffset;
		for ( var i = 0; i < idx.Length; i++ )
			idx[i] = BinaryPrimitives.ReadUInt16LittleEndian( buffer.AsSpan( idxAt + i * 2 ) );

		var repaired = RepairNormals( pos, nrm, idx, chunk.IsShadowOnly );
		return new MeshGeometry { Positions = pos, Uvs = uv, Normals = nrm, Tangents = tan, Indices = idx, RepairedNormals = repaired, BoneIndices = boneIds, BoneWeights = boneWeights, TangentSigns = tangentSigns, Colors = colors, Uvs1 = uv1 };
	}

	/// <summary>
	/// Some vertices (about 2,800 meshes, e.g. foliage-like or merged parts) carry a zero or marker normal, and position-only meshes carry none at all.
	/// Those are rebuilt from the triangles around the vertex (area-weighted); the orientation is taken from the vertices that do have a good normal.
	/// Returns how many vertices were rebuilt. Why the stored normal is zero there is not established.
	/// </summary>
	static int RepairNormals( Vector3[] pos, Vector3[] nrm, int[] idx, bool noNormals )
	{
		var bad = new bool[nrm.Length];
		var badCount = 0;
		for ( var i = 0; i < nrm.Length; i++ )
		{
			bad[i] = noNormals || MathF.Abs( nrm[i].Length() - 1 ) > 0.1f;
			if ( bad[i] ) badCount++;
		}

		if ( badCount == 0 )
			return 0;

		var accum = new Vector3[nrm.Length];
		for ( var t = 0; t + 2 < idx.Length; t += 3 )
		{
			int a = idx[t], b = idx[t + 1], c = idx[t + 2];
			var face = Vector3.Cross( pos[b] - pos[a], pos[c] - pos[a] );
			accum[a] += face;
			accum[b] += face;
			accum[c] += face;
		}

		// Winding: which way does the triangle's cross product point relative to the stored (good) normals?
		float agree = 0;
		for ( var i = 0; i < nrm.Length; i++ )
			if ( !bad[i] ) agree += Vector3.Dot( accum[i], nrm[i] );
		var sign = agree < 0 ? -1f : 1f;

		for ( var i = 0; i < nrm.Length; i++ )
		{
			if ( !bad[i] )
				continue;

			nrm[i] = accum[i].LengthSquared() > 1e-12f ? Vector3.Normalize( accum[i] * sign ) : new Vector3( 0, 0, 1 );
		}

		return badCount;
	}

	static Vector3 Unpack1010102( uint v ) => new(
		(v & 0x3FF) / 1023f * 2 - 1,
		((v >> 10) & 0x3FF) / 1023f * 2 - 1,
		((v >> 20) & 0x3FF) / 1023f * 2 - 1 );
}
