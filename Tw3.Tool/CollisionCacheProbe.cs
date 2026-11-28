using System.Numerics;
using Tw3.Archive;
using Tw3.Formats;

// collision.cache (CC3W v11): docs\COLLISION_CACHE.md.
static class CollisionCacheProbe
{
	const string Content0 = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0";
	static string CachePath => Path.Combine( Content0, "collision.cache" );

	// Tw3.Tool ccache-info [name substring] [max]: header, kind counts, and the entries matching the filter with their shapes.
	public static int Info( string filter, int max )
	{
		using var cache = CollisionCache.Open( CachePath );
		Console.WriteLine( $"{cache.Entries.Count} entries, {cache.Entries.Select( e => e.Offset ).Distinct().Count()} distinct payloads, max compressed {cache.MaxCompressedSize}, max size {cache.MaxSize}, checksum {cache.TableChecksum:X16}" );
		foreach ( var g in cache.Entries.GroupBy( e => e.Kind ).OrderBy( g => g.Key ) )
			Console.WriteLine( $"  {g.Key,-12} {g.Count(),6} entries, {g.Sum( e => (long)e.CompressedSize ) / 1048576.0,8:F1} MiB stored, {g.Sum( e => (long)e.Size ) / 1048576.0,8:F1} MiB inflated" );

		if ( filter.Length == 0 )
			return 0;

		foreach ( var e in cache.Entries.Where( e => e.Name.Contains( filter.Replace( '/', '\\' ), StringComparison.OrdinalIgnoreCase ) ).Take( max ) )
		{
			Console.WriteLine( $"{e.Name}  [{e.Kind}] @{e.Offset} {e.CompressedSize} -> {e.Size}, hash {e.Hash:X16}, box ({e.MinX:F3}, {e.MinY:F3})..({e.MaxX:F3}, {e.MaxY:F3})" );
			var payload = CookedCollision.Parse( cache.Read( e ) );
			Console.WriteLine( $"  A {payload.A} B {payload.B} C {payload.C}, {payload.Shapes.Count} shapes" );
			foreach ( var s in payload.Shapes.Take( 40 ) )
			{
				var t = s.Transform.Translation;
				var extra = s.Type switch
				{
					CollisionShapeType.Box => $"half {s.HalfExtents}",
					CollisionShapeType.Sphere => $"r {s.Radius}",
					CollisionShapeType.Capsule => $"r {s.Radius} hh {s.HalfHeight}",
					CollisionShapeType.Convex => Describe( CookedConvex.Parse( s.Data ) ),
					CollisionShapeType.TriangleMesh => Describe( CookedTriangleMesh.Parse( s.Data ) ),
					_ => "",
				};
				Console.WriteLine( $"  {s.Type,-12} {s.Material,-14} {(s.TriangleMaterials.Length > 0 ? "[" + string.Join( ",", s.TriangleMaterials ) + "] " : "")}at ({t.X:F3}, {t.Y:F3}, {t.Z:F3}) value {s.Value} size {s.Data.Count} {extra}" );
			}
		}

		return 0;
	}

	static string Describe( CookedConvex c ) => $"convex {c.Vertices.Length} verts {c.Polygons.Length} polys {c.EdgeCount} edges, box {c.BoundsMin}..{c.BoundsMax}";

	static string Describe( CookedTriangleMesh m ) => $"trimesh {m.Vertices.Length} verts {m.Indices.Length / 3} tris";

	// Local-space corner points of one shape (boxes, spheres and capsules by their extents; capsule axis X, centred).
	static IEnumerable<Vector3> Points( CollisionShape s )
	{
		switch ( s.Type )
		{
			case CollisionShapeType.Box:
				return Corners( s.HalfExtents );
			case CollisionShapeType.Sphere:
				return Corners( new Vector3( s.Radius ) );
			case CollisionShapeType.Capsule:
				return Corners( new Vector3( s.Radius + s.HalfHeight, s.Radius, s.Radius ) );
			case CollisionShapeType.Convex:
				return CookedConvex.Parse( s.Data ).Vertices;
			case CollisionShapeType.TriangleMesh:
				return CookedTriangleMesh.Parse( s.Data ).Vertices;
			default:
				return [];
		}
	}

