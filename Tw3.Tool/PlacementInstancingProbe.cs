using System.Diagnostics;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>
/// Tw3.Tool place-instancing &lt;world&gt; [minInstances] [out.json] [radius metres]
/// Measures how much of a world's placement (the mount's table, <see cref="WorldPlacementWorld"/>, default switches) can be drawn instanced: objects per mesh, transforms that are not a
/// plain position + rotation + uniform scale (mirrored, sheared, non-uniform), shadow proxies, sources, and the split for several thresholds; then builds the instance data
/// (<see cref="PlacementExport"/>, the mount's data/placement/&lt;world&gt;.json) with the chosen threshold and optionally writes it. The radius subset (default 150 m around the
/// world origin) picks the tiles the editor probe <c>tw3_place_spawn &lt;world&gt; &lt;radius&gt;</c> clones, for comparison with the live spawn.
/// </summary>
static class PlacementInstancingProbe
{
	const string Content0 = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0";

	public static int Run( string[] args )
	{
		var worldArg = args.Length > 1 ? args[1] : "prolog_village";
		var minInstances = args.Length > 2 ? int.Parse( args[2] ) : PlacementInstanceSet.DefaultMinInstances;
		var outPath = args.Length > 3 && args[3] != "-" ? args[3] : null;
		var radius = args.Length > 4 ? float.Parse( args[4], System.Globalization.CultureInfo.InvariantCulture ) : 150f;

		var timer = Stopwatch.StartNew();
		using var index = BundleIndex.Open( Path.Combine( Content0, "bundles" ) );
		using var collisions = CollisionCache.Open( Path.Combine( Content0, "collision.cache" ) );
		var worlds = WorldPlacementWorld.FindWorlds( index );
		var match = worlds.Where( w => string.Equals( FoliageExport.WorldKey( w.Folder ), worldArg.Trim( '/' ), StringComparison.OrdinalIgnoreCase ) || string.Equals( w.Folder.TrimEnd( '/' ), worldArg.Trim( '/' ), StringComparison.OrdinalIgnoreCase ) ).ToList();
		if ( match.Count == 0 )
		{
			Console.Error.WriteLine( $"no world with terrain tiles matches {worldArg}; worlds: {string.Join( ", ", worlds.Select( w => w.Folder ) )}" );
			return 1;
		}

		var (folder, worldEntry, rows, cols) = match[0];
		var world = WorldPlacementWorld.Build( index, folder, worldEntry, rows, cols, new WorldPlacementOptions { Warn = Console.WriteLine } );
		Console.WriteLine( $"{folder}: table built in {timer.ElapsedMilliseconds} ms; grid {rows}x{cols} registered, {world.Tiles} tiles per edge, tile {world.TileSize} m, corner ({world.CornerX}, {world.CornerY})" );
		Console.WriteLine( $"  placed {world.Counts.GetValueOrDefault( "placed" )}, outside the terrain square {world.Outside.Count}, in tiles {world.Cells.Values.Sum( l => l.Count )} ({world.Cells.Count} non-empty tiles)" );

		foreach ( var (key, count) in world.Counts.Where( kv => kv.Key.StartsWith( "skipped" ) || kv.Key.StartsWith( "placed:" ) ) )
			Console.WriteLine( $"    {key}: {count}" );

		var tileObjects = world.Cells.Values.SelectMany( l => l ).ToList();
		Report( "all tiles", tileObjects );

		// The tiles the editor probe tw3_place_spawn clones for this radius around the RED origin.
		var village = new List<PlacedObject>();
		var villageTiles = 0;
		foreach ( var ((row, col), list) in world.Cells )
		{
			var x = world.CornerX + ( col + 0.5f ) * world.TileSize;
			var y = world.CornerY + ( row + 0.5f ) * world.TileSize;
			if ( MathF.Sqrt( x * x + y * y ) > radius + world.TileSize * 0.7072f ) continue;
			village.AddRange( list );
			villageTiles++;
		}

		Console.WriteLine();
		Console.WriteLine( $"Radius {radius} m around the origin (tw3_place_spawn selection): {villageTiles} non-empty tiles" );
		Report( $"radius {radius} m", village );

		// Split for several thresholds (mesh headers are measured once).
		var infos = new Dictionary<string, PlacementMeshInfo>( StringComparer.OrdinalIgnoreCase );
		PlacementMeshInfo Measure( string mesh ) => infos.TryGetValue( mesh, out var i ) ? i : infos[mesh] = PlacementMeshInfo.Measure( index, mesh, false, p => collisions.TryGet( p, out var e ) && e.Kind == CollisionKind.Mesh );

		Console.WriteLine();
		Console.WriteLine( "Split by threshold N (instanced = tile object with a plain transform whose mesh has >= N such objects in the world, parses and is not skinned):" );
		Console.WriteLine( "      N  inst.meshes  inst.objects  prefab objects (all tiles)  |  radius: inst.objects  inst.meshes  prefab objects" );
		foreach ( var n in new[] { 1, 2, 3, 4, 6, 8, 12, 16, 32, 64 } )
		{
			var set = PlacementInstanceSet.Choose( world, n, Measure );
			var inst = tileObjects.Count( set.IsInstanced );
			var vInst = village.Where( set.IsInstanced ).ToList();
			Console.WriteLine( $"  {n,5}  {set.Meshes.Count,11}  {inst,12}  {tileObjects.Count - inst,26}  |  {vInst.Count,20}  {vInst.Select( o => o.Mesh ).Distinct( StringComparer.OrdinalIgnoreCase ).Count(),11}  {village.Count - vInst.Count,14}" );
		}

		var skinned = infos.Values.Count( i => i.Ok && i.Skinned );
		var failed = infos.Where( kv => !kv.Value.Ok ).ToList();
		Console.WriteLine( $"  measured {infos.Count} meshes: {skinned} skinned (kept as prefabs), {failed.Count} failed to measure{( failed.Count > 0 ? ": " + string.Join( "; ", failed.Take( 5 ).Select( f => $"{f.Key}: {f.Value.Error}" ) ) : "" )}" );

		var chosen = PlacementInstanceSet.Choose( world, minInstances, Measure );
		var stats = new PlacementExportStats();
		var build = Stopwatch.StartNew();
		var json = PlacementExport.Build( world, chosen, false, stats );
		var lodCounts = chosen.Meshes.GroupBy( m => chosen.Infos[m].LodStart.Length ).OrderBy( g => g.Key ).Select( g => $"{g.Key} LOD: {g.Count()}" );
		Console.WriteLine();
		Console.WriteLine( $"Export with N = {minInstances}: {stats.Instances} instances of {stats.Models} models in {stats.Cells} cells ({PlacementExport.CellSize} m), {stats.ShadowOnlyInstances} shadow-only, {stats.CollisionInstances} with a collision.cache entry; {FoliageExport.Utf8Size( json ) / 1024} KB, built in {build.ElapsedMilliseconds} ms" );
		Console.WriteLine( $"  models by LOD count: {string.Join( ", ", lodCounts )}; models with collision {chosen.Meshes.Count( m => chosen.Infos[m].Collision )}" );
		// Round trip: the axes rebuilt from (rotation, uniform scale) against the RED matrix rows in engine axes, (y, -x, z), for every instanced object.
		var worst = 0f;
		var worstPos = 0f;
		var checkedObjects = 0;
		foreach ( var o in tileObjects.Where( chosen.IsInstanced ) )
		{
			PlacementTransform.IsPlain( o.Matrix, out var p, out var q, out var s );
			var m = o.Matrix;
			System.Numerics.Vector3 Row( int r ) => new( m[r * 3 + 1], -m[r * 3], m[r * 3 + 2] );
			var expected = new[] { Row( 1 ), -Row( 0 ), Row( 2 ) };
			var axes = new[] { System.Numerics.Vector3.UnitX, System.Numerics.Vector3.UnitY, System.Numerics.Vector3.UnitZ };
			for ( var k = 0; k < 3; k++ )
				worst = MathF.Max( worst, ( System.Numerics.Vector3.Transform( axes[k] * s, q ) - expected[k] ).Length() / MathF.Max( s, 1e-6f ) );
			worstPos = MathF.Max( worstPos, ( p / PlacementTransform.MetresToInches - new System.Numerics.Vector3( m[10], -m[9], m[11] ) ).Length() );
			checkedObjects++;
		}

		Console.WriteLine( $"  round trip of {checkedObjects} instanced objects: largest axis error {worst:G3} (relative to the scale), largest position error {worstPos:G3} m" );

		if ( outPath is not null )
		{
			File.WriteAllText( outPath, json );
			Console.WriteLine( $"  wrote {outPath}" );
		}

		Console.WriteLine( $"total {timer.ElapsedMilliseconds} ms" );
		return 0;
	}

