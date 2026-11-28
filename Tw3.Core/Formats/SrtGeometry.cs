using System.Buffers.Binary;
using System.Text;

namespace Tw3.Formats;

// Declared inside the namespace so they win over the engine's global vector types when this file is linked into the mount.
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// SpeedTree vertex properties as numbered in the vertex declaration of a render state (<see cref="SrtRenderState"/>).
/// The numbering is read from the files: which numbers occur, how many components each uses and in which attribute.
/// The names are assumed from the component counts and values (position matches the tree bounds, normals are unit
/// length, texcoords lie in 0..1); see docs\SPEEDTREE.md for which readings were checked.
/// </summary>
public enum SrtVertexProperty
{
	Position = 0,
	DiffuseTexCoords = 1,
	Normal = 2,
	LodPosition = 3,
	GeometryTypeHint = 4,
	LeafCardCorner = 5,
	LeafCardLodScalar = 6,
	LeafCardSelfShadowOffset = 7,
	WindBranchData = 8,
	WindExtraData = 9,
	WindFlags = 10,
	LeafAnchorPoint = 11,
	BoneId = 12,
	BranchSeamDiffuse = 13,
	BranchSeamDetail = 14,
	DetailTexCoords = 15,
	Tangent = 16,
	LightmapTexCoords = 17,
	AmbientOcclusion = 18,
	/// <summary>Used in attribute slots as "no property" (padding component).</summary>
	Count = 19,
}

/// <summary>Component format of a vertex attribute or property: 0 = float32 (assumed, not seen), 1 = half float, 2 = unsigned byte (0..255 mapped to 0..1).</summary>
public enum SrtVertexFormat : byte { Float32 = 0, Half = 1, Byte = 2, Unused = 0xFF }

/// <summary>One of the 16 attribute slots of a vertex declaration (14 bytes in the file).</summary>
/// <param name="Stream">Byte 0; 0 in every used slot.</param>
/// <param name="Properties">Vertex property of each of the 4 components (<see cref="SrtVertexProperty.Count"/> = padding, 0xFF = unused slot).</param>
/// <param name="PropertyComponents">Which component of that property each component holds.</param>
/// <param name="Offsets">Byte offset of each component inside the vertex.</param>
public sealed record SrtVertexAttribute( byte Stream, SrtVertexFormat Format, byte[] Properties, byte[] PropertyComponents, byte[] Offsets )
{
	public bool IsUsed => Format != SrtVertexFormat.Unused;
}

/// <summary>Where one vertex property lives (13 bytes in the file): up to 4 components, each in an attribute slot at a byte offset.</summary>
public sealed record SrtVertexPropertyDecl( SrtVertexFormat Format, byte[] Attributes, byte[] AttributeComponents, byte[] Offsets )
{
	public bool IsPresent => Format != SrtVertexFormat.Unused;
	/// <summary>Number of components present (attribute byte != 0xFF).</summary>
	public int ComponentCount => Attributes.Count( a => a != 0xFF );
}

/// <summary>
/// A SpeedTree render state (material), 720 bytes in "SRT 07.0.0" files and 680 in the one "SRT 06.0.0" file. Only the texture
/// layers and the vertex declaration are decoded; the bytes between them (colours, lighting and wind switches; 165 in v7) are kept
/// raw in <see cref="Raw"/>.
/// </summary>
public sealed class SrtRenderState
{
	/// <summary>Layer names in slot order (SpeedTree 7 texture layers; names assumed from the file names they hold: *_n = normal, *_s = specular, *_det = detail).</summary>
	public static readonly string[] TextureLayerNames = { "diffuse", "normal", "detail", "detail_normal", "specular", "transmission", "aux0", "aux1" };

