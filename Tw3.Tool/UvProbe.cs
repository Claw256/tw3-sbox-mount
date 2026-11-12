using System.Buffers.Binary;
using System.Numerics;
using Tw3.Archive;
using Tw3.Formats;

static class UvProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool uv-stretch <mesh path>: per chunk, texture density (UV area / surface area) of every triangle: percentiles and the lowest-density triangles.
	public static int Run( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var mesh = W2Mesh.Parse( index.Read( path ) );
		var buffer = index.Read( mesh.BufferPath( path )! );
		for ( var c = 0; c < mesh.Chunks.Count; c++ )
		{
			var chunk = mesh.Chunks[c];
			if ( chunk.IsShadowOnly || chunk.VertexCount == 0 ) continue;
			var g = mesh.Decode( chunk, buffer );
			var list = new List<(float Ratio, int Tri, float Area, float UvArea, Vector3 Centre)>();
			var uvMin = new Vector2( float.MaxValue );
			var uvMax = new Vector2( float.MinValue );
			var degenerate = 0;
			for ( var t = 0; t + 2 < g.Indices.Length; t += 3 )
			{
				int a = g.Indices[t], b = g.Indices[t + 1], d = g.Indices[t + 2];
				var area = Vector3.Cross( g.Positions[b] - g.Positions[a], g.Positions[d] - g.Positions[a] ).Length() * 0.5f;
				var e1 = g.Uvs[b] - g.Uvs[a];
				var e2 = g.Uvs[d] - g.Uvs[a];
				var uvArea = MathF.Abs( e1.X * e2.Y - e1.Y * e2.X ) * 0.5f;
				foreach ( var i in new[] { a, b, d } ) { uvMin = Vector2.Min( uvMin, g.Uvs[i] ); uvMax = Vector2.Max( uvMax, g.Uvs[i] ); }
				if ( area < 1e-8f ) { degenerate++; continue; }
				list.Add( (uvArea / area, t / 3, area, uvArea, (g.Positions[a] + g.Positions[b] + g.Positions[d]) / 3) );
			}

			if ( list.Count == 0 ) continue;
			var sorted = list.Select( x => x.Ratio ).OrderBy( x => x ).ToList();
			float P( double f ) => sorted[(int)Math.Clamp( f * (sorted.Count - 1), 0, sorted.Count - 1 )];
			Console.WriteLine( $"chunk {c} mat={chunk.MaterialId} lodmask={chunk.LodMask:X} tris={list.Count} degenerate={degenerate} uv=[{uvMin}..{uvMax}] density p1={P( 0.01 ):G3} p10={P( 0.1 ):G3} median={P( 0.5 ):G3} p90={P( 0.9 ):G3} p99={P( 0.99 ):G3} max={sorted[^1]:G3}" );
		}

		return 0;
	}
}

