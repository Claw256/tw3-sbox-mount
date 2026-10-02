using System.Buffers.Binary;
using Tw3.CR2W;

namespace Tw3.Formats;

// Declared inside the namespace so they win over the engine's global Vector2/Vector3 when this file is linked into the mount.
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>One drawable piece of a mesh (an entry of <c>cookedData.renderChunks</c>).</summary>
/// <param name="LodMask">Bit n set = drawn in LOD n (1, 2, 4, 8).</param>
/// <param name="StreamOffsets">Byte offsets of the position, UV and normal/tangent streams inside the vertex buffer (0 for unused streams).</param>
/// <param name="IndexByteOffset">Byte offset of this chunk's u16 indices inside the index buffer (relative to its start).</param>
/// <param name="IsShadowOnly">True for the position-only entries that follow the real chunks.</param>
public sealed record MeshChunk( int LodMask, int[] StreamOffsets, int IndexByteOffset, int VertexCount, int IndexCount, int MaterialId, int Flags, bool IsShadowOnly );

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

		var mesh = Cr2wReader.ReadChunk( file, file.Chunks[0], out _ );
		var cooked = mesh.Get<Cr2wStruct>( "cookedData" ) ?? throw new InvalidDataException( "no cookedData" );

		// Skinned meshes (per-chunk vertexType, bone streams) use a different entry layout; they belong to the skinned-mesh phase.
		if ( mesh.Get<Cr2wArray>( "chunks" ) is { } packed && packed.Items.Any( c => c is Cr2wStruct s && (s.Get( "numBonesPerVertex" ) is not null || s.Get( "vertexType" ) is not null) ) )
			throw new NotSupportedException( "skinned mesh" );

		var renderChunks = cooked.Get<Cr2wArray>( "renderChunks" ) ?? throw new NotSupportedException( "no geometry (no renderChunks)" );
		var bytes = new byte[renderChunks.Items.Count];
		for ( var i = 0; i < bytes.Length; i++ )
			bytes[i] = (byte)((Cr2wScalar)renderChunks.Items[i]).Integer;

		var chunks = new List<MeshChunk>();
		if ( bytes.Length > 0 )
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
				var off = new[] { (int)BinaryPrimitives.ReadUInt32LittleEndian( e[2..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[6..] ), (int)BinaryPrimitives.ReadUInt32LittleEndian( e[10..] ) };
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

		return new W2Mesh( file, Vec( mesh.Get<Cr2wStruct>( "boundingBox" )?.Get<Cr2wStruct>( "Min" ) ), Vec( mesh.Get<Cr2wStruct>( "boundingBox" )?.Get<Cr2wStruct>( "Max" ) ),
			Vec( cooked.Get<Cr2wStruct>( "quantizationScale" ) ), Vec( cooked.Get<Cr2wStruct>( "quantizationOffset" ) ), lods, chunks, materials, bufferEntry,
			(int)Int( cooked, "vertexBufferSize" ), (int)Int( cooked, "indexBufferOffset" ), (int)Int( cooked, "indexBufferSize" ) );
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

		var posAt = chunk.StreamOffsets[0];
		for ( var i = 0; i < n; i++ )
		{
			var p = buffer.AsSpan( posAt + i * 8, 8 );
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
				tan[i] = Unpack1010102( BinaryPrimitives.ReadUInt32LittleEndian( buffer.AsSpan( nrmAt + i * 8 + 4 ) ) );
			}
		}

		var idx = new int[chunk.IndexCount];
		var idxAt = IndexBufferOffset + chunk.IndexByteOffset;
		for ( var i = 0; i < idx.Length; i++ )
			idx[i] = BinaryPrimitives.ReadUInt16LittleEndian( buffer.AsSpan( idxAt + i * 2 ) );

		var repaired = RepairNormals( pos, nrm, idx, chunk.IsShadowOnly );
		return new MeshGeometry { Positions = pos, Uvs = uv, Normals = nrm, Tangents = tan, Indices = idx, RepairedNormals = repaired };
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