	/// <summary>Offset of the state inside the SRT blob.</summary>
	public int Offset { get; init; }
	/// <summary>The two u32 at offset 0: (1, index of the shader path string) in the first state of every sampled file, (empty-string index, 0) in the others.</summary>
	public uint Word0 { get; init; }
	public uint Word1 { get; init; }
	/// <summary>8 texture file names (bare file names such as "abies_bark.dds"; empty when the layer is unused). v6 has 6 layers; the last two are "" there.</summary>
	public required string[] Textures { get; init; }
	/// <summary>The 16 attribute slots; property numbers in them are the file's own numbering (see <see cref="RawProperties"/>).</summary>
	public required SrtVertexAttribute[] Attributes { get; init; }
	/// <summary>Indexed by <see cref="SrtVertexProperty"/> (19 entries); entries the file version does not map are unused.</summary>
	public required SrtVertexPropertyDecl[] Properties { get; init; }
	/// <summary>The property table in file order (19 entries in v7, 18 in v6, whose numbering differs; see <see cref="SrtGeometry.Version"/>).</summary>
	public required SrtVertexPropertyDecl[] RawProperties { get; init; }
	/// <summary>Bytes per vertex of draw calls using this state (garbage in the billboard states of trees without billboards).</summary>
	public int VertexSize { get; init; }
	/// <summary>The string at the end of the state (material description such as "Bark" or "Atlas"; empty in many states).</summary>
	public required string Description { get; init; }
	/// <summary>The whole 720-byte record, for inspecting the undecoded fields.</summary>
	public required byte[] Raw { get; init; }

	public SrtVertexPropertyDecl Property( SrtVertexProperty p ) => Properties[(int)p];
}

/// <summary>A draw call: a render state and a run of vertices and indices.</summary>
/// <param name="VertexOffset">Offset of the first vertex inside the SRT blob.</param>
/// <param name="IndexOffset">Offset of the first index inside the SRT blob.</param>
public sealed record SrtDrawCall( int RenderStateIndex, int VertexCount, int IndexCount, bool Indices32, int VertexOffset, int IndexOffset, byte PaddingByte1 );

public sealed record SrtLod( IReadOnlyList<SrtDrawCall> DrawCalls );

/// <summary>Collision capsule (two centres and a radius) with an optional user string.</summary>
public sealed record SrtCollisionObject( string UserString, Vector3 Center1, Vector3 Center2, float Radius );

/// <summary>Vertical (camera-facing, 360-degree) billboards and the cut-out polygon the billboard quad is trimmed to.</summary>
/// <param name="TexCoords">Per billboard image: (u, v, width, height) in the billboard atlas; width/height can be negative.</param>
/// <param name="CutoutVertices">Cut-out polygon in 0..1 billboard space.</param>
public sealed record SrtVerticalBillboards( float Width, float TopPos, float BottomPos, Vector4[] TexCoords, bool[] Rotated, Vector2[] CutoutVertices, ushort[] CutoutIndices );

/// <summary>The horizontal (top-down) billboard: present flag, 4 texcoord pairs and 4 corner positions.</summary>
public sealed record SrtHorizontalBillboard( bool Present, Vector2[] TexCoords, Vector3[] Positions );

/// <summary>
/// Geometry and materials of a SpeedTree 7 RT blob (the payload of a <see cref="SrtTree"/>). Layout (offsets relative to the blob):
/// <code>
/// 0x000 char[20] "SRT 07.0.0"            0x014 float3 min, float3 max (bounds)
/// 0x02C u32 lodEnabled (1) + float[4] LOD distances (high 3D, low 3D, billboard start, billboard end)
/// 0x040 wind parameters, 0x560 bytes, not decoded (kept as <see cref="WindRaw"/>)
/// 0x5A0 string table: u32 n, n x (u32 0, u32 byteLength), then the strings, each nul-terminated and padded to byteLength
/// ...   collision objects: u32 n, n x 36 bytes (u32 string, u32 0, float3 c1, float3 c2, float r)
/// ...   vertical billboards: float width, top, bottom, u32 n, n x float4 texcoords, n x u8 rotated (padded to 4),
///       u32 cutoutVertexCount, u32 cutoutIndexCount, float2[], u16[] (padded to 4)
/// ...   horizontal billboard: u32 present, float2[4] texcoords, float3[4] positions (84 bytes)
/// ...   user strings: 5 x u32 string index
/// ...   render states: u32 n3d, u32 0, then (2 x n3d + 2) x 720-byte states: n3d main-pass states, n3d depth/shadow-pass
///       states (diffuse only), then the billboard state for each of the two passes
/// ...   u32 string, u32 0 (meaning unknown; always the empty string)
/// ...   u32 lodCount, lodCount x 24 bytes (u32 drawCallCount, 20 bytes zero)
///       sum(drawCallCount) x 40-byte draw calls: u64 0, u32 renderState, u32 vertexCount, u64 0, u32 indexCount,
///       u8 indices32, 3 bytes padding (garbage), u64 0
/// ...   per draw call in order: vertexCount x renderState.VertexSize bytes, then the indices (u16 or u32) padded to 4.
///       The last index block ends exactly at the blob end.
/// </code>
/// Every string reference is a u32 index into the string table followed by a u32 0 (a 64-bit pointer slot).
/// Verified by sweep over every .srt in the install (Tw3.Tool srt-sweep); see docs\SPEEDTREE.md.
/// </summary>
public sealed class SrtGeometry
{
	const int WindOffset = 0x40, StateTexturesAt = 8, AttributeCount = 16, AttributeSize = 14, PropertySize = 13;

