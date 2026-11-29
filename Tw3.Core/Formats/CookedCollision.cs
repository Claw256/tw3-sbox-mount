using System.Buffers.Binary;
using System.Text;

namespace Tw3.Formats;

// Declared inside the namespace so they win over the engine's global Vector3 when this file is linked into the mount (as in W2Mesh.cs).
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

/// <summary>Shape geometry codes of a collision.cache payload. They follow PhysX's PxGeometryType order; 7 is used for APEX blobs, 255 for an empty shape.</summary>
public enum CollisionShapeType : byte
{
	Sphere = 0,       // f32 radius
	Plane = 1,        // never seen
	Capsule = 2,      // f32 radius, f32 half height; axis X, centred on the shape origin (ccache-capsules)
	Box = 3,          // 3 x f32 half extents
	Convex = 4,       // PhysX cooked convex mesh ("NXS\x01CVXM" v13)
	TriangleMesh = 5, // PhysX cooked triangle mesh ("NXS\x01MESH" v12)
	HeightField = 6,  // PhysX cooked height field ("NXS\x01HFHF"), terrain tiles only
	Apex = 7,         // APEX NxParameterized binary (cloth or destructible asset)
	None = 255,       // zero bytes of data
}

/// <summary>
/// One shape. <see cref="Transform"/> is a row-vector matrix (translation in M41..M43) into the resource's local space.
/// <see cref="Material"/> is the physical material; triangle meshes have Material "None" (or similar) and name their per-triangle
/// materials in <see cref="TriangleMaterials"/>, indexed by <see cref="CookedTriangleMesh.MaterialIndices"/>.
/// <see cref="Value"/> is 1.0 in 87% of shapes (also 0.0001, 0.05, 0.1, 0.3 ...; meaning unknown, maybe a density).
/// <see cref="Extra"/> is 0 except for APEX shapes (meaning unknown).
/// </summary>
public sealed record CollisionShape( string Material, string[] TriangleMaterials, Matrix4x4 Transform, float Value, ushort Extra, CollisionShapeType Type, ArraySegment<byte> Data )
{
	public float Radius => Type is CollisionShapeType.Sphere or CollisionShapeType.Capsule ? BinaryPrimitives.ReadSingleLittleEndian( Data ) : 0;
	public float HalfHeight => Type == CollisionShapeType.Capsule ? BinaryPrimitives.ReadSingleLittleEndian( Data.AsSpan( 4 ) ) : 0;
	public Vector3 HalfExtents => Type == CollisionShapeType.Box
		? new Vector3( BinaryPrimitives.ReadSingleLittleEndian( Data ), BinaryPrimitives.ReadSingleLittleEndian( Data.AsSpan( 4 ) ), BinaryPrimitives.ReadSingleLittleEndian( Data.AsSpan( 8 ) ) )
		: Vector3.Zero;
}

/// <summary>
/// The inflated payload of a collision.cache entry (all five kinds use it): f32 A, f32 B (both -1 or both 0 in 99.99%), u32 C (0, 1 or 2),
/// u32 shape count, then per shape: u8 length + material name, a count byte (0x80 = none, otherwise the number of per-triangle material
/// names that follow, each u8 length + name), 16 x f32 matrix, f32 value, u16 extra, u32 data size, u8 type; then the shapes' data blocks
/// back to back in shape order. The data size of cooked PhysX shapes is a buffer size (4097, 8194 ...) and includes zero padding.
/// Verified: all 11,730 distinct payloads parse and the header plus data sizes equal the inflated size exactly.
/// </summary>
public sealed class CookedCollision
{
	public float A { get; private init; }
	public float B { get; private init; }
	public uint C { get; private init; }
	public required IReadOnlyList<CollisionShape> Shapes { get; init; }

