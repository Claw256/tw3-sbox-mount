namespace Tw3.Formats;

// Declared inside the namespace so they win over the engine's global Vector3 when this file is linked into the mount.
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Approximates a triangle mesh by a handful of convex hulls, so a model can have physics that is simulated (a physics gun can move it) and still follows its shape.
/// A cluster of triangles is kept whole when its convex hull fits it (no vertex lies deep inside the hull) and is otherwise cut in two at the middle of its longest side.
/// The worst cluster is cut first until every cluster fits or the hull budget is used up. Units are whatever the input uses.
/// </summary>
public static class ConvexDecomposition
{
	/// <summary>Most points one returned hull has (the physics engine caps hull size).</summary>
	const int MaxHullPoints = 64;

	sealed class Cluster( List<int> triangles, Vector3[] points, Vector3[]? hull, float concavity )
	{
		public readonly List<int> Triangles = triangles;
		public readonly Vector3[] Points = points;
		public readonly Vector3[]? Hull = hull;
		public readonly float Concavity = concavity;
	}

	/// <param name="positions">Mesh vertices.</param>
	/// <param name="indices">Triangle list into <paramref name="positions"/>.</param>
	/// <param name="maxHulls">Hull budget.</param>
	/// <param name="tolerance">A cluster is accepted when no vertex lies deeper than this inside its hull (also floored at 7 % of the cluster's size).</param>
	/// <returns>Hull point sets (never empty for a non-empty mesh): thin or flat clusters come back as a box.</returns>
	public static IReadOnlyList<Vector3[]> Decompose( IReadOnlyList<Vector3> positions, IReadOnlyList<int> indices, int maxHulls = 24, float tolerance = 3f )
	{
		var triangleCount = indices.Count / 3;
		if ( triangleCount == 0 )
			return [];

		var clusters = new List<Cluster> { Build( positions, indices, Enumerable.Range( 0, triangleCount ).ToList(), tolerance ) };

		while ( clusters.Count < maxHulls )
		{
			var worst = clusters.MaxBy( c => c.Concavity )!;
			if ( worst.Concavity <= 0 || worst.Triangles.Count < 2 )
				break;

			var (low, high) = Split( positions, indices, worst.Triangles );
			if ( low.Count == 0 || high.Count == 0 )
				break;

			clusters.Remove( worst );
			clusters.Add( Build( positions, indices, low, tolerance ) );
			clusters.Add( Build( positions, indices, high, tolerance ) );
		}

		return clusters.Select( c => c.Hull ?? Box( c.Points ) ).ToList();
	}

	static Cluster Build( IReadOnlyList<Vector3> positions, IReadOnlyList<int> indices, List<int> triangles, float tolerance )
	{
		var used = new HashSet<int>();
		foreach ( var t in triangles )
			for ( var k = 0; k < 3; k++ )
				used.Add( indices[t * 3 + k] );

		var points = used.Select( i => positions[i] ).ToArray();
		var hull = QuickHull( points.Length > 2000 ? Extremes( points, 400 ) : points, out var faces );
		if ( hull is null )
			return new Cluster( triangles, points, null, 0 );

		// Depth of the deepest vertex below the hull surface; zero when all vertices are on it. Large clusters are sampled (about 500 vertices).
		var depth = 0f;
		var stride = Math.Max( 1, points.Length / 500 );
		for ( var s = 0; s < points.Length; s += stride )
		{
			var p = points[s];
			var nearest = float.MaxValue;
			foreach ( var (normal, d) in faces )
				nearest = MathF.Min( nearest, -(Vector3.Dot( normal, p ) - d) );

			depth = MathF.Max( depth, nearest );
		}

		var min = new Vector3( float.MaxValue );
		var max = new Vector3( float.MinValue );
		foreach ( var p in points )
		{
			min = Vector3.Min( min, p );
			max = Vector3.Max( max, p );
		}

		var accept = MathF.Max( tolerance, 0.07f * (max - min).Length() );
		return new Cluster( triangles, points, Reduce( hull ), depth > accept ? depth : 0 );
	}