	/// <summary>Version-dependent offsets. <c>PropertyMap[file property] = SrtVertexProperty</c> (-1 = not mapped).</summary>
	sealed record Layout( int StringTable, int StateSize, int TextureCount, int AttributesAt, int PropertyCount, int[] PropertyMap );

	static readonly Layout V7 = new( 0x5A0, 720, 8, 0xED, 19, Enumerable.Range( 0, 19 ).ToArray() );

	// SRT 06.0.0 (one file in the install): the wind block is 20 bytes shorter, states are 680 bytes with 6 texture layers and
	// 18 properties numbered differently. Mapped by matching component count, format and attribute placement against v7:
	// 0 position, 1 LOD position, 3 texcoords, 15 normal, 16 tangent, 17 ambient occlusion, 7 wind branch data (4 halves, as in v7).
	// The others (2, 4, 5, 6, 8, 9, 12) are left unmapped (readable through RawProperties).
	static readonly Layout V6 = new( 0x58C, 680, 6, 0xD5, 18, [0, 3, -1, 1, -1, -1, -1, 8, -1, -1, -1, -1, -1, -1, -1, 2, 16, 18] );

	Layout layout = V7;

	readonly byte[] data;
	readonly int blob;

	public int BlobSize { get; }
	/// <summary>7 for "SRT 07.0.0" (545 files), 6 for "SRT 06.0.0" (1 file).</summary>
	public int Version { get; private set; }
	/// <summary>Size of one render state record (720 in v7, 680 in v6).</summary>
	public int RenderStateSize => layout.StateSize;
	public Vector3 BoundsMin { get; private set; }
	public Vector3 BoundsMax { get; private set; }
	public uint LodEnabled { get; private set; }
	/// <summary>High-detail 3D, low-detail 3D, billboard start and billboard end distances (SpeedTree LOD profile; reading assumed from values increasing in every file).</summary>
	public float[] LodDistances { get; private set; } = [];
	public byte[] WindRaw { get; private set; } = [];
	public List<string> Strings { get; } = new();
	public List<SrtCollisionObject> CollisionObjects { get; } = new();
	public SrtVerticalBillboards VerticalBillboards { get; private set; } = null!;
	public SrtHorizontalBillboard HorizontalBillboard { get; private set; } = null!;
	public string[] UserStrings { get; private set; } = [];
	/// <summary>Number of 3D (non-billboard) render states per pass; draw calls index the first block of this many.</summary>
	public int RenderStates3dCount { get; private set; }
	public List<SrtRenderState> RenderStates { get; } = new();
	public string TrailingString { get; private set; } = "";
	public List<SrtLod> Lods { get; } = new();
	/// <summary>Bytes between the end of the last index block and the end of the blob (0 when the layout fits).</summary>
	public int UnreadTail { get; private set; }

	SrtGeometry( byte[] data, int blob, int size )
	{
		this.data = data;
		this.blob = blob;
		BlobSize = size;
	}

	/// <summary>Parses the blob of a parsed tree.</summary>
	public static SrtGeometry Parse( SrtTree tree ) => Parse( tree.File.Data, tree.BlobOffset, tree.BlobSize );

	/// <summary>Parses the SRT blob at <paramref name="offset"/> (pointing at "SRT 07.0.0"). Throws <see cref="InvalidDataException"/> if the layout does not fit.</summary>
	public static SrtGeometry Parse( byte[] data, int offset, int size )
	{
		if ( offset < 0 || size < V7.StringTable + 4 || offset + size > data.Length )
			throw new InvalidDataException( "srt: blob too small" );
		var g = new SrtGeometry( data, offset, size );
		g.Read();
		return g;
	}