static class HandednessProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	/// <summary>
	/// +1 when the mapping from (dP/du, dP/dv) agrees with the engine's bitangent cross( N, T ), else -1, for one triangle (null for a degenerate UV mapping).
	/// </summary>
	static bool? Handed( MeshGeometry g, int i0, int i1, int i2 )
	{
		var p1 = g.Positions[i1] - g.Positions[i0];
		var p2 = g.Positions[i2] - g.Positions[i0];
		var u1 = g.Uvs[i1] - g.Uvs[i0];
		var u2 = g.Uvs[i2] - g.Uvs[i0];
		var det = u1.X * u2.Y - u2.X * u1.Y;
		if ( MathF.Abs( det ) < 1e-9f )
			return null;

		var dPdu = (p1 * u2.Y - p2 * u1.Y) / det;
		var dPdv = (p2 * u1.X - p1 * u2.X) / det;
		return Vector3.Dot( Vector3.Cross( g.Normals[i0], dPdu ), dPdv ) >= 0;
	}

	// Tw3.Tool uv-handed <mesh path | folder/> [max]: does the 2-bit w of each vertex's tangent word agree with the handedness of the UV mapping?
	public static int Run( string path, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		if ( path.EndsWith( '/' ) )
			return Sweep( index, path, max );

		var mesh = W2Mesh.Parse( index.Read( path ) );
		var buffer = index.Read( mesh.BufferPath( path )! );
		for ( var c = 0; c < mesh.Chunks.Count; c++ )
		{
			var chunk = mesh.Chunks[c];
			if ( chunk.IsShadowOnly || chunk.VertexCount == 0 ) continue;
			var g = mesh.Decode( chunk, buffer );
			var nrmAt = chunk.StreamOffsets[2];
			var tally = new SortedDictionary<string, int>();
			for ( var t = 0; t + 2 < g.Indices.Length; t += 3 )
			{
				var h = Handed( g, g.Indices[t], g.Indices[t + 1], g.Indices[t + 2] );
				var w = BinaryPrimitives.ReadUInt32LittleEndian( buffer.AsSpan( nrmAt + g.Indices[t] * 8 + 4 ) ) >> 30;
				var key = h is null ? "uv-degenerate" : $"h={(h.Value ? "+" : "-")} tangent.w={w}";
				tally[key] = tally.GetValueOrDefault( key ) + 1;
			}

			Console.WriteLine( $"chunk {c} mat={chunk.MaterialId} lodmask={chunk.LodMask:X}: " + string.Join( ";  ", tally.Select( kv => $"{kv.Key}: {kv.Value}" ) ) );
		}

		return 0;
	}

	// Over every static mesh under a folder: how often does tangent.w >= 2 coincide with h = +?
	static int Sweep( BundleIndex index, string prefix, int max )
	{
		long agree = 0, disagree = 0, minority = 0;
		double areaAgree = 0, areaDisagree = 0;
		var meshes = 0;
		var wellAgreeing = 0;
		var lowShown = 0;
		foreach ( var p in index.Files.Keys.Where( p => p.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) && p.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) && !p.Contains( "shadow_mesh" ) ).OrderBy( p => p ).Take( max ) )
		{
			try
			{
				var mesh = W2Mesh.Parse( index.Read( p ) );
				if ( mesh.IsSkinned || mesh.BufferPath( p ) is not { } bufferPath ) continue;
				var buffer = index.Read( bufferPath );
				long a = 0, d = 0, m = 0;
				double meshAgree = 0, meshTotal = 0, aligned = 0;
				foreach ( var chunk in mesh.Chunks.Where( c => !c.IsShadowOnly && c.VertexCount > 0 ) )
				{
					var g = mesh.Decode( chunk, buffer );
					var nrmAt = chunk.StreamOffsets[2];
					for ( var t = 0; t + 2 < g.Indices.Length; t += 3 )
					{
						if ( Handed( g, g.Indices[t], g.Indices[t + 1], g.Indices[t + 2] ) is not { } h )
							continue;

						var w3 = (BinaryPrimitives.ReadUInt32LittleEndian( buffer.AsSpan( nrmAt + g.Indices[t] * 8 + 4 ) ) >> 30) >= 2;
						var area = Vector3.Cross( g.Positions[g.Indices[t + 1]] - g.Positions[g.Indices[t]], g.Positions[g.Indices[t + 2]] - g.Positions[g.Indices[t]] ).Length() * 0.5f;
						if ( h == w3 ) { a++; areaAgree += area; meshAgree += area; } else { d++; areaDisagree += area; }
						meshTotal += area;
						{
							var q1 = g.Positions[g.Indices[t + 1]] - g.Positions[g.Indices[t]]; var q2 = g.Positions[g.Indices[t + 2]] - g.Positions[g.Indices[t]];
							var r1 = g.Uvs[g.Indices[t + 1]] - g.Uvs[g.Indices[t]]; var r2 = g.Uvs[g.Indices[t + 2]] - g.Uvs[g.Indices[t]];
							var dt = r1.X * r2.Y - r2.X * r1.Y;
							var du = Vector3.Normalize( (q1 * r2.Y - q2 * r1.Y) / dt );
							if ( MathF.Abs( Vector3.Dot( du, Vector3.Normalize( g.Tangents[g.Indices[t]] ) ) ) > 0.7f ) aligned += area;
						}
						if ( w3 ) m++;
					}
				}

				if ( a + d == 0 ) continue;
				if ( meshAgree < 0.8 * meshTotal && lowShown++ < 12 ) Console.WriteLine( $"  poor: {p}  agreement by area {100 * meshAgree / meshTotal:F0} %, stored tangent follows dP/du for {100 * aligned / meshTotal:F0} % of the area" );
				meshes++;
				agree += a; disagree += d; minority += m;
				if ( d <= (a + d) / 20 ) wellAgreeing++;
			}
			catch ( Exception ) { }
		}

		var total = agree + disagree;
		Console.WriteLine( $"{meshes} meshes, {total} triangles: tangent.w >= 2 coincides with h = + in {agree} ({100.0 * agree / Math.Max( 1, total ):F1} %), disagrees in {disagree}; {wellAgreeing} meshes agree in at least 95 % of their triangles; {minority} triangles ({100.0 * minority / Math.Max( 1, total ):F1} %) have tangent.w >= 2" + $"; by surface area the stored bit agrees with the geometry for {100.0 * areaAgree / Math.Max( 1e-9, areaAgree + areaDisagree ):F1} %" );
		return 0;
	}
}

