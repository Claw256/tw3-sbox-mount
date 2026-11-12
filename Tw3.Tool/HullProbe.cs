using System.Diagnostics;
using Tw3.Archive;
using Tw3.Formats;

static class HullProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	const float MetresToInches = 39.3700787f;

	// Tw3.Tool collision-hulls <mesh path | folder prefix ending in /> [max meshes]: convex decomposition of the most detailed LOD, as the mount does it.
	public static int Run( string path, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var paths = path.EndsWith( '/' )
			? index.Files.Keys.Where( p => p.StartsWith( path, StringComparison.OrdinalIgnoreCase ) && p.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) && !p.Contains( "shadow_mesh" ) ).OrderBy( p => p ).Take( max ).ToList()
			: [path];

		var histogram = new SortedDictionary<int, int>();
		var worst = TimeSpan.Zero;
		var worstPath = "";
		var failed = 0;
		foreach ( var p in paths )
		{
			try
			{
				var mesh = W2Mesh.Parse( index.Read( p ) );
				var buffer = index.Read( mesh.BufferPath( p )! );
				var real = mesh.Chunks.Where( c => !c.IsShadowOnly && c.VertexCount > 0 ).ToList();
				if ( real.Count == 0 || mesh.IsSkinned )
					continue;

				var lod = Enumerable.Range( 0, 8 ).First( l => real.Any( c => (c.LodMask & (1 << l)) != 0 ) );
				var positions = new List<System.Numerics.Vector3>();
				var indices = new List<int>();
				foreach ( var chunk in real.Where( c => (c.LodMask & (1 << lod)) != 0 ) )
				{
					var g = mesh.Decode( chunk, buffer );
					var first = positions.Count;
					positions.AddRange( g.Positions.Select( v => new System.Numerics.Vector3( v.Y, -v.X, v.Z ) * MetresToInches ) );
					indices.AddRange( g.Indices.Select( i => first + (int)i ) );
				}

				var clock = Stopwatch.StartNew();
				var hulls = ConvexDecomposition.Decompose( positions, indices );
				clock.Stop();
				if ( clock.Elapsed > worst ) (worst, worstPath) = (clock.Elapsed, $"{p} ({positions.Count} vertices)");
				histogram[hulls.Count] = histogram.GetValueOrDefault( hulls.Count ) + 1;
				if ( paths.Count == 1 )
				{
					Console.WriteLine( $"{p}: {positions.Count} vertices, {indices.Count / 3} triangles -> {hulls.Count} hulls in {clock.ElapsedMilliseconds} ms" );
					foreach ( var h in hulls )
					{
						var low = h.Aggregate( System.Numerics.Vector3.Min );
						var high = h.Aggregate( System.Numerics.Vector3.Max );
						Console.WriteLine( $"  {h.Length,3} points, box {low}..{high}" );
					}
				}
			}
			catch ( Exception ex )
			{
				failed++;
				Console.WriteLine( $"{p}: {ex.GetType().Name} {ex.Message}" );
			}
		}

		if ( paths.Count > 1 )
		{
			Console.WriteLine( $"{paths.Count} meshes, {failed} failed, slowest {worst.TotalMilliseconds:F0} ms {worstPath}; hull count -> meshes:" );
			foreach ( var (n, c) in histogram )
				Console.WriteLine( $"  {n,3}: {c}" );
		}

		return failed == 0 ? 0 : 1;
	}
}