	ReadOnlySpan<byte> B => data.AsSpan( blob, BlobSize );

	void Need( int at, int count, string what )
	{
		if ( at < 0 || count < 0 || at + (long)count > BlobSize )
			throw new InvalidDataException( $"srt: {what} at 0x{at:X} (+{count}) past the blob end 0x{BlobSize:X}" );
	}

	uint U32( int at ) { Need( at, 4, "u32" ); return BinaryPrimitives.ReadUInt32LittleEndian( B[at..] ); }
	float F32( int at ) { Need( at, 4, "float" ); return BinaryPrimitives.ReadSingleLittleEndian( B[at..] ); }
	Vector3 V3( int at ) => new( F32( at ), F32( at + 4 ), F32( at + 8 ) );

	int Count( int at, int max, string what )
	{
		var n = U32( at );
		if ( n > (uint)max )
			throw new InvalidDataException( $"srt: {what} count {n} at 0x{at:X} is implausible" );
		return (int)n;
	}

	string StringRef( int at, string what )
	{
		var index = U32( at );
		var high = U32( at + 4 );
		if ( high != 0 )
			throw new InvalidDataException( $"srt: {what} string reference at 0x{at:X} has a non-zero high word {high}" );
		if ( index >= Strings.Count )
			throw new InvalidDataException( $"srt: {what} string index {index} >= {Strings.Count}" );
		return Strings[(int)index];
	}

	static int Align4( int v ) => (v + 3) & ~3;