	static IEnumerable<Vector3> Corners( Vector3 h )
	{
		for ( var i = 0; i < 8; i++ )
			yield return new Vector3( (i & 1) != 0 ? h.X : -h.X, (i & 2) != 0 ? h.Y : -h.Y, (i & 4) != 0 ? h.Z : -h.Z );
	}

	// Tw3.Tool ccache-sweep: verify the whole cache (tables, hashes, inflate, payload framing, PhysX blobs) and tally kinds and shape types.
	public static int Sweep()
	{
		using var cache = CollisionCache.Open( CachePath );
		var failures = 0;
		void Fail( string what )
		{
			failures++;
			if ( failures <= 30 )
				Console.WriteLine( "FAIL " + what );
		}

		var checksum = cache.ComputeTableChecksum();
		Console.WriteLine( $"table checksum {checksum:X16} vs header {cache.TableChecksum:X16}: {(checksum == cache.TableChecksum ? "match" : "MISMATCH")}" );
		if ( checksum != cache.TableChecksum )
			failures++;

		static int Round4K( int v ) => (v + 4095) & ~4095;
		var maxC = cache.Entries.Max( e => e.CompressedSize );
		var maxU = cache.Entries.Max( e => e.Size );
		Console.WriteLine( $"largest compressed {maxC} (header {cache.MaxCompressedSize}, rounded {Round4K( maxC )}), largest inflated {maxU} (header {cache.MaxSize}, rounded {Round4K( maxU )})" );

		var names = cache.Entries.Select( e => e.Name ).ToList();
		Console.WriteLine( $"names: {names.Distinct( StringComparer.OrdinalIgnoreCase ).Count()} distinct of {names.Count}, lower-case {names.Count( n => n == n.ToLowerInvariant() )}, backslash-only {names.Count( n => !n.Contains( '/' ) )}" );

		var extOk = cache.Entries.Count( e => Path.GetExtension( e.Name ).ToLowerInvariant() == e.Kind switch
		{
			CollisionKind.Terrain => ".w2ter",
			CollisionKind.Mesh => ".w2mesh",
			CollisionKind.Cloth => ".redcloth",
			CollisionKind.Apex => ".redapex",
			CollisionKind.Destruction => ".reddest",
			_ => "?",
		} );
		Console.WriteLine( $"kind matches extension: {extOk} of {cache.Entries.Count}" );

		// Payloads are stored once: entries sharing an offset must agree on sizes and hash; order in the table = order in the file.
		var byOffset = cache.Entries.GroupBy( e => e.Offset ).ToList();
		var sharedBad = byOffset.Count( g => g.Select( e => (e.CompressedSize, e.Size, e.Hash) ).Distinct().Count() != 1 );
		var sorted = byOffset.Select( g => g.First() ).OrderBy( e => e.Offset ).ToList();
		var gaps = 0;
		var expected = 0x40L;
		foreach ( var e in sorted )
		{
			if ( e.Offset != expected )
				gaps++;
			expected = e.Offset + e.CompressedSize;
		}
		var tableOrdered = cache.Entries.Zip( cache.Entries.Skip( 1 ) ).All( p => p.First.Offset <= p.Second.Offset );
		Console.WriteLine( $"{byOffset.Count} distinct payloads, {sharedBad} shared offsets with disagreeing fields, {gaps} gaps, payload area ends at {expected} (name table at {cache.NameOffset}), table sorted by offset: {tableOrdered}" );
		if ( sharedBad > 0 || gaps > 0 || expected != cache.NameOffset )
			failures++;

		var kindShapes = new SortedDictionary<string, int>();
		var shapeTypes = new SortedDictionary<string, int>();
		var materials = new Dictionary<string, int>();
		var values = new Dictionary<float, int>();
		var heads = new SortedDictionary<string, int>();
		long convexVerts = 0, meshTris = 0;
		var maxConvexVerts = 0;
		var maxMeshVerts = 0;
		var hashOk = 0;
		var withConvex = 0;
		var withMesh = 0;
		var primitiveOnly = 0;
		foreach ( var g in byOffset )
		{
			var e = g.First();
			byte[] stored;
			byte[] data;
			try
			{
				stored = cache.ReadCompressed( e );
				data = cache.Read( e );
			}
			catch ( Exception ex )
			{
				Fail( $"{e.Name}: inflate {ex.Message}" );
				continue;
			}

			if ( stored[0] != 0x78 )
				Fail( $"{e.Name}: not a zlib stream" );
			if ( CollisionCache.Fnv1a64( stored ) == e.Hash )
				hashOk++;

			CookedCollision payload;
			try
			{
				payload = CookedCollision.Parse( data );
			}
			catch ( Exception ex )
			{
				Fail( $"{e.Name}: payload {ex.Message}" );
				continue;
			}

			var head = $"A {payload.A} B {payload.B} C {payload.C}";
			heads[head] = heads.GetValueOrDefault( head ) + 1;
			var key = $"{e.Kind} {payload.Shapes.Count switch { 1 => "1", < 10 => "2-9", < 100 => "10-99", _ => "100+" }} shapes";
			kindShapes[key] = kindShapes.GetValueOrDefault( key ) + 1;

			var hasConvex = false;
			var hasMesh = false;
			foreach ( var s in payload.Shapes )
			{
				var t = $"{e.Kind}/{s.Type}";
				shapeTypes[t] = shapeTypes.GetValueOrDefault( t ) + 1;
				materials[s.Material] = materials.GetValueOrDefault( s.Material ) + 1;
				foreach ( var m in s.TriangleMaterials )
					materials[m] = materials.GetValueOrDefault( m ) + 1;
				values[s.Value] = values.GetValueOrDefault( s.Value ) + 1;
				try
				{
					switch ( s.Type )
					{
						case CollisionShapeType.Convex:
						{
							hasConvex = true;
							var c = CookedConvex.Parse( s.Data );
							convexVerts += c.Vertices.Length;
							maxConvexVerts = Math.Max( maxConvexVerts, c.Vertices.Length );
							var lo = c.Vertices.Aggregate( Vector3.Min );
							var hi = c.Vertices.Aggregate( Vector3.Max );
							var scale = Math.Max( 1, Math.Max( lo.Length(), hi.Length() ) );
							if ( Vector3.Distance( lo, c.BoundsMin ) > 1e-4f * scale || Vector3.Distance( hi, c.BoundsMax ) > 1e-4f * scale )
								Fail( $"{e.Name}: convex AABB" );
							if ( c.Vertices.Length - c.EdgeCount + c.Polygons.Length != 2 )
								Fail( $"{e.Name}: convex Euler" );
							foreach ( var poly in c.Polygons )
							{
								if ( poly.Vertices.Any( i => i >= c.Vertices.Length ) )
									Fail( $"{e.Name}: convex index" );
								if ( c.Vertices.Max( v => Vector3.Dot( poly.Normal, v ) + poly.D ) > 1e-3f * scale )
									Fail( $"{e.Name}: vertex in front of a hull plane" );
							}
							break;
						}
						case CollisionShapeType.TriangleMesh:
						{
							hasMesh = true;
							var m = CookedTriangleMesh.Parse( s.Data );
							meshTris += m.Indices.Length / 3;
							maxMeshVerts = Math.Max( maxMeshVerts, m.Vertices.Length );
							if ( m.Indices.Any( i => i >= m.Vertices.Length ) )
								Fail( $"{e.Name}: trimesh index" );
							if ( m.MaterialIndices is not null && s.TriangleMaterials.Length > 0 && m.MaterialIndices.Any( i => i >= s.TriangleMaterials.Length ) )
								Fail( $"{e.Name}: trimesh material index" );
							break;
						}
						case CollisionShapeType.Box when s.Data.Count != 12:
						case CollisionShapeType.Sphere when s.Data.Count != 4:
						case CollisionShapeType.Capsule when s.Data.Count != 8:
							Fail( $"{e.Name}: primitive size {s.Data.Count}" );
							break;
						case CollisionShapeType.HeightField when !s.Data.AsSpan( 0, 8 ).SequenceEqual( "NXS\u0001HFHF"u8 ):
							Fail( $"{e.Name}: height field magic" );
							break;
						case CollisionShapeType.Apex when !s.Data.AsSpan( 0, 4 ).SequenceEqual( "Z[\\]"u8 ):
							Fail( $"{e.Name}: APEX magic" );
							break;
					}
				}
				catch ( Exception ex )
				{
					Fail( $"{e.Name}: {s.Type} {ex.Message}" );
				}
			}

			if ( e.Kind is CollisionKind.Mesh or CollisionKind.Destruction )
			{
				if ( hasConvex )
					withConvex++;
				if ( hasMesh )
					withMesh++;
				if ( !hasConvex && !hasMesh )
					primitiveOnly++;
			}
		}

		Console.WriteLine( $"entry hash = FNV-1a 64 of the stored bytes: {hashOk} of {byOffset.Count}" );
		Console.WriteLine( "payload heads (A B C):" );
		foreach ( var (k, v) in heads )
			Console.WriteLine( $"  {k}: {v}" );
		Console.WriteLine( "payloads by kind and shape count:" );
		foreach ( var (k, v) in kindShapes )
			Console.WriteLine( $"  {k}: {v}" );
		Console.WriteLine( "shapes by kind/type (distinct payloads):" );
		foreach ( var (k, v) in shapeTypes )
			Console.WriteLine( $"  {k}: {v}" );
		Console.WriteLine( $"mesh/destruction payloads: {withConvex} with convex, {withMesh} with triangle meshes, {primitiveOnly} primitives only" );
		Console.WriteLine( $"convex vertices {convexVerts} (max {maxConvexVerts} per hull), triangle-mesh triangles {meshTris} (max {maxMeshVerts} vertices per mesh)" );
		Console.WriteLine( "materials: " + string.Join( ", ", materials.OrderByDescending( p => p.Value ).Select( p => $"{p.Key} {p.Value}" ) ) );
		Console.WriteLine( "shape values: " + string.Join( ", ", values.OrderByDescending( p => p.Value ).Take( 10 ).Select( p => $"{p.Key} {p.Value}" ) ) );
		Console.WriteLine( failures == 0 ? "sweep OK" : $"{failures} failures" );
		return failures == 0 ? 0 : 1;
	}

