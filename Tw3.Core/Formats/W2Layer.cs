using System.Buffers.Binary;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>One resource record of a <see cref="SectorData"/>: a local-space bounding box and the path hash (FNV-1a 64 of the lower-case backslash depot path).</summary>
public sealed record SectorResource( float MinX, float MinY, float MinZ, float MaxX, float MaxY, float MaxZ, ulong Hash );

/// <summary>
/// One object entry of a <see cref="SectorData"/>: the 24-byte table row plus its slice of the data block.
/// Object types seen over all 10,046 sector chunks (1,486,000+ objects; sizes are the data lengths): 1 = mesh instance (64 bytes, resource is a .w2mesh),
/// 2 = second entry for a static mesh, 76 bytes (same transform and resource as a type 1 object; inferred to be the physics/collision instance),
/// 3 = decal (76 bytes, resource is an .xbm texture, an RGBA colour at data offset 60), 4 = dimmer (68), 5 = light (116), 6 = light variant (128),
/// 7 = mesh instance with extra data (96, .w2mesh), 10 = particle system (68, resource is a .w2p). Types 1, 2, 3, 7 and 10 (verified) carry a 3x3 matrix
/// (row-vector convention: world = local * M + t, scale folded into the rows) at data offsets 0..35, the translation at 36..47 and a resource index (u16, into
/// <see cref="SectorData.Resources"/>, never 0) at data offset 56. The row position (<see cref="X"/>, <see cref="Y"/>, <see cref="Z"/>) is the world position of
/// the resource's bounding-box centre for most objects. <see cref="Param"/> is a per-object value (30, 80, 100, 120, ...; probably a streaming/draw distance).
/// </summary>
public sealed record SectorObject( byte Type, byte Flags, ushort Param, uint DataOffset, uint Extra, float X, float Y, float Z, byte[] Data )
{
	public bool HasTransform => Type is 1 or 2 or 3 or 7 or 10;

	public bool HasResource => Type is 1 or 2 or 3 or 7 or 10;

	/// <summary>Index into the sector's resource list (record 0 is the null record, so valid indices start at 1).</summary>
	public int ResourceIndex => HasResource ? BinaryPrimitives.ReadUInt16LittleEndian( Data.AsSpan( 56 ) ) : 0;

	/// <summary>The nine matrix floats, row major (row 0 = image of the local X axis).</summary>
	public float[] Matrix3()
	{
		var m = new float[9];
		for ( var i = 0; i < 9; i++ )
			m[i] = BinaryPrimitives.ReadSingleLittleEndian( Data.AsSpan( i * 4 ) );
		return m;
	}

	public (float X, float Y, float Z) Translation => (BinaryPrimitives.ReadSingleLittleEndian( Data.AsSpan( 36 ) ), BinaryPrimitives.ReadSingleLittleEndian( Data.AsSpan( 40 ) ), BinaryPrimitives.ReadSingleLittleEndian( Data.AsSpan( 44 ) ));
}

/// <summary>
/// The packed object block of a layer (CSectorData, the chunk with no property list that a CLayer's sectorData handle points at). Layout, verified on real files
/// (see docs): after the chunk's leading byte and empty property list comes u8 version (8), u32 size (counts itself, equals the bytes to the end of the chunk),
/// a compressed int R (resource count, record 0 is an all-zero null record), R x 32-byte resource records (6 floats bounding box, u64 path hash),
/// a compressed int N (object count), N x 24-byte object rows (u8 type, u8 flags, u16 param, u32 data offset, u32 extra, float3 position),
/// a compressed int D and D bytes of per-object data (an object's data runs from its offset to the next object's offset).
/// A compressed int is one or more bytes: low 6 bits are the first value bits, bit 6 means another byte follows (7 more bits each), bit 7 of the first byte is a sign.
/// </summary>
public sealed class SectorData
{
	public byte Version { get; init; }
	public List<SectorResource> Resources { get; } = [];
	public List<SectorObject> Objects { get; } = [];