	void Read()
	{
		var sig = Encoding.ASCII.GetString( B[..20] ).TrimEnd( '\0' );
		(Version, layout) = sig switch
		{
			"SRT 07.0.0" => (7, V7),
			"SRT 06.0.0" => (6, V6),
			_ => throw new InvalidDataException( $"srt: unknown signature '{sig}'" ),
		};
		var stringTable = layout.StringTable;
		BoundsMin = V3( 0x14 );
		BoundsMax = V3( 0x20 );
		LodEnabled = U32( 0x2C );
		LodDistances = [F32( 0x30 ), F32( 0x34 ), F32( 0x38 ), F32( 0x3C )];
		WindRaw = B.Slice( WindOffset, stringTable - WindOffset ).ToArray();

		// String table.
		var at = stringTable;
		var n = Count( at, 4096, "string" );
		at += 4;
		var lengths = new int[n];
		for ( var i = 0; i < n; i++ )
		{
			if ( U32( at ) != 0 )
				throw new InvalidDataException( $"srt: string table entry {i} has a non-zero first word" );
			lengths[i] = Count( at + 4, 1 << 16, "string length" );
			at += 8;
		}
		for ( var i = 0; i < n; i++ )
		{
			Need( at, lengths[i], "string" );
			var s = B.Slice( at, lengths[i] );
			var nul = s.IndexOf( (byte)0 );
			if ( nul < 0 )
				throw new InvalidDataException( $"srt: string {i} is not nul-terminated" );
			Strings.Add( Encoding.UTF8.GetString( s[..nul] ) );
			at += lengths[i];
		}
		if ( (at & 3) != 0 )
			throw new InvalidDataException( "srt: string table does not end 4-aligned" );

		// Collision objects.
		var nc = Count( at, 1024, "collision object" );
		at += 4;
		for ( var i = 0; i < nc; i++ )
		{
			CollisionObjects.Add( new SrtCollisionObject( StringRef( at, "collision" ), V3( at + 8 ), V3( at + 20 ), F32( at + 32 ) ) );
			at += 36;
		}

		// Vertical billboards and cut-out.
		var width = F32( at );
		var top = F32( at + 4 );
		var bottom = F32( at + 8 );
		var nb = Count( at + 12, 1024, "billboard" );
		at += 16;
		var tex = new Vector4[nb];
		for ( var i = 0; i < nb; i++, at += 16 )
			tex[i] = new Vector4( F32( at ), F32( at + 4 ), F32( at + 8 ), F32( at + 12 ) );
		Need( at, nb, "billboard rotation flags" );
		var rotated = new bool[nb];
		for ( var i = 0; i < nb; i++ )
		{
			var f = B[at + i];
			if ( f > 1 )
				throw new InvalidDataException( $"srt: billboard rotation flag {f}" );
			rotated[i] = f == 1;
		}
		at = Align4( at + nb );
		var ncv = Count( at, 4096, "cutout vertex" );
		var nci = Count( at + 4, 16384, "cutout index" );
		at += 8;
		var cutV = new Vector2[ncv];
		for ( var i = 0; i < ncv; i++, at += 8 )
			cutV[i] = new Vector2( F32( at ), F32( at + 4 ) );
		Need( at, nci * 2, "cutout indices" );
		var cutI = new ushort[nci];
		for ( var i = 0; i < nci; i++, at += 2 )
		{
			cutI[i] = BinaryPrimitives.ReadUInt16LittleEndian( B[at..] );
			if ( cutI[i] >= ncv )
				throw new InvalidDataException( $"srt: cutout index {cutI[i]} >= {ncv}" );
		}
		at = Align4( at );
		VerticalBillboards = new SrtVerticalBillboards( width, top, bottom, tex, rotated, cutV, cutI );

		// Horizontal billboard.
		var present = U32( at );
		if ( present > 1 )
			throw new InvalidDataException( $"srt: horizontal billboard flag {present}" );
		var htex = new Vector2[4];
		for ( var i = 0; i < 4; i++ )
			htex[i] = new Vector2( F32( at + 4 + 8 * i ), F32( at + 8 + 8 * i ) );
		var hpos = new Vector3[4];
		for ( var i = 0; i < 4; i++ )
			hpos[i] = V3( at + 36 + 12 * i );
		HorizontalBillboard = new SrtHorizontalBillboard( present == 1, htex, hpos );
		at += 84;

		// User strings (5 x u32 index).
		var user = new string[5];
		for ( var i = 0; i < 5; i++ )
		{
			var idx = U32( at + 4 * i );
			if ( idx >= Strings.Count )
				throw new InvalidDataException( $"srt: user string index {idx} >= {Strings.Count}" );
			user[i] = Strings[(int)idx];
		}
		UserStrings = user;
		at += 20;

		// Render states.
		RenderStates3dCount = Count( at, 256, "render state" );
		if ( U32( at + 4 ) != 0 )
			throw new InvalidDataException( "srt: render state count high word is not 0" );
		at += 8;
		var states = 2 * RenderStates3dCount + 2;
		for ( var i = 0; i < states; i++ )
		{
			RenderStates.Add( ReadState( at, i >= 2 * RenderStates3dCount ) );
			at += layout.StateSize;
		}
		TrailingString = StringRef( at, "after the render states" );
		at += 8;

		// LODs and draw calls.
		var nl = Count( at, 64, "LOD" );
		at += 4;
		var dcCounts = new int[nl];
		for ( var i = 0; i < nl; i++, at += 24 )
		{
			dcCounts[i] = Count( at, 1024, "draw call" );
			for ( var k = 4; k < 24; k += 4 )
				if ( U32( at + k ) != 0 )
					throw new InvalidDataException( $"srt: LOD {i} word {k / 4} is not 0" );
		}
		var raw = new List<(int rs, int nv, int ni, bool i32, byte pad)>();
		for ( var i = 0; i < dcCounts.Sum(); i++, at += 40 )
		{
			if ( U32( at ) != 0 || U32( at + 4 ) != 0 || U32( at + 16 ) != 0 || U32( at + 20 ) != 0 || U32( at + 32 ) != 0 || U32( at + 36 ) != 0 )
				throw new InvalidDataException( $"srt: draw call {i} pointer slots are not 0" );
			var rs = (int)U32( at + 8 );
			if ( rs >= RenderStates3dCount )
				throw new InvalidDataException( $"srt: draw call {i} render state {rs} >= {RenderStates3dCount}" );
			var nv = Count( at + 12, 1 << 22, "draw call vertex" );
			var ni = Count( at + 24, 1 << 24, "draw call index" );
			var flag = B[at + 28];
			if ( flag > 1 )
				throw new InvalidDataException( $"srt: draw call {i} 32-bit index flag {flag}" );
			raw.Add( (rs, nv, ni, flag == 1, B[at + 29]) );
		}

		// Vertex and index data, in draw call order.
		var calls = new List<SrtDrawCall>();
		foreach ( var (rs, nv, ni, i32, pad) in raw )
		{
			var vs = RenderStates[rs].VertexSize;
			var vAt = at;
			Need( at, nv * vs, "vertex data" );
			at += nv * vs;
			var iAt = at;
			Need( at, ni * (i32 ? 4 : 2), "index data" );
			at = Align4( at + ni * (i32 ? 4 : 2) );
			if ( at > BlobSize )
				throw new InvalidDataException( "srt: index padding past the blob end" );
			calls.Add( new SrtDrawCall( rs, nv, ni, i32, blob + vAt, blob + iAt, pad ) );
		}
		var c = 0;
		foreach ( var count in dcCounts )
		{
			Lods.Add( new SrtLod( calls.GetRange( c, count ) ) );
			c += count;
		}
		UnreadTail = BlobSize - at;
		if ( UnreadTail != 0 )
			throw new InvalidDataException( $"srt: {UnreadTail} bytes left after the last index block" );
	}