	// Tw3.Tool ccache-bounds [name substring] [max]: for .w2mesh entries, the collision AABB (all shapes transformed) against the visual
	// mesh's bounding box from the .w2mesh, plus whether every cache name resolves in the bundles.
	public static int Bounds( string filter, int max )
	{
		using var cache = CollisionCache.Open( CachePath );
		using var index = BundleIndex.Open( Path.Combine( Content0, "bundles" ) );

		var missing = cache.Entries.Where( e => !index.TryGet( e.Name, out _ ) ).ToList();
		Console.WriteLine( $"{cache.Entries.Count - missing.Count} of {cache.Entries.Count} cache names are bundle paths; missing by kind: "
			+ string.Join( ", ", missing.GroupBy( e => e.Kind ).Select( g => $"{g.Key} {g.Count()}" ) ) );
		foreach ( var e in missing.Take( 5 ) )
			Console.WriteLine( $"  missing: {e.Name}" );

		var meshPaths = index.Files.Keys.Where( p => p.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ).ToList();
		Console.WriteLine( $"{meshPaths.Count} .w2mesh in bundles, {meshPaths.Count( p => cache.TryGet( p, out _ ) )} have a collision.cache entry" );

		var single = filter.Length > 0 && max == 1;
		var tally = new SortedDictionary<string, int>();
		var shown = 0;
		foreach ( var e in cache.Entries.Where( e => e.Kind == CollisionKind.Mesh && e.Name.Contains( filter.Replace( '/', '\\' ), StringComparison.OrdinalIgnoreCase ) ).Take( max ) )
		{
			if ( !index.TryGet( e.Name, out _ ) )
				continue;
			W2Mesh visual;
			try
			{
				visual = W2Mesh.Parse( index.Read( e.Name ) );
			}
			catch
			{
				tally["visual mesh did not parse"] = tally.GetValueOrDefault( "visual mesh did not parse" ) + 1;
				continue;
			}

			var payload = CookedCollision.Parse( cache.Read( e ) );
			var lo = new Vector3( float.MaxValue );
			var hi = new Vector3( float.MinValue );
			var types = new HashSet<CollisionShapeType>();
			foreach ( var s in payload.Shapes )
			{
				types.Add( s.Type );
				foreach ( var p in Points( s ) )
				{
					var w = Vector3.Transform( p, s.Transform );
					lo = Vector3.Min( lo, w );
					hi = Vector3.Max( hi, w );
				}
			}
			if ( lo.X > hi.X )
				continue;

			// Classify by how far the collision box sticks out of / falls short of the visual box, relative to the visual size.
			var size = Math.Max( 0.01f, (visual.BoundsMax - visual.BoundsMin).Length() );
			var outside = Math.Max( Vector3.Max( visual.BoundsMin - lo, Vector3.Zero ).Length(), Vector3.Max( hi - visual.BoundsMax, Vector3.Zero ).Length() ) / size;
			var cover = (hi - lo).Length() / size;
			var group = types.Contains( CollisionShapeType.TriangleMesh ) ? "trimesh" : types.Contains( CollisionShapeType.Convex ) ? "convex" : "primitives";
			var verdict = outside < 0.02f ? (cover > 0.9f ? "inside, >90% of visual diagonal" : cover > 0.5f ? "inside, 50-90%" : "inside, <50%") : outside < 0.2f ? "sticks out 2-20%" : "sticks out >20%";
			tally[$"{group,-10} {verdict}"] = tally.GetValueOrDefault( $"{group,-10} {verdict}" ) + 1;

			if ( single || (outside >= 0.2f && shown++ < 8) )
				Console.WriteLine( $"{e.Name}: {payload.Shapes.Count} shapes ({string.Join( ",", types )}), collision {lo}..{hi}, visual {visual.BoundsMin}..{visual.BoundsMax}" );
		}

		foreach ( var (k, v) in tally )
			Console.WriteLine( $"  {k}: {v}" );
		return 0;
	}

