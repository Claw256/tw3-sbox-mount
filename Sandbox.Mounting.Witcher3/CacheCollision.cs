using Tw3.Archive;
using Tw3.Formats;
using NVector3 = System.Numerics.Vector3;
using NMatrix = System.Numerics.Matrix4x4;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// The game's own collision for a <c>.w2mesh</c>: its collision.cache entry (docs\COLLISION_CACHE.md) added to a ModelBuilder. Every shape is placed by its row-vector matrix
/// (which can carry uniform, non-uniform or sheared scale on merged meshes) into the mesh's local space and then through <see cref="MeshLoader.Convert"/>, the same axis and unit
/// conversion as the render vertices. Boxes, spheres and capsules become engine primitives when the matrix is a rotation times a uniform scale (boxes also take a per-axis scale);
/// otherwise they become hulls of their transformed corner or surface points. Cooked convex meshes become hulls, cooked triangle meshes static collision meshes in their cooked
/// winding (offline: every convex polygon is counter-clockwise about its outward plane normal, and 3,065 of 3,525 triangle meshes have outward right-hand normals; the axis
/// conversion is a proper rotation, so the order is kept). Height fields, APEX blobs, planes and empty shapes are skipped.
/// Per-shape and per-triangle physical material names are not mapped to engine surfaces (open).
/// </summary>
static class CacheCollision
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	/// <summary>Shapes added, and how many of each kind were added or skipped (for the trace log).</summary>
	public sealed record Result( int Boxes, int Spheres, int Capsules, int Hulls, int Meshes, int Skipped );

	/// <summary>
	/// Adds the collision.cache shapes of <paramref name="depotPath"/> to <paramref name="builder"/>. Null when the cache has no entry for the mesh (or it did not decode), so the caller
	/// falls back to its own collision; an entry whose shapes are all skipped returns a result with nothing added (the game has no usable collision for it either).
	/// Runs on the loading thread: reads and inflates one payload.
	/// </summary>
	public static Result? Add( ModelBuilder builder, Witcher3Mount host, string depotPath )
	{
		var cache = host.Collisions;
		if ( cache is null || !cache.TryGet( depotPath, out var entry ) || entry.Kind != CollisionKind.Mesh )
			return null;

		CookedCollision payload;
		try
		{
			payload = CookedCollision.Parse( cache.Read( entry ) );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: collision.cache {entry.Name}: {ex.Message}" );
			return null;
		}

		int boxes = 0, spheres = 0, capsules = 0, hulls = 0, meshes = 0, skipped = 0;
		foreach ( var shape in payload.Shapes )
		{
			try
			{
				switch ( shape.Type )
				{
					case CollisionShapeType.Box:
						if ( AddBox( builder, shape ) ) boxes++; else hulls++;
						break;
					case CollisionShapeType.Sphere:
						if ( AddSphere( builder, shape ) ) spheres++; else hulls++;
						break;
					case CollisionShapeType.Capsule:
						if ( AddCapsule( builder, shape ) ) capsules++; else hulls++;
						break;
					case CollisionShapeType.Convex:
						builder.AddCollisionHull( CookedConvex.Parse( shape.Data ).Vertices.Select( p => Point( p, shape.Transform ) ).ToList() );
						hulls++;
						break;
					case CollisionShapeType.TriangleMesh:
						AddMesh( builder, shape );
						meshes++;
						break;
					default:
						skipped++;
						break;
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"witcher3: collision.cache {entry.Name}: {shape.Type} shape: {ex.Message}" );
				skipped++;
			}
		}

		return new Result( boxes, spheres, capsules, hulls, meshes, skipped );
	}

	/// <summary>A point in the shape's own space to engine model space (inches, engine axes).</summary>
	static Vector3 Point( NVector3 p, NMatrix m ) => MeshLoader.Convert( NVector3.Transform( p, m ) );

	/// <summary>
	/// The matrix as rotation, per-axis scale and translation when its three rows are orthogonal and it does not mirror; false otherwise. Rows are the images of the local X, Y, Z axes
	/// (row-vector convention), so the engine rotation is the quaternion of the row-normalised matrix with each row put through the axis conversion.
	/// </summary>
	static bool Decompose( NMatrix m, out Rotation rotation, out NVector3 scale )
	{
		var x = new NVector3( m.M11, m.M12, m.M13 );
		var y = new NVector3( m.M21, m.M22, m.M23 );
		var z = new NVector3( m.M31, m.M32, m.M33 );
		scale = new NVector3( x.Length(), y.Length(), z.Length() );
		rotation = Rotation.Identity;
		if ( scale.X < 1e-6f || scale.Y < 1e-6f || scale.Z < 1e-6f || m.GetDeterminant() <= 0 )
			return false;

		x /= scale.X;
		y /= scale.Y;
		z /= scale.Z;
		const float tolerance = 1e-3f;
		if ( MathF.Abs( NVector3.Dot( x, y ) ) > tolerance || MathF.Abs( NVector3.Dot( x, z ) ) > tolerance || MathF.Abs( NVector3.Dot( y, z ) ) > tolerance )
			return false;

		static NVector3 Axis( NVector3 v ) => new( v.Y, -v.X, v.Z );
		var ex = Axis( x );
		var ey = Axis( y );
		var ez = Axis( z );
		var q = System.Numerics.Quaternion.Normalize( System.Numerics.Quaternion.CreateFromRotationMatrix( new NMatrix( ex.X, ex.Y, ex.Z, 0, ey.X, ey.Y, ey.Z, 0, ez.X, ez.Y, ez.Z, 0, 0, 0, 0, 1 ) ) );
		rotation = new Rotation( q.X, q.Y, q.Z, q.W );
		return true;
	}

	static bool IsUniform( NVector3 s ) => MathF.Abs( s.X - s.Y ) <= 1e-3f * s.X && MathF.Abs( s.X - s.Z ) <= 1e-3f * s.X;

	/// <summary>True if added as a box; a sheared or mirrored box is added as the hull of its eight transformed corners.</summary>
	static bool AddBox( ModelBuilder builder, CollisionShape shape )
	{
		var h = shape.HalfExtents;
		if ( Decompose( shape.Transform, out var rotation, out var scale ) )
		{
			builder.AddCollisionBox( new Vector3( h.X * scale.X, h.Y * scale.Y, h.Z * scale.Z ) * MeshLoader.MetresToInches, Point( NVector3.Zero, shape.Transform ), rotation );
			return true;
		}

		var corners = new List<Vector3>( 8 );
		for ( var i = 0; i < 8; i++ )
			corners.Add( Point( new NVector3( (i & 1) != 0 ? h.X : -h.X, (i & 2) != 0 ? h.Y : -h.Y, (i & 4) != 0 ? h.Z : -h.Z ), shape.Transform ) );
		builder.AddCollisionHull( corners );
		return false;
	}

	/// <summary>True if added as a sphere; under non-uniform scale it is an ellipsoid, added as a hull of surface points.</summary>
	static bool AddSphere( ModelBuilder builder, CollisionShape shape )
	{
		if ( Decompose( shape.Transform, out _, out var scale ) && IsUniform( scale ) )
		{
			builder.AddCollisionSphere( shape.Radius * scale.X * MeshLoader.MetresToInches, Point( NVector3.Zero, shape.Transform ) );
			return true;
		}

		builder.AddCollisionHull( SpherePoints( shape.Radius, 0 ).Select( p => Point( p, shape.Transform ) ).ToList() );
		return false;
	}

	/// <summary>True if added as a capsule (axis X, centred on the shape origin, half height excluding the caps); under non-uniform scale a hull of surface points.</summary>
	static bool AddCapsule( ModelBuilder builder, CollisionShape shape )
	{
		var a = new NVector3( -shape.HalfHeight, 0, 0 );
		var b = new NVector3( shape.HalfHeight, 0, 0 );
		if ( Decompose( shape.Transform, out _, out var scale ) && IsUniform( scale ) )
		{
			builder.AddCollisionCapsule( Point( a, shape.Transform ), Point( b, shape.Transform ), shape.Radius * scale.X * MeshLoader.MetresToInches );
			return true;
		}

		builder.AddCollisionHull( SpherePoints( shape.Radius, shape.HalfHeight ).Select( p => Point( p, shape.Transform ) ).ToList() );
		return false;
	}

	/// <summary>Surface points of a sphere (halfHeight 0) or an X-axis capsule: 8 longitudes by 7 latitudes, the X+ half shifted by +halfHeight and the X- half by -halfHeight.</summary>
	static IEnumerable<NVector3> SpherePoints( float radius, float halfHeight )
	{
		for ( var lat = -3; lat <= 3; lat++ )
		{
			var theta = lat * MathF.PI / 6;
			var ring = radius * MathF.Cos( theta );
			var along = radius * MathF.Sin( theta );
			var count = Math.Abs( lat ) == 3 ? 1 : 8;
			for ( var k = 0; k < count; k++ )
			{
				var phi = k * MathF.Tau / count;
				var x = along + (lat > 0 ? halfHeight : lat < 0 ? -halfHeight : 0);
				var p = new NVector3( x, ring * MathF.Cos( phi ), ring * MathF.Sin( phi ) );
				yield return p;
				if ( lat == 0 && halfHeight > 0 )
				{
					yield return p with { X = halfHeight };
					yield return p with { X = -halfHeight };
				}
			}
		}
	}

	/// <summary>A cooked triangle mesh as a static collision mesh (the engine cannot simulate it). The cooked winding is kept; a mirroring matrix would flip it, so then two indices swap.</summary>
	static void AddMesh( ModelBuilder builder, CollisionShape shape )
	{
		var mesh = CookedTriangleMesh.Parse( shape.Data );
		var vertices = mesh.Vertices.Select( p => Point( p, shape.Transform ) ).ToList();
		var indices = new List<int>( mesh.Indices );
		if ( shape.Transform.GetDeterminant() < 0 )
			for ( var t = 0; t + 2 < indices.Count; t += 3 )
				(indices[t + 1], indices[t + 2]) = (indices[t + 2], indices[t + 1]);
		builder.AddCollisionMesh( vertices, indices );
	}
}