	SrtRenderState ReadState( int at, bool billboard )
	{
		Need( at, layout.StateSize, "render state" );
		var textures = new string[8];
		for ( var i = 0; i < 8; i++ )
			textures[i] = i < layout.TextureCount ? StringRef( at + StateTexturesAt + 8 * i, "texture" ) : "";

		var attrs = new SrtVertexAttribute[AttributeCount];
		for ( var i = 0; i < AttributeCount; i++ )
		{
			var a = B.Slice( at + layout.AttributesAt + AttributeSize * i, AttributeSize );
			attrs[i] = new SrtVertexAttribute( a[0], (SrtVertexFormat)a[1], a.Slice( 2, 4 ).ToArray(), a.Slice( 6, 4 ).ToArray(), a.Slice( 10, 4 ).ToArray() );
		}
		var propsAt = layout.AttributesAt + AttributeCount * AttributeSize;
		var rawProps = new SrtVertexPropertyDecl[layout.PropertyCount];
		for ( var i = 0; i < rawProps.Length; i++ )
		{
			var p = B.Slice( at + propsAt + PropertySize * i, PropertySize );
			rawProps[i] = new SrtVertexPropertyDecl( (SrtVertexFormat)p[0], p.Slice( 1, 4 ).ToArray(), p.Slice( 5, 4 ).ToArray(), p.Slice( 9, 4 ).ToArray() );
		}
		var unused = new SrtVertexPropertyDecl( SrtVertexFormat.Unused, [0xFF, 0xFF, 0xFF, 0xFF], [0xFF, 0xFF, 0xFF, 0xFF], [0, 0, 0, 0] );
		var props = Enumerable.Repeat( unused, (int)SrtVertexProperty.Count ).ToArray();
		for ( var i = 0; i < rawProps.Length; i++ )
			if ( layout.PropertyMap[i] >= 0 )
				props[layout.PropertyMap[i]] = rawProps[i];

		// The vertex size is one byte right after the property table (the next 3 bytes are 0 in 3D states, uninitialised memory
		// in the billboard states of trees without billboards); the description reference follows at the next 8-byte boundary.
		var vsAt = propsAt + layout.PropertyCount * PropertySize;
		Need( at + vsAt, 1, "vertex size" );
		var vs = (int)B[at + vsAt];
		if ( !billboard && vs == 0 )
			throw new InvalidDataException( "srt: 3D render state with vertex size 0" );
		var descAt = (vsAt + 1 + 7) & ~7;
		if ( descAt + 8 != layout.StateSize )
			throw new InvalidDataException( "srt: render state layout does not end at the description reference" );

		return new SrtRenderState
		{
			Offset = at,
			Word0 = U32( at ),
			Word1 = U32( at + 4 ),
			Textures = textures,
			Attributes = attrs,
			Properties = props,
			RawProperties = rawProps,
			VertexSize = vs,
			Description = StringRef( at + descAt, "render state description" ),
			Raw = B.Slice( at, layout.StateSize ).ToArray(),
		};
	}

	/// <summary>All draw calls of one LOD (0 = most detailed).</summary>
	public IReadOnlyList<SrtDrawCall> DrawCalls( int lod ) => Lods[lod].DrawCalls;

	/// <summary>The render state a draw call uses in the main pass.</summary>
	public SrtRenderState StateOf( SrtDrawCall dc ) => RenderStates[dc.RenderStateIndex];