	// Tw3.Tool ccache-obj <name substring> <out.obj>: all shapes of the first matching entry as an OBJ (primitives as boxes) for viewing.
	public static int Obj( string filter, string outPath )
	{
		using var cache = CollisionCache.Open( CachePath );
		var e = cache.Entries.First( e => e.Name.Contains( filter.Replace( '/', '\\' ), StringComparison.OrdinalIgnoreCase ) );
		var payload = CookedCollision.Parse( cache.Read( e ) );
		using var w = new StreamWriter( outPath );
		var baseIndex = 1;
		var n = 0;
		foreach ( var s in payload.Shapes )
		{
			w.WriteLine( $"o shape{n++}_{s.Type}_{s.Material}" );
			List<Vector3> v;
			List<int> tris = [];
			switch ( s.Type )
			{
				case CollisionShapeType.Convex:
				{
					var c = CookedConvex.Parse( s.Data );
					v = [.. c.Vertices];
					foreach ( var poly in c.Polygons )
						for ( var k = 1; k + 1 < poly.Vertices.Length; k++ )
							tris.AddRange( [poly.Vertices[0], poly.Vertices[k], poly.Vertices[k + 1]] );
					break;
				}
				case CollisionShapeType.TriangleMesh:
				{
					var m = CookedTriangleMesh.Parse( s.Data );
					v = [.. m.Vertices];
					tris.AddRange( m.Indices );
					break;
				}
				default:
				{
					v = [.. Points( s )];
					if ( v.Count == 8 )
						tris.AddRange( [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3] );
					break;
				}
			}

			foreach ( var p in v )
			{
				var q = Vector3.Transform( p, s.Transform );
				w.WriteLine( FormattableString.Invariant( $"v {q.X} {q.Y} {q.Z}" ) );
			}
			for ( var k = 0; k + 2 < tris.Count; k += 3 )
				w.WriteLine( $"f {baseIndex + tris[k]} {baseIndex + tris[k + 1]} {baseIndex + tris[k + 2]}" );
			baseIndex += v.Count;
		}

		Console.WriteLine( $"{e.Name}: {payload.Shapes.Count} shapes -> {outPath}" );
		return 0;
	}