	public static CookedCollision Parse( byte[] data )
	{
		var s = data.AsSpan();
		var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[12..] );
		var p = 16;
		var heads = new List<(string Material, string[] Names, Matrix4x4 M, float Value, ushort Extra, int Size, CollisionShapeType Type)>( count );
		for ( var i = 0; i < count; i++ )
		{
			var material = ReadString( s, ref p );
			var n = s[p++];
			if ( (n & 0x40) != 0 )
				throw new InvalidDataException( $"shape {i}: multi-byte material count 0x{n:X2} (never seen)" );

			var names = new string[n & 0x3F];
			for ( var k = 0; k < names.Length; k++ )
				names[k] = ReadString( s, ref p );

			var m = new float[16];
			for ( var k = 0; k < 16; k++ )
				m[k] = BinaryPrimitives.ReadSingleLittleEndian( s[(p + k * 4)..] );
			p += 64;

			var value = BinaryPrimitives.ReadSingleLittleEndian( s[p..] );
			var extra = BinaryPrimitives.ReadUInt16LittleEndian( s[(p + 4)..] );
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[(p + 6)..] );
			var type = (CollisionShapeType)s[p + 10];
			p += 11;

			heads.Add( (material, names, new Matrix4x4( m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15] ), value, extra, size, type) );
		}

		var shapes = new List<CollisionShape>( count );
		foreach ( var h in heads )
		{
			if ( p + h.Size > data.Length )
				throw new InvalidDataException( "shape data runs past the payload" );
			shapes.Add( new CollisionShape( h.Material, h.Names, h.M, h.Value, h.Extra, h.Type, new ArraySegment<byte>( data, p, h.Size ) ) );
			p += h.Size;
		}

		if ( p != data.Length )
			throw new InvalidDataException( $"{data.Length - p} bytes left after the shape data" );

		return new CookedCollision
		{
			A = BinaryPrimitives.ReadSingleLittleEndian( s ),
			B = BinaryPrimitives.ReadSingleLittleEndian( s[4..] ),
			C = BinaryPrimitives.ReadUInt32LittleEndian( s[8..] ),
			Shapes = shapes,
		};
	}

	/// <summary>True when <paramref name="name"/> is a real physical material tag (non-empty and not the <c>None</c> placeholder).</summary>
	public static bool IsValidMaterialName( string? name )
		=> !string.IsNullOrEmpty( name ) && !name.Equals( "None", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// Tallies physical surface material occurrences across all shapes in this payload.
	/// Triangle meshes with per-triangle <see cref="CollisionShape.TriangleMaterials"/> are weighted by triangle count when
	/// <see cref="CookedTriangleMesh.MaterialIndices"/> is present; other shapes contribute one occurrence of <see cref="CollisionShape.Material"/>.
	/// </summary>
	public Dictionary<string, int> CountSurfaceMaterials()
	{
		var counts = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var shape in Shapes )
		{
			if ( shape.Type == CollisionShapeType.TriangleMesh && shape.TriangleMaterials.Length > 0 )
			{
				var mesh = CookedTriangleMesh.Parse( shape.Data );
				if ( mesh.MaterialIndices is { Length: > 0 } indices )
				{
					foreach ( var idx in indices )
					{
						if ( idx < shape.TriangleMaterials.Length )
						{
							var mat = shape.TriangleMaterials[idx];
							if ( IsValidMaterialName( mat ) )
								counts[mat] = counts.GetValueOrDefault( mat ) + 1;
						}
					}

					continue;
				}

				foreach ( var mat in shape.TriangleMaterials )
				{
					if ( IsValidMaterialName( mat ) )
						counts[mat] = counts.GetValueOrDefault( mat ) + 1;
				}

				continue;
			}

			if ( IsValidMaterialName( shape.Material ) )
				counts[shape.Material] = counts.GetValueOrDefault( shape.Material ) + 1;
		}

		return counts;
	}

	/// <summary>The dominant physical surface material of this payload (highest triangle/shape count, tie-broken alphabetically), or null if none.</summary>
	public string? GetDominantSurfaceMaterial()
	{
		string? best = null;
		var bestCount = 0;
		foreach ( var (name, count) in CountSurfaceMaterials() )
		{
			if ( count > bestCount || (count == bestCount && best is not null && string.CompareOrdinal( name, best ) < 0) )
			{
				best = name;
				bestCount = count;
			}
		}

		return best;
	}

	/// <summary>All distinct valid physical surface material names referenced by this payload, sorted alphabetically.</summary>
	public IReadOnlyList<string> GetSurfaceMaterials()
	{
		var set = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var shape in Shapes )
		{
			if ( IsValidMaterialName( shape.Material ) )
				set.Add( shape.Material );
			foreach ( var mat in shape.TriangleMaterials )
			{
				if ( IsValidMaterialName( mat ) )
					set.Add( mat );
			}
		}

		var list = set.ToList();
		list.Sort( StringComparer.Ordinal );
		return list;
	}

	static string ReadString( ReadOnlySpan<byte> s, ref int p )
	{
		var length = s[p];
		var text = Encoding.Latin1.GetString( s.Slice( p + 1, length ) );
		p += 1 + length;
		return text;
	}
}