	/// <summary>Reads the chunk's sector data. Throws <see cref="InvalidDataException"/> if the layout does not fit.</summary>
	public static SectorData Parse( Cr2wFile file, Cr2wChunk chunk )
	{
		Cr2wReader.ReadChunk( file, chunk, out var start );
		var limit = chunk.DataOffset + chunk.DataSize;
		return Parse( file.Data, start, limit );
	}

	public static SectorData Parse( byte[] d, int at, int limit )
	{
		if ( at + 5 > limit )
			throw new InvalidDataException( "sector data too short" );

		var version = d[at];
		var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( at + 1 ) );
		if ( at + 1 + size != limit )
			throw new InvalidDataException( $"sector data size {size} does not match the chunk ({limit - at - 1})" );

		var result = new SectorData { Version = version };
		at += 5;

		var resourceCount = ReadCompressed( d, ref at, limit );
		if ( resourceCount < 0 || at + resourceCount * 32L > limit )
			throw new InvalidDataException( "bad resource count" );

		for ( var i = 0; i < resourceCount; i++ )
		{
			var s = d.AsSpan( at, 32 );
			result.Resources.Add( new SectorResource( F( s, 0 ), F( s, 4 ), F( s, 8 ), F( s, 12 ), F( s, 16 ), F( s, 20 ), BinaryPrimitives.ReadUInt64LittleEndian( s[24..] ) ) );
			at += 32;
		}

		var objectCount = ReadCompressed( d, ref at, limit );
		if ( objectCount < 0 || at + objectCount * 24L > limit )
			throw new InvalidDataException( "bad object count" );

		var rows = at;
		at += objectCount * 24;
		var dataSize = ReadCompressed( d, ref at, limit );
		if ( dataSize < 0 || at + dataSize != limit )
			throw new InvalidDataException( $"data block size {dataSize} does not end at the chunk end ({limit - at} left)" );

		for ( var i = 0; i < objectCount; i++ )
		{
			var r = d.AsSpan( rows + i * 24, 24 );
			var offset = BinaryPrimitives.ReadUInt32LittleEndian( r[4..] );
			var next = i + 1 < objectCount ? BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( rows + (i + 1) * 24 + 4 ) ) : (uint)dataSize;
			if ( next < offset || next > dataSize )
				throw new InvalidDataException( $"object {i} data range {offset}..{next} is not monotonic" );

			result.Objects.Add( new SectorObject( r[0], r[1], BinaryPrimitives.ReadUInt16LittleEndian( r[2..] ), offset, BinaryPrimitives.ReadUInt32LittleEndian( r[8..] ),
				F( r, 12 ), F( r, 16 ), F( r, 20 ), d.AsSpan( at + (int)offset, (int)(next - offset) ).ToArray() ) );
		}

		return result;
	}

	static float F( ReadOnlySpan<byte> s, int o ) => BinaryPrimitives.ReadSingleLittleEndian( s[o..] );

	/// <summary>Reads a CR2W compressed integer (see class remarks) and advances <paramref name="at"/>.</summary>
	public static int ReadCompressed( byte[] d, ref int at, int limit )
	{
		if ( at >= limit )
			throw new InvalidDataException( "compressed int past the end" );

		var b = d[at++];
		var negative = (b & 0x80) != 0;
		var value = b & 0x3F;
		if ( (b & 0x40) != 0 )
		{
			var shift = 6;
			while ( true )
			{
				if ( at >= limit )
					throw new InvalidDataException( "compressed int past the end" );

				var n = d[at++];
				value |= (n & 0x7F) << shift;
				shift += 7;
				if ( (n & 0x80) == 0 )
					break;
			}
		}

		return negative ? -value : value;
	}
}