static class UvCollapseProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool uv-collapse <mesh path> [minArea m2]: per chunk, large triangles whose UV area is tiny next to their surface area (a collapsed or stretched mapping), biggest first.
	public static int Run( string path, float minArea, float threshold = 0.02f )
	{
		using var index = BundleIndex.Open( Bundles );
		var mesh = W2Mesh.Parse( index.Read( path ) );
		var buffer = index.Read( mesh.BufferPath( path )! );
		for ( var c = 0; c < mesh.Chunks.Count; c++ )
		{
			var chunk = mesh.Chunks[c];
			if ( chunk.IsShadowOnly || chunk.VertexCount == 0 ) continue;
			var g = mesh.Decode( chunk, buffer );
			var rows = new List<(float Area, float Density, int Tri, Vector3 Centre, Vector2 Uv0, Vector2 Uv1, Vector2 Uv2)>();
			double bigArea = 0, collapsedArea = 0;
			for ( var t = 0; t + 2 < g.Indices.Length; t += 3 )
			{
				int a = g.Indices[t], b = g.Indices[t + 1], d = g.Indices[t + 2];
				var area = Vector3.Cross( g.Positions[b] - g.Positions[a], g.Positions[d] - g.Positions[a] ).Length() * 0.5f;
				if ( area < minArea ) continue;
				var e1 = g.Uvs[b] - g.Uvs[a];
				var e2 = g.Uvs[d] - g.Uvs[a];
				var density = MathF.Abs( e1.X * e2.Y - e1.Y * e2.X ) * 0.5f / area;
				bigArea += area;
				if ( density < threshold )
				{
					collapsedArea += area;
					rows.Add( (area, density, t / 3, (g.Positions[a] + g.Positions[b] + g.Positions[d]) / 3, g.Uvs[a], g.Uvs[b], g.Uvs[d]) );
				}
			}

			Console.WriteLine( $"chunk {c} mat={chunk.MaterialId} lodmask={chunk.LodMask:X}: triangles over {minArea} m2 cover {bigArea:F3} m2, of which {collapsedArea:F3} m2 ({100 * collapsedArea / Math.Max( 1e-9, bigArea ):F1} %) have a UV density below {threshold} ({rows.Count} triangles)" );
			foreach ( var r in rows.OrderByDescending( r => r.Area ).Take( 6 ) )
				Console.WriteLine( $"    tri {r.Tri}: {r.Area:F4} m2, density {r.Density:G3}, at {r.Centre}, uv {r.Uv0} {r.Uv1} {r.Uv2}" );
		}

		return 0;
	}
}

static class UvAnisotropyProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool uv-aniso <mesh path> [minArea]: per chunk, the stretch of the UV mapping of each triangle: the ratio of the larger to the smaller singular value of
	// (dP/du, dP/dv). 1 = the texture is applied without distortion (only scaled); large = sheared or stretched along one direction.
	public static int Run( string path, float minArea )
	{
		using var index = BundleIndex.Open( Bundles );
		var mesh = W2Mesh.Parse( index.Read( path ) );
		var buffer = index.Read( mesh.BufferPath( path )! );
		for ( var c = 0; c < mesh.Chunks.Count; c++ )
		{
			var chunk = mesh.Chunks[c];
			if ( chunk.IsShadowOnly || chunk.VertexCount == 0 ) continue;
			var g = mesh.Decode( chunk, buffer );
			var rows = new List<(float Area, float Stretch, int Tri, Vector3 Centre)>();
			for ( var t = 0; t + 2 < g.Indices.Length; t += 3 )
			{
				int a = g.Indices[t], b = g.Indices[t + 1], d = g.Indices[t + 2];
				var p1 = g.Positions[b] - g.Positions[a];
				var p2 = g.Positions[d] - g.Positions[a];
				var area = Vector3.Cross( p1, p2 ).Length() * 0.5f;
				if ( area < minArea ) continue;
				var u1 = g.Uvs[b] - g.Uvs[a];
				var u2 = g.Uvs[d] - g.Uvs[a];
				var det = u1.X * u2.Y - u2.X * u1.Y;
				if ( MathF.Abs( det ) < 1e-10f ) continue;
				var dPdu = (p1 * u2.Y - p2 * u1.Y) / det;
				var dPdv = (p2 * u1.X - p1 * u2.X) / det;
				double e = Vector3.Dot( dPdu, dPdu ), f = Vector3.Dot( dPdu, dPdv ), gg = Vector3.Dot( dPdv, dPdv );
				var tr = e + gg;
				var disc = Math.Sqrt( Math.Max( 0, (e - gg) * (e - gg) + 4 * f * f ) );
				double l1 = (tr + disc) / 2, l2 = Math.Max( 1e-20, (tr - disc) / 2 );
				rows.Add( (area, (float)Math.Sqrt( l1 / l2 ), t / 3, (g.Positions[a] + g.Positions[b] + g.Positions[d]) / 3) );
			}

			if ( rows.Count == 0 ) continue;
			var sorted = rows.Select( r => r.Stretch ).OrderBy( x => x ).ToList();
			float P( double q ) => sorted[(int)Math.Clamp( q * (sorted.Count - 1), 0, sorted.Count - 1 )];
			var areaOver = rows.Where( r => r.Stretch > 3 ).Sum( r => r.Area );
			Console.WriteLine( $"chunk {c} mat={chunk.MaterialId} lodmask={chunk.LodMask:X}: {rows.Count} triangles over {minArea} m2; stretch median {P( 0.5 ):F2} p90 {P( 0.9 ):F2} max {sorted[^1]:F1}; {areaOver:F2} of {rows.Sum( r => r.Area ):F2} m2 have stretch > 3" );
			foreach ( var r in rows.OrderByDescending( r => r.Stretch * r.Area ).Take( 4 ) )
				Console.WriteLine( $"    tri {r.Tri}: {r.Area:F3} m2, stretch {r.Stretch:F1}, at {r.Centre}" );
		}

		return 0;
	}
}