/// <summary>One hull face: plane (normal, d with n.p + d = 0, normal pointing out) and its vertex indices in winding order.</summary>
public sealed record ConvexPolygon( Vector3 Normal, float D, byte[] Vertices );

/// <summary>
/// PhysX cooked convex mesh as stored in collision.cache (all 10,942 blobs: "NXS" 01 "CVXM" u32 13, u32 0, "ICE" 01 "CLHL" u32 7,
/// "ICE" 01 "CVHL" u32 7). Then u32 vertex count, u32 edge count, u32 polygon count, u32 vertex-reference count, vertices (3 x f32),
/// polygons (20 bytes: plane 4 x f32, u16 first reference, u8 vertex count, u8 min-index vertex), u8 vertex references,
/// u8 x 2 faces per edge, u8 x 3 faces per vertex, u32 0, AABB (min, max). Mass properties and padding follow (not read).
/// Verified on all blobs: the stored AABB equals the vertices' bounds, every vertex is on or behind every plane, references are in range.
/// </summary>
public sealed class CookedConvex
{
	public required Vector3[] Vertices { get; init; }
	public required ConvexPolygon[] Polygons { get; init; }
	public int EdgeCount { get; init; }
	public Vector3 BoundsMin { get; init; }
	public Vector3 BoundsMax { get; init; }

	public static CookedConvex Parse( ReadOnlySpan<byte> s )
	{
		if ( !s[..8].SequenceEqual( "NXS\u0001CVXM"u8 ) || BinaryPrimitives.ReadUInt32LittleEndian( s[8..] ) != 13
			|| !s.Slice( 16, 8 ).SequenceEqual( "ICE\u0001CLHL"u8 ) || !s.Slice( 28, 8 ).SequenceEqual( "ICE\u0001CVHL"u8 ) )
			throw new InvalidDataException( "not a version 13 cooked convex mesh" );

		var nv = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[40..] );
		var ne = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[44..] );
		var np = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[48..] );
		var nr = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[52..] );
		if ( (ne & 0x8000) != 0 )
			throw new InvalidDataException( "convex with extra edge data (never seen)" );

		var p = 56;
		var vertices = new Vector3[nv];
		for ( var i = 0; i < nv; i++, p += 12 )
			vertices[i] = ReadVector( s[p..] );

		var polys = s.Slice( p, np * 20 );
		p += np * 20;
		var refs = s.Slice( p, nr );
		p += nr + ne * 2 + nv * 3 + 4;

		var polygons = new ConvexPolygon[np];
		for ( var i = 0; i < np; i++ )
		{
			var q = polys.Slice( i * 20, 20 );
			var first = BinaryPrimitives.ReadUInt16LittleEndian( q[16..] );
			polygons[i] = new ConvexPolygon( ReadVector( q ), BinaryPrimitives.ReadSingleLittleEndian( q[12..] ), refs.Slice( first, q[18] ).ToArray() );
		}

		return new CookedConvex
		{
			Vertices = vertices,
			Polygons = polygons,
			EdgeCount = ne,
			BoundsMin = ReadVector( s[p..] ),
			BoundsMax = ReadVector( s[(p + 12)..] ),
		};
	}

	internal static Vector3 ReadVector( ReadOnlySpan<byte> s ) => new(
		BinaryPrimitives.ReadSingleLittleEndian( s ), BinaryPrimitives.ReadSingleLittleEndian( s[4..] ), BinaryPrimitives.ReadSingleLittleEndian( s[8..] ) );
}