/// <summary>
/// A RED engine transform as stored in EngineTransform properties: translation in metres (X east, Y north, Z up), rotation as three angles in degrees and scale.
/// Verified on 12,500 entity/sector-object pairs: rotation slot 0 is roll about the Y axis, slot 1 is pitch about the X axis, slot 2 is yaw about the Z axis, and the
/// rotation matrix in the row-vector convention is Ry( roll ) * Rx( pitch ) * Rz( yaw ), with Rz = [c s 0; -s c 0; 0 0 1], Rx = [1 0 0; 0 c s; 0 -s c], Ry = [c 0 -s; 0 1 0; s 0 c].
/// Missing parts of an EngineTransform mean zero translation, zero rotation and scale 1.
/// </summary>
public readonly record struct RedTransform( float X, float Y, float Z, float Roll, float Pitch, float Yaw, float ScaleX, float ScaleY, float ScaleZ )
{
	public static RedTransform Identity => new( 0, 0, 0, 0, 0, 0, 1, 1, 1 );

	/// <summary>Row-major 3x3 (scale folded into the rows, like the sector data matrices: M = diag( scale ) * Ry * Rx * Rz) followed by the translation: 12 floats.</summary>
	public float[] ToMatrix()
	{
		static float[] Mul( float[] a, float[] b )
		{
			var r = new float[9];
			for ( var i = 0; i < 3; i++ )
				for ( var j = 0; j < 3; j++ )
					r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
			return r;
		}

		var (sr, cr) = MathF.SinCos( Roll * MathF.PI / 180 );
		var (sp, cp) = MathF.SinCos( Pitch * MathF.PI / 180 );
		var (sy, cy) = MathF.SinCos( Yaw * MathF.PI / 180 );
		var m = Mul( Mul( [cr, 0, -sr, 0, 1, 0, sr, 0, cr], [1, 0, 0, 0, cp, sp, 0, -sp, cp] ), [cy, sy, 0, -sy, cy, 0, 0, 0, 1] );
		for ( var j = 0; j < 3; j++ )
		{
			m[j] *= ScaleX;
			m[3 + j] *= ScaleY;
			m[6 + j] *= ScaleZ;
		}

		return [.. m, X, Y, Z];
	}

	/// <summary>Combines a child's local 12-float matrix with its parent's (world = local * parent): 12 floats.</summary>
	public static float[] Combine( float[] local, float[] parent )
	{
		var r = new float[12];
		for ( var i = 0; i < 3; i++ )
			for ( var j = 0; j < 3; j++ )
				r[i * 3 + j] = local[i * 3] * parent[j] + local[i * 3 + 1] * parent[3 + j] + local[i * 3 + 2] * parent[6 + j];
		for ( var j = 0; j < 3; j++ )
			r[9 + j] = local[9] * parent[j] + local[10] * parent[3 + j] + local[11] * parent[6 + j] + parent[9 + j];
		return r;
	}

	internal static RedTransform Read( Cr2wStruct? owner )
	{
		var t = owner?.Get<Cr2wStruct>( "transform" );
		if ( t is null )
			return Identity;

		static float[] Triple( Cr2wArray? a, float fill ) => a is { Items.Count: 3 } ? [.. a.Items.Select( v => (float)((Cr2wScalar)v).Real )] : [fill, fill, fill];
		var tr = Triple( t.Get<Cr2wArray>( "translation" ), 0 );
		var ro = Triple( t.Get<Cr2wArray>( "rotation" ), 0 );
		var sc = Triple( t.Get<Cr2wArray>( "scale" ), 1 );
		return new RedTransform( tr[0], tr[1], tr[2], ro[0], ro[1], ro[2], sc[0], sc[1], sc[2] );
	}
}

/// <summary>A component of a layer entity: a child chunk of the entity (parent id = entity chunk id) or a chunk of the entity's embedded streamingDataBuffer.</summary>
public sealed class LayerComponent
{
	public string TypeName { get; init; } = "";
	public string Name { get; init; } = "";
	public string Guid { get; init; } = "";
	/// <summary>Transform relative to the entity (identity when the property is absent, which is what streamed mesh components look like: their placement is in the layer's sector data).</summary>
	public RedTransform Local { get; init; } = RedTransform.Identity;
	/// <summary>Depot path of the mesh (property "mesh") for mesh components, or the resource of a few other component types; null otherwise.</summary>
	public string? Mesh { get; init; }
	public bool Embedded { get; init; }
	/// <summary>The component chunk could not be read with the typed reader (seen in streaming buffers of older CR2W versions, e.g. version 156).</summary>
	public bool Unreadable { get; init; }
}