	/// <summary>Cuts the triangles in two at the middle of the longest side of their centroids' box.</summary>
	static (List<int> Low, List<int> High) Split( IReadOnlyList<Vector3> positions, IReadOnlyList<int> indices, List<int> triangles )
	{
		Vector3 Centroid( int t ) => (positions[indices[t * 3]] + positions[indices[t * 3 + 1]] + positions[indices[t * 3 + 2]]) / 3;

		var min = new Vector3( float.MaxValue );
		var max = new Vector3( float.MinValue );
		foreach ( var t in triangles )
		{
			var c = Centroid( t );
			min = Vector3.Min( min, c );
			max = Vector3.Max( max, c );
		}

		var size = max - min;
		var axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
		float Get( Vector3 v ) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
		var middle = (Get( min ) + Get( max )) * 0.5f;

		var low = new List<int>();
		var high = new List<int>();
		foreach ( var t in triangles )
			(Get( Centroid( t ) ) < middle ? low : high).Add( t );

		return (low, high);
	}

	/// <summary>The corners of the points' bounding box, at least 2 units thick, for clusters whose hull is flat or degenerate.</summary>
	static Vector3[] Box( Vector3[] points )
	{
		var min = new Vector3( float.MaxValue );
		var max = new Vector3( float.MinValue );
		foreach ( var p in points )
		{
			min = Vector3.Min( min, p );
			max = Vector3.Max( max, p );
		}

		var centre = (min + max) * 0.5f;
		var half = Vector3.Max( (max - min) * 0.5f, new Vector3( 1 ) );
		var corners = new Vector3[8];
		for ( var i = 0; i < 8; i++ )
			corners[i] = centre + new Vector3( (i & 1) == 0 ? -half.X : half.X, (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z );

		return corners;
	}

	/// <summary>The point farthest along each of many directions: a small set whose hull is almost the hull of all of them (for clusters with thousands of vertices).</summary>
	static Vector3[] Extremes( Vector3[] points, int directions )
	{
		var picked = new HashSet<int>();
		for ( var i = 0; i < directions; i++ )
		{
			var z = 1 - 2 * (i + 0.5f) / directions;
			var r = MathF.Sqrt( 1 - z * z );
			var phi = i * 2.399963f;
			var dir = new Vector3( r * MathF.Cos( phi ), r * MathF.Sin( phi ), z );
			var best = 0;
			var bestDot = float.MinValue;
			for ( var k = 0; k < points.Length; k++ )
			{
				var dot = Vector3.Dot( points[k], dir );
				if ( dot > bestDot )
					(bestDot, best) = (dot, k);
			}

			picked.Add( best );
		}

		return picked.Select( i => points[i] ).ToArray();
	}

	/// <summary>Keeps a hull to <see cref="MaxHullPoints"/> points by taking the extreme point in each of many directions.</summary>
	static Vector3[] Reduce( Vector3[] hull )
	{
		if ( hull.Length <= MaxHullPoints )
			return hull;

		var picked = new HashSet<int>();
		const int directions = 96;
		for ( var i = 0; i < directions; i++ )
		{
			// Fibonacci sphere
			var z = 1 - 2 * (i + 0.5f) / directions;
			var r = MathF.Sqrt( 1 - z * z );
			var phi = i * 2.399963f;
			var dir = new Vector3( r * MathF.Cos( phi ), r * MathF.Sin( phi ), z );
			var best = 0;
			for ( var k = 1; k < hull.Length; k++ )
				if ( Vector3.Dot( hull[k], dir ) > Vector3.Dot( hull[best], dir ) )
					best = k;

			picked.Add( best );
		}

		return picked.Take( MaxHullPoints ).Select( i => hull[i] ).ToArray();
	}

	sealed class Face( int a, int b, int c, Vector3 normal, float offset )
	{
		public readonly int A = a, B = b, C = c;
		public readonly Vector3 Normal = normal;
		public readonly float Offset = offset;
		public readonly List<int> Outside = [];
		public bool Alive = true;
	}

	/// <summary>
	/// Convex hull by quickhull (conflict lists: each face holds the points outside it; the farthest one grows the hull).
	/// Returns the hull's vertices and its face planes (outward normal, offset: dot( n, p ) = d on the plane), or null when the points are flat or fewer than four.
	/// </summary>
	static Vector3[]? QuickHull( Vector3[] points, out List<(Vector3 Normal, float D)> planes )
	{
		planes = [];
		if ( points.Length < 4 )
			return null;

		var min = new Vector3( float.MaxValue );
		var max = new Vector3( float.MinValue );
		foreach ( var p in points )
		{
			min = Vector3.Min( min, p );
			max = Vector3.Max( max, p );
		}

		var epsilon = 1e-4f * MathF.Max( 1, (max - min).Length() );

		// Initial tetrahedron: the two most distant of the six axis extremes, the point farthest from their line, the point farthest from that plane.
		var extremes = new HashSet<int>();
		for ( var axis = 0; axis < 3; axis++ )
		{
			float Get( Vector3 v ) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
			extremes.Add( Enumerable.Range( 0, points.Length ).MinBy( i => Get( points[i] ) ) );
			extremes.Add( Enumerable.Range( 0, points.Length ).MaxBy( i => Get( points[i] ) ) );
		}

		var (i0, i1) = (0, 0);
		var widest = -1f;
		foreach (var a in extremes)
			foreach ( var b in extremes )
				if ( Vector3.DistanceSquared( points[a], points[b] ) > widest )
					(widest, i0, i1) = (Vector3.DistanceSquared( points[a], points[b] ), a, b);

		if ( widest < epsilon * epsilon )
			return null;

		var line = Vector3.Normalize( points[i1] - points[i0] );
		var i2 = Enumerable.Range( 0, points.Length ).MaxBy( i => Vector3.Cross( points[i] - points[i0], line ).Length() );
		if ( Vector3.Cross( points[i2] - points[i0], line ).Length() < epsilon )
			return null;

		var planeNormal = Vector3.Normalize( Vector3.Cross( points[i1] - points[i0], points[i2] - points[i0] ) );
		var i3 = Enumerable.Range( 0, points.Length ).MaxBy( i => MathF.Abs( Vector3.Dot( points[i] - points[i0], planeNormal ) ) );
		if ( MathF.Abs( Vector3.Dot( points[i3] - points[i0], planeNormal ) ) < epsilon )
			return null;

		var faces = new List<Face>();
		Face MakeFace( int a, int b, int c, Vector3 inside )
		{
			var n = Vector3.Normalize( Vector3.Cross( points[b] - points[a], points[c] - points[a] ) );
			var d = Vector3.Dot( n, points[a] );
			// Wind outward: the interior reference point must be behind the plane.
			if ( Vector3.Dot( n, inside ) - d > 0 )
				return new Face( a, c, b, -n, -d );

			return new Face( a, b, c, n, d );
		}

		var centre = (points[i0] + points[i1] + points[i2] + points[i3]) * 0.25f;
		faces.Add( MakeFace( i0, i1, i2, centre ) );
		faces.Add( MakeFace( i0, i1, i3, centre ) );
		faces.Add( MakeFace( i0, i2, i3, centre ) );
		faces.Add( MakeFace( i1, i2, i3, centre ) );

		var seed = new HashSet<int> { i0, i1, i2, i3 };
		for ( var i = 0; i < points.Length; i++ )
		{
			if ( seed.Contains( i ) )
				continue;

			foreach ( var f in faces )
				if ( Vector3.Dot( f.Normal, points[i] ) - f.Offset > epsilon )
				{
					f.Outside.Add( i );
					break;
				}
		}

		// Each step removes at least one point from the outside sets for good, so this ends; the cap only guards against numeric trouble.
		for ( var guard = 0; guard < points.Length * 4; guard++ )
		{
			var face = faces.FirstOrDefault( f => f.Alive && f.Outside.Count > 0 );
			if ( face is null )
				break;

			var far = face.Outside.MaxBy( i => Vector3.Dot( face.Normal, points[i] ) - face.Offset );
			var visible = faces.Where( f => f.Alive && Vector3.Dot( f.Normal, points[far] ) - f.Offset > epsilon ).ToList();

			// Horizon: edges of visible faces whose reverse edge belongs to no visible face.
			var edges = new HashSet<(int, int)>();
			foreach ( var f in visible )
			{
				edges.Add( (f.A, f.B) );
				edges.Add( (f.B, f.C) );
				edges.Add( (f.C, f.A) );
			}

			var fresh = new List<Face>();
			foreach ( var (a, b) in edges )
				if ( !edges.Contains( (b, a) ) )
					fresh.Add( MakeFace( a, b, far, centre ) );

			var orphans = visible.SelectMany( f => f.Outside ).Where( i => i != far ).Distinct().ToList();
			foreach ( var f in visible )
				f.Alive = false;

			foreach ( var i in orphans )
				foreach ( var f in fresh )
					if ( Vector3.Dot( f.Normal, points[i] ) - f.Offset > epsilon )
					{
						f.Outside.Add( i );
						break;
					}

			faces.RemoveAll( f => !f.Alive );
			faces.AddRange( fresh );
		}

		var alive = faces.Where( f => f.Alive ).ToList();
		planes = alive.Select( f => (f.Normal, f.Offset) ).ToList();
		return alive.SelectMany( f => new[] { f.A, f.B, f.C } ).Distinct().Select( i => points[i] ).ToArray();
	}
}