	// Tw3.Tool ccache-capsules [max]: single-capsule meshes: radius, second value, the shape's X axis and centre in mesh space, and the visual box,
	// with the residuals of two readings (centred: extent r + v along X; base: the capsule starts at the origin and runs v along X).
	public static int Capsules( int max )
	{
		using var cache = CollisionCache.Open( CachePath );
		using var index = BundleIndex.Open( Path.Combine( Content0, "bundles" ) );
		double centred = 0, based = 0;
		var n = 0;
		var centredWins = 0;
		foreach ( var e in cache.Entries.Where( e => e.Kind == CollisionKind.Mesh ) )
		{
			var payload = CookedCollision.Parse( cache.Read( e ) );
			if ( payload.Shapes.Count != 1 || payload.Shapes[0].Type != CollisionShapeType.Capsule || !index.TryGet( e.Name, out _ ) )
				continue;
			var s = payload.Shapes[0];
			var visual = W2Mesh.Parse( index.Read( e.Name ) );
			var axis = Vector3.Normalize( Vector3.TransformNormal( Vector3.UnitX, s.Transform ) );
			var c = s.Transform.Translation;
			(Vector3 Lo, Vector3 Hi) Box( Vector3 a, Vector3 b )
			{
				var r = new Vector3( s.Radius );
				return (Vector3.Min( a, b ) - r, Vector3.Max( a, b ) + r);
			}
			var hc = Box( c - axis * s.HalfHeight, c + axis * s.HalfHeight );
			var hb = Box( c, c + axis * s.HalfHeight );
			float Err( (Vector3 Lo, Vector3 Hi) b ) => (b.Lo - visual.BoundsMin).Length() + (b.Hi - visual.BoundsMax).Length();
			var ec = Err( hc );
			var eb = Err( hb );
			centred += ec;
			based += eb;
			if ( ec < eb )
				centredWins++;
			if ( n++ < max )
				Console.WriteLine( $"{e.Name[Math.Max( 0, e.Name.Length - 60 )..]}: r {s.Radius:F3} v {s.HalfHeight:F3} axis {axis:F2} at {c:F2}, visual {visual.BoundsMin:F2}..{visual.BoundsMax:F2}, err centred {ec:F3} base {eb:F3}" );
		}
		Console.WriteLine( $"{n} single-capsule meshes: centred reading closer in {centredWins}, mean error centred {centred / Math.Max( 1, n ):F3} base {based / Math.Max( 1, n ):F3}" );
		return 0;
	}