/// <summary>An entity placed in a layer (a CEntity or subclass chunk listed in the CLayer's entities array).</summary>
public sealed class LayerEntity
{
	public int ChunkIndex { get; init; }
	public string TypeName { get; init; } = "";
	public string Guid { get; init; } = "";
	public RedTransform Transform { get; init; } = RedTransform.Identity;
	/// <summary>Depot path of the .w2ent template (property "template", an import); null for entities that carry their components in the layer itself.</summary>
	public string? Template { get; init; }
	public byte StreamingDistance { get; init; }
	public List<string> Tags { get; } = [];
	public List<LayerComponent> Components { get; } = [];
	/// <summary>Chunk ids (1-based) of the components listed in the entity's trailer; equals the child chunks (verified over all layers).</summary>
	public List<int> TrailerComponentIds { get; } = [];
	/// <summary>True when the trailer (8 bytes, compressed count, u32 ids) lists exactly the entity's child chunks; false for classes with class specific bytes before the list.</summary>
	public bool TrailerMatches { get; set; }
}

/// <summary>
/// A layer file (.w2l, CR2W): chunk 0 is the CLayer (entities array of chunk ids, sectorData handle, a name count), followed by the entity chunks, each followed by its component
/// chunks (parent id = entity chunk id), and for most layers a final CSectorData chunk with the packed static objects (<see cref="SectorData"/>).
/// An entity chunk is: properties (transform, guid, template, streamingDataBuffer, ...), then a trailer of 8 bytes, a compressed int n, n u32 component chunk ids and class specific bytes.
/// All positions are world coordinates in metres (X east, Y north, Z up; verified against the terrain bounds), entities are not nested, components are relative to their entity.
/// </summary>
public sealed class W2Layer
{
	public List<LayerEntity> Entities { get; } = [];
	public SectorData? Sector { get; private set; }
	public int ChunkCount { get; private set; }
	public Dictionary<string, int> ChunkTypes { get; } = [];

	public static W2Layer Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var layer = new W2Layer { ChunkCount = file.Chunks.Count };
		var chunks = file.Chunks;
		foreach ( var c in chunks )
			layer.ChunkTypes[c.TypeName] = layer.ChunkTypes.GetValueOrDefault( c.TypeName ) + 1;

		var layerChunk = chunks.Select( ( c, i ) => (c, i) ).FirstOrDefault( x => x.c.TypeName == "CLayer" );
		if ( layerChunk.c is null )
			throw new InvalidDataException( "no CLayer chunk" );

		var root = Cr2wReader.ReadChunk( file, layerChunk.c, out _ );
		var ids = root.Get<Cr2wArray>( "entities" )?.Items.OfType<Cr2wScalar>().Select( s => (int)s.Integer ).ToList() ?? [];
		if ( root.Get<Cr2wScalar>( "sectorData" ) is { Integer: > 0 } sd )
			layer.Sector = SectorData.Parse( file, chunks[(int)sd.Integer - 1] );

		var children = new Dictionary<int, List<int>>();
		for ( var i = 0; i < chunks.Count; i++ )
		{
			if ( chunks[i].ParentId == 0 )
				continue;
			if ( !children.TryGetValue( (int)chunks[i].ParentId, out var list ) )
				children[(int)chunks[i].ParentId] = list = [];
			list.Add( i );
		}