/// <summary>
/// PhysX cooked triangle mesh as stored in collision.cache (all 2,982 blobs: "NXS" 01 "MESH" u32 12, u32 flags 7 or 11).
/// Then f32 (0.001, convex edge threshold), u32 vertex count, u32 triangle count, vertices (3 x f32), indices (u8 if flags bit 2,
/// u16 if bit 3, else u32), u16 material index per triangle (bit 0), face remap (bit 1: u32 max id, then one index per triangle sized by
/// the max id); then an "RTRE" midphase tree and more (not read). Verified: every blob reaches "RTRE" exactly, all indices are in range,
/// all material indices are below the shape's per-triangle material count.
/// </summary>
public sealed class CookedTriangleMesh
{
	public required Vector3[] Vertices { get; init; }
	public required int[] Indices { get; init; }
	public ushort[]? MaterialIndices { get; init; }
	public int[]? FaceRemap { get; init; }

	public static CookedTriangleMesh Parse( ReadOnlySpan<byte> s )
	{
		if ( !s[..8].SequenceEqual( "NXS\u0001MESH"u8 ) || BinaryPrimitives.ReadUInt32LittleEndian( s[8..] ) != 12 )
			throw new InvalidDataException( "not a version 12 cooked triangle mesh" );

		var flags = BinaryPrimitives.ReadUInt32LittleEndian( s[12..] );
		var nv = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[20..] );
		var nt = (int)BinaryPrimitives.ReadUInt32LittleEndian( s[24..] );
		var p = 28;

		var vertices = new Vector3[nv];
		for ( var i = 0; i < nv; i++, p += 12 )
			vertices[i] = CookedConvex.ReadVector( s[p..] );

		var indices = ReadIndices( s, ref p, nt * 3, (flags & 4) != 0 ? 1 : (flags & 8) != 0 ? 2 : 4 );

		ushort[]? materials = null;
		if ( (flags & 1) != 0 )
		{
			materials = new ushort[nt];
			for ( var i = 0; i < nt; i++, p += 2 )
				materials[i] = BinaryPrimitives.ReadUInt16LittleEndian( s[p..] );
		}

		int[]? remap = null;
		if ( (flags & 2) != 0 )
		{
			var max = BinaryPrimitives.ReadUInt32LittleEndian( s[p..] );
			p += 4;
			remap = ReadIndices( s, ref p, nt, max < 256 ? 1 : max < 65536 ? 2 : 4 );
		}

		if ( !s.Slice( p, 4 ).SequenceEqual( "RTRE"u8 ) )
			throw new InvalidDataException( "triangle mesh: RTRE not where expected" );

		return new CookedTriangleMesh { Vertices = vertices, Indices = indices, MaterialIndices = materials, FaceRemap = remap };
	}

	static int[] ReadIndices( ReadOnlySpan<byte> s, ref int p, int count, int width )
	{
		var result = new int[count];
		for ( var i = 0; i < count; i++, p += width )
			result[i] = width switch
			{
				1 => s[p],
				2 => BinaryPrimitives.ReadUInt16LittleEndian( s[p..] ),
				_ => (int)BinaryPrimitives.ReadUInt32LittleEndian( s[p..] ),
			};
		return result;
	}
}