	// Tw3.Tool ccache-world <layer path prefix>: of the meshes placed as sector objects in the layers under the prefix (CSectorData only;
	// entity templates are not followed), how many placements and distinct meshes have a collision.cache entry, and of which shape types.
	public static int World( string prefix )
	{
		using var cache = CollisionCache.Open( CachePath );
		using var index = BundleIndex.Open( Path.Combine( Content0, "bundles" ) );
		var map = WorldProbe.PathHashes( index );
		var placements = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var f = Tw3.CR2W.Cr2wFile.Parse( entry.Bundle.Read( entry ) );
			foreach ( var c in f.Chunks.Where( c => c.TypeName == "CSectorData" ) )
			{
				var sector = SectorData.Parse( f, c );
				foreach ( var o in sector.Objects )
				{
					if ( !o.HasResource || o.ResourceIndex <= 0 || o.ResourceIndex >= sector.Resources.Count || !map.TryGetValue( sector.Resources[o.ResourceIndex].Hash, out var res ) )
						continue;
					if ( res.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) )
						placements[res] = placements.GetValueOrDefault( res ) + 1;
				}
			}
		}

		var tally = new SortedDictionary<string, (int Meshes, int Placements)>();
		foreach ( var (mesh, n) in placements )
		{
			string key;
			if ( !cache.TryGet( mesh, out var e ) )
				key = "no entry";
			else
			{
				var types = CookedCollision.Parse( cache.Read( e ) ).Shapes.Select( s => s.Type ).ToHashSet();
				key = types.Contains( CollisionShapeType.TriangleMesh ) ? "triangle mesh" : types.Contains( CollisionShapeType.Convex ) ? "convex (+ primitives)" : "primitives only";
			}
			var t = tally.GetValueOrDefault( key );
			tally[key] = (t.Meshes + 1, t.Placements + n);
		}

		Console.WriteLine( $"{prefix}: {placements.Count} distinct meshes, {placements.Values.Sum()} sector-object placements" );
		foreach ( var (k, v) in tally )
			Console.WriteLine( $"  {k,-22} {v.Meshes,6} meshes {v.Placements,8} placements" );
		foreach ( var (mesh, n) in placements.Where( p => !cache.TryGet( p.Key, out _ ) ).OrderByDescending( p => p.Value ).Take( 12 ) )
			Console.WriteLine( $"  no entry: {mesh} x{n}" );
		return 0;
	}
}