		foreach ( var id in ids )
		{
			var index = id - 1;
			var c = chunks[index];
			var s = Cr2wReader.ReadChunk( file, c, out var end );
			var template = s.Get( "template" ) is Cr2wScalar { Integer: < 0 } th && -th.Integer <= file.Imports.Count ? file.Imports[(int)(-th.Integer - 1)].Path : null;
			var entity = new LayerEntity
			{
				ChunkIndex = index,
				TypeName = c.TypeName,
				Guid = s.Get<Cr2wScalar>( "guid" )?.Text ?? "",
				Transform = RedTransform.Read( s ),
				Template = template,
				StreamingDistance = (byte)(s.Get<Cr2wScalar>( "streamingDistance" )?.Integer ?? 0),
			};

			foreach ( var tag in s.Get<Cr2wArray>( "tags" )?.Items.OfType<Cr2wScalar>() ?? [] )
				entity.Tags.Add( tag.Text ?? "" );

			// Trailer: 8 bytes, compressed count, u32 chunk ids.
			var limit = c.DataOffset + c.DataSize;
			var at = end + 8;
			// Classes with extra serialized state (CBeehiveEntity, W3Herb, ...) put class specific bytes first, so the ids are only trusted when they equal the child chunks.
			var childList = children.GetValueOrDefault( id ) ?? [];
			try
			{
				var n = SectorData.ReadCompressed( data, ref at, limit );
				var listed = new List<int>();
				for ( var k = 0; k < n && at + 4 <= limit; k++, at += 4 )
					listed.Add( (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) ) );
				if ( listed.Count == n && listed.Select( x => x - 1 ).Order().SequenceEqual( childList ) )
				{
					entity.TrailerComponentIds.AddRange( listed );
					entity.TrailerMatches = true;
				}
			}
			catch ( InvalidDataException )
			{
			}

			foreach ( var ci in childList )
			{
				var cs = Cr2wReader.ReadChunk( file, chunks[ci], out _ );
				entity.Components.Add( ReadComponent( file, chunks[ci], cs, false ) );
			}

			// Components streamed with the entity: an embedded CR2W whose chunks are components (their placement is in the sector data or relative to the entity).
			if ( s.Get<Cr2wBlob>( "streamingDataBuffer" ) is { Bytes.Length: > 0 } blob && Cr2wFile.IsCr2w( blob.Bytes ) )
			{
				var emb = Cr2wFile.Parse( blob.Bytes );
				foreach ( var ec in emb.Chunks )
				{
					try { entity.Components.Add( ReadComponent( emb, ec, Cr2wReader.ReadChunk( emb, ec, out _ ), true ) ); }
					catch ( InvalidDataException ) { entity.Components.Add( new LayerComponent { TypeName = ec.TypeName, Embedded = true, Unreadable = true } ); }
				}
			}

			layer.Entities.Add( entity );
		}

		return layer;
	}

	static LayerComponent ReadComponent( Cr2wFile file, Cr2wChunk chunk, Cr2wStruct s, bool embedded )
	{
		string? Path( string prop ) => s.Get( prop ) is Cr2wScalar { Integer: < 0 } h && -h.Integer <= file.Imports.Count ? file.Imports[(int)(-h.Integer - 1)].Path : null;
		return new LayerComponent
		{
			TypeName = chunk.TypeName,
			Name = s.Get<Cr2wScalar>( "name" )?.Text ?? "",
			Guid = s.Get<Cr2wScalar>( "guid" )?.Text ?? "",
			Local = RedTransform.Read( s ),
			Mesh = Path( "mesh" ),
			Embedded = embedded,
		};
	}
}

/// <summary>One foliage instance of a <see cref="W2FoliageCell"/>: world position in metres, uniform scale and the cosine and sine of the yaw (rotation about Z).</summary>
public readonly record struct FoliageInstance( float X, float Y, float Z, float Scale, float CosYaw, float SinYaw )
{
	/// <summary>Yaw in degrees (atan2( sin, cos )); the same positive direction as the Z rotation of an EngineTransform (assumed from the matching sign convention, not verified against a rendered tree).</summary>
	public float YawDegrees => MathF.Atan2( SinYaw, CosYaw ) * 180 / MathF.PI;
}