	static void Report( string label, List<PlacedObject> objects )
	{
		int mirrored = 0, sheared = 0, nonUniform = 0, plain = 0, shadow = 0;
		var bySource = new SortedDictionary<string, int>();
		var nonUniformRatio = new List<float>();
		foreach ( var o in objects )
		{
			PlacementTransform.ToEngine( o.Matrix, out _, out _, out var scale, out var isMirrored, out var isSheared );
			if ( isMirrored ) mirrored++;
			if ( isSheared ) sheared++;
			if ( !isMirrored && !isSheared )
			{
				if ( PlacementTransform.IsUniform( scale ) ) plain++;
				else
				{
					nonUniform++;
					nonUniformRatio.Add( MathF.Max( scale.X, MathF.Max( scale.Y, scale.Z ) ) / MathF.Max( 1e-6f, MathF.Min( scale.X, MathF.Min( scale.Y, scale.Z ) ) ) );
				}
			}

			if ( PlacementRules.IsShadowProxy( o.Mesh ) ) shadow++;
			var source = o.Source == PlacementSource.SectorObject ? $"sector type {o.SectorType}" : o.Source.ToString();
			bySource[source] = bySource.GetValueOrDefault( source ) + 1;
		}

		var perMesh = objects.GroupBy( o => o.Mesh, StringComparer.OrdinalIgnoreCase ).Select( g => g.Count() ).ToList();
		Console.WriteLine( $"[{label}] {objects.Count} objects, {perMesh.Count} distinct meshes; {perMesh.Count( c => c > 1 )} meshes are shared ({perMesh.Where( c => c > 1 ).Sum()} objects), {perMesh.Count( c => c == 1 )} are placed once" );
		var buckets = new (int Lo, int Hi)[] { (1, 1), (2, 3), (4, 7), (8, 15), (16, 31), (32, 63), (64, 127), (128, int.MaxValue) };
		foreach ( var (lo, hi) in buckets )
		{
			var meshes = perMesh.Where( c => c >= lo && c <= hi ).ToList();
			Console.WriteLine( $"  objects per mesh {lo,3}{( hi == lo ? "    " : hi == int.MaxValue ? "+   " : $"-{hi,-3}" )}: {meshes.Count,5} meshes, {meshes.Sum(),6} objects" );
		}

		if ( perMesh.Count > 0 )
			Console.WriteLine( $"  most placed mesh: {perMesh.Max()} objects; median objects per mesh {perMesh.OrderBy( c => c ).ElementAt( perMesh.Count / 2 )}" );
		Console.WriteLine( $"  transforms: {plain} plain (uniform scale within {PlacementTransform.UniformTolerance:P1}), {nonUniform} non-uniform scale (max/min axis ratio median {Median( nonUniformRatio ):F3}, max {( nonUniformRatio.Count > 0 ? nonUniformRatio.Max() : 0 ):F3}), {mirrored} mirrored, {sheared} sheared" );
		Console.WriteLine( $"  shadow proxies: {shadow} objects; sources: {string.Join( ", ", bySource.Select( kv => $"{kv.Key} {kv.Value}" ) )}" );
	}

	static float Median( List<float> values ) => values.Count == 0 ? 0 : values.OrderBy( v => v ).ElementAt( values.Count / 2 );
}