	/// <summary>Index list of a draw call (indices are local to its vertices).</summary>
	public int[] ReadIndices( SrtDrawCall dc )
	{
		var r = new int[dc.IndexCount];
		var s = data.AsSpan( dc.IndexOffset );
		for ( var i = 0; i < r.Length; i++ )
			r[i] = dc.Indices32 ? (int)BinaryPrimitives.ReadUInt32LittleEndian( s[(4 * i)..] ) : BinaryPrimitives.ReadUInt16LittleEndian( s[(2 * i)..] );
		return r;
	}

	/// <summary>
	/// Reads one vertex property for every vertex of a draw call as 4 floats (missing components are 0). Half floats decode as IEEE half;
	/// bytes decode as b / 255. Returns null when the state does not declare the property.
	/// </summary>
	public Vector4[]? ReadProperty( SrtDrawCall dc, SrtVertexProperty property )
	{
		var state = StateOf( dc );
		var decl = state.Property( property );
		if ( !decl.IsPresent )
			return null;
		var r = new Vector4[dc.VertexCount];
		Span<float> c = stackalloc float[4];
		for ( var v = 0; v < dc.VertexCount; v++ )
		{
			var vb = data.AsSpan( dc.VertexOffset + v * state.VertexSize, state.VertexSize );
			for ( var k = 0; k < 4; k++ )
			{
				c[k] = 0;
				if ( decl.Attributes[k] == 0xFF )
					continue;
				int off = decl.Offsets[k];
				c[k] = decl.Format switch
				{
					SrtVertexFormat.Half => (float)BitConverter.UInt16BitsToHalf( BinaryPrimitives.ReadUInt16LittleEndian( vb[off..] ) ),
					SrtVertexFormat.Byte => vb[off] / 255f,
					SrtVertexFormat.Float32 => BinaryPrimitives.ReadSingleLittleEndian( vb[off..] ),
					_ => throw new InvalidDataException( $"srt: vertex format {decl.Format}" ),
				};
			}
			r[v] = new Vector4( c[0], c[1], c[2], c[3] );
		}
		return r;
	}

	/// <summary>
	/// Checks a state's vertex declaration (file numbering) for internal consistency: every used attribute component that names a property is
	/// mirrored by that property's entry (same attribute, component and offset), formats agree, and every component fits the vertex.
	/// Returns null when consistent, otherwise the first problem.
	/// </summary>
	public static string? CheckDeclaration( SrtRenderState s )
	{
		for ( var a = 0; a < s.Attributes.Length; a++ )
		{
			var at = s.Attributes[a];
			if ( !at.IsUsed )
				continue;
			if ( at.Stream != 0 )
				return $"attribute {a} stream {at.Stream}";
			var size = at.Format switch { SrtVertexFormat.Half => 2, SrtVertexFormat.Byte => 1, SrtVertexFormat.Float32 => 4, _ => -1 };
			if ( size < 0 )
				return $"attribute {a} format {(int)at.Format}";
			for ( var k = 0; k < 4; k++ )
			{
				if ( at.Offsets[k] + size > s.VertexSize )
					return $"attribute {a}.{k} offset {at.Offsets[k]} past vertex size {s.VertexSize}";
				var p = at.Properties[k];
				if ( p == s.RawProperties.Length || p == 0xFF )
					continue;
				if ( p > s.RawProperties.Length )
					return $"attribute {a}.{k} property {p}";
				var d = s.RawProperties[p];
				var pc = at.PropertyComponents[k];
				if ( pc > 3 || d.Attributes[pc] != a || d.AttributeComponents[pc] != k || d.Offsets[pc] != at.Offsets[k] || d.Format != at.Format )
					return $"attribute {a}.{k} -> property {p}.{pc} not mirrored";
			}
		}
		for ( var p = 0; p < s.RawProperties.Length; p++ )
		{
			var d = s.RawProperties[p];
			if ( !d.IsPresent )
				continue;
			for ( var k = 0; k < 4; k++ )
			{
				var a = d.Attributes[k];
				if ( a == 0xFF )
					continue;
				if ( a >= s.Attributes.Length || s.Attributes[a].Properties[d.AttributeComponents[k]] != p )
					return $"property {p}.{k} -> attribute {a} not mirrored";
			}
		}
		return null;
	}
}