/// <summary>
/// A foliage cell file (.flyr, CFoliageResource): a 64 m square cell named after its minimum corner (foliage_{x}_{y}.flyr, e.g. foliage_-1024.00_-256.00.flyr).
/// Properties: bbox (the instances' bounds), gridbbox (the cell rectangle, 64 x 64 m), version (3). Then the trailer: compressed int T (tree types), T x { i32 import reference
/// (negative n = import n, a .srt SpeedTree), compressed int count, count x 24 bytes (x, y, z, scale, cos yaw, sin yaw as floats) }, then a second section of the same shape.
/// </summary>
public sealed class W2FoliageCell
{
	public (float X, float Y, float Z) BoundsMin { get; init; }
	public (float X, float Y, float Z) BoundsMax { get; init; }
	public (float X, float Y) CellMin { get; init; }
	public (float X, float Y) CellMax { get; init; }
	public uint Version { get; init; }
	/// <summary>First section: trees and bushes (.srt).</summary>
	public List<(string Tree, List<FoliageInstance> Instances)> Trees { get; } = [];
	/// <summary>Second section, same record layout: grass and ground cover (.srt under environment\vegetation\grass in the file seen).</summary>
	public List<(string Tree, List<FoliageInstance> Instances)> Grass { get; } = [];
	public int InstanceCount => Trees.Sum( t => t.Instances.Count ) + Grass.Sum( t => t.Instances.Count );

	public static W2FoliageCell Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var chunk = file.Chunks[0];
		var s = Cr2wReader.ReadChunk( file, chunk, out var at );
		static (float, float, float) V( Cr2wStruct? v ) => (v?.Get<Cr2wScalar>( "X" ) is { } x ? (float)x.Real : 0, v?.Get<Cr2wScalar>( "Y" ) is { } y ? (float)y.Real : 0, v?.Get<Cr2wScalar>( "Z" ) is { } z ? (float)z.Real : 0);
		var bb = s.Get<Cr2wStruct>( "bbox" );
		var gb = s.Get<Cr2wStruct>( "gridbbox" );
		var cell = new W2FoliageCell
		{
			BoundsMin = V( bb?.Get<Cr2wStruct>( "Min" ) ), BoundsMax = V( bb?.Get<Cr2wStruct>( "Max" ) ),
			CellMin = (V( gb?.Get<Cr2wStruct>( "Min" ) ).Item1, V( gb?.Get<Cr2wStruct>( "Min" ) ).Item2), CellMax = (V( gb?.Get<Cr2wStruct>( "Max" ) ).Item1, V( gb?.Get<Cr2wStruct>( "Max" ) ).Item2),
			Version = (uint)(s.Get<Cr2wScalar>( "version" )?.Integer ?? 0),
		};

		var limit = chunk.DataOffset + chunk.DataSize;
		ReadSection( file, data, ref at, limit, cell.Trees );
		ReadSection( file, data, ref at, limit, cell.Grass );
		if ( at != limit )
			throw new InvalidDataException( $"foliage cell: {limit - at} bytes left" );

		return cell;
	}

	static void ReadSection( Cr2wFile file, byte[] data, ref int at, int limit, List<(string Tree, List<FoliageInstance> Instances)> into )
	{
		var types = SectorData.ReadCompressed( data, ref at, limit );
		for ( var t = 0; t < types; t++ )
		{
			var h = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( at ) );
			at += 4;
			if ( h >= 0 || -h > file.Imports.Count )
				throw new InvalidDataException( $"bad tree import reference {h}" );

			var count = SectorData.ReadCompressed( data, ref at, limit );
			if ( count < 0 || at + count * 24L > limit )
				throw new InvalidDataException( "bad instance count" );

			var list = new List<FoliageInstance>( count );
			for ( var i = 0; i < count; i++, at += 24 )
			{
				var sp = data.AsSpan( at, 24 );
				list.Add( new FoliageInstance( BinaryPrimitives.ReadSingleLittleEndian( sp ), BinaryPrimitives.ReadSingleLittleEndian( sp[4..] ), BinaryPrimitives.ReadSingleLittleEndian( sp[8..] ),
					BinaryPrimitives.ReadSingleLittleEndian( sp[12..] ), BinaryPrimitives.ReadSingleLittleEndian( sp[16..] ), BinaryPrimitives.ReadSingleLittleEndian( sp[20..] ) ) );
			}

			into.Add( (file.Imports[-h - 1].Path, list) );
		}
	}
}

/// <summary>Where a <see cref="PlacementRow"/> comes from.</summary>
public enum PlacementSource
{
	/// <summary>An object row of the layer's CSectorData (types 1, 2, 3, 7, 10).</summary>
	SectorObject,
	/// <summary>A mesh component of the .w2ent template a layer entity instantiates (after include and appearance resolution).</summary>
	TemplateComponent,
	/// <summary>A mesh component stored in the layer itself, for an entity without template (child chunk or streamingDataBuffer).</summary>
	LayerComponent,
}

/// <summary>
/// One placed resource in world space: <see cref="Matrix"/> maps the resource's local space to the world (12 floats: 3x3 rows with scale folded in, row-vector convention, then the translation; RED metres, X east, Y north, Z up).
/// The mount converts to engine space with (y, -x, z) * 39.37.
/// </summary>
public sealed class PlacementRow
{
	public required string Layer { get; init; }
	public required PlacementSource Source { get; init; }
	/// <summary>Sector object type (1 mesh, 2 collision twin of a mesh, 3 decal, 7 mesh with extra data, 10 particle); 0 for entity rows.</summary>
	public byte SectorType { get; init; }
	public int EntityChunk { get; init; } = -1;
	public string EntityType { get; init; } = "";
	public string? Template { get; init; }
	/// <summary>Depot path of the .w2mesh (.xbm for decals, .w2p for particles); null when the sector resource hash is not in the bundles.</summary>
	public string? Resource { get; init; }
	public required float[] Matrix { get; init; }
	public string ComponentName { get; init; } = "";
	public string ComponentType { get; init; } = "";
	public bool BoneAttached { get; init; }
	public bool BrokenChain { get; init; }
	/// <summary>Entity-derived row whose mesh and position (within 5 cm) also appear as a sector object row of the same layer, i.e. the mesh is placed twice if both are instanced.</summary>
	public bool DuplicatesSector { get; set; }
	public string? Appearance { get; init; }
}

/// <summary>Counts of what a layer's entities yielded and what was left out, for <see cref="PlacementTable.Build"/>.</summary>
public sealed class PlacementStats
{
	public int Entities;
	public int EntitiesWithTemplate;
	public int MissingTemplates;
	public int TemplateResolvedToMesh;
	public int TemplateWithoutMesh;
	public int UnresolvedSectorResources;
	public Dictionary<string, int> NonMeshComponents { get; } = [];
	public Dictionary<string, int> MissingTemplatePaths { get; } = [];

	public void Add( PlacementStats o )
	{
		Entities += o.Entities; EntitiesWithTemplate += o.EntitiesWithTemplate; MissingTemplates += o.MissingTemplates; TemplateResolvedToMesh += o.TemplateResolvedToMesh;
		TemplateWithoutMesh += o.TemplateWithoutMesh; UnresolvedSectorResources += o.UnresolvedSectorResources;
		foreach ( var (k, n) in o.NonMeshComponents ) NonMeshComponents[k] = NonMeshComponents.GetValueOrDefault( k ) + n;
		foreach ( var (k, n) in o.MissingTemplatePaths ) MissingTemplatePaths[k] = MissingTemplatePaths.GetValueOrDefault( k ) + n;
	}
}

/// <summary>Builds the world-space placement table of one layer: sector objects directly, entities through their templates (or their own components).</summary>
public static class PlacementTable
{
	/// <param name="pathOfHash">FNV-1a 64 path hash (as in the sector resource records) to depot path, null when unknown.</param>
	/// <param name="appearance">Appearance passed to <see cref="EntityLibrary.Resolve"/> for template entities ("*" = the first one a template offers, null = none).</param>
	public static List<PlacementRow> Build( string layerPath, W2Layer layer, EntityLibrary library, Func<ulong, string?> pathOfHash, PlacementStats stats, string? appearance = "*" )
	{
		var rows = new List<PlacementRow>();
		if ( layer.Sector is { } sector )
			foreach ( var o in sector.Objects )
			{
				if ( !o.HasResource )
					continue;

				string? path = null;
				if ( o.ResourceIndex > 0 && o.ResourceIndex < sector.Resources.Count )
					path = pathOfHash( sector.Resources[o.ResourceIndex].Hash );
				if ( path is null )
					stats.UnresolvedSectorResources++;

				var (x, y, z) = o.Translation;
				rows.Add( new PlacementRow { Layer = layerPath, Source = PlacementSource.SectorObject, SectorType = o.Type, Resource = path, Matrix = [.. o.Matrix3(), x, y, z] } );
			}

		var sectorKeys = new HashSet<(string, int, int, int)>();
		foreach ( var r in rows.Where( r => r.SectorType is 1 or 7 && r.Resource is not null ) )
			sectorKeys.Add( Key( r.Resource!, r.Matrix ) );

		foreach ( var e in layer.Entities )
		{
			stats.Entities++;
			var entityMatrix = e.Transform.ToMatrix();
			if ( e.Template is not null )
			{
				stats.EntitiesWithTemplate++;
				if ( library.Get( e.Template ) is null )
				{
					stats.MissingTemplates++;
					stats.MissingTemplatePaths[e.Template] = stats.MissingTemplatePaths.GetValueOrDefault( e.Template ) + 1;
					continue;
				}

				var any = false;
				foreach ( var part in library.Resolve( e.Template, appearance ) )
				{
					if ( part.Mesh is null )
					{
						stats.NonMeshComponents[part.Component.TypeName] = stats.NonMeshComponents.GetValueOrDefault( part.Component.TypeName ) + 1;
						continue;
					}

					any = true;
					var row = new PlacementRow
					{
						Layer = layerPath, Source = PlacementSource.TemplateComponent, EntityChunk = e.ChunkIndex, EntityType = e.TypeName, Template = e.Template, Resource = part.Mesh,
						Matrix = RedTransform.Combine( part.Matrix, entityMatrix ), ComponentName = part.Component.Name, ComponentType = part.Component.TypeName,
						BoneAttached = part.BoneAttached, BrokenChain = part.BrokenChain, Appearance = part.Appearance,
					};
					row.DuplicatesSector = sectorKeys.Contains( Key( part.Mesh, row.Matrix ) );
					rows.Add( row );
				}

				if ( any ) stats.TemplateResolvedToMesh++; else stats.TemplateWithoutMesh++;
				continue;
			}

			foreach ( var c in e.Components )
			{
				if ( c.Mesh is null )
				{
					stats.NonMeshComponents[c.TypeName] = stats.NonMeshComponents.GetValueOrDefault( c.TypeName ) + 1;
					continue;
				}

				var row = new PlacementRow
				{
					Layer = layerPath, Source = PlacementSource.LayerComponent, EntityChunk = e.ChunkIndex, EntityType = e.TypeName, Resource = c.Mesh,
					Matrix = RedTransform.Combine( c.Local.ToMatrix(), entityMatrix ), ComponentName = c.Name, ComponentType = c.TypeName,
				};
				row.DuplicatesSector = sectorKeys.Contains( Key( c.Mesh, row.Matrix ) );
				rows.Add( row );
			}
		}

		return rows;
	}

	static (string, int, int, int) Key( string path, float[] m ) =>
		(path.Replace( "\\", "/" ).ToLowerInvariant(), (int)MathF.Round( m[9] * 20 ), (int)MathF.Round( m[10] * 20 ), (int)MathF.Round( m[11] * 20 ));
}
