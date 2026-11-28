using System.Globalization;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>
/// Offline checks for the mount's tree models (SrtLoader) and foliage prefabs (FoliageLoader): <c>srt-build-sweep</c> builds every .srt the way the mount does,
/// <c>foliage-world</c> lists what the foliage prefabs of one world would hold.
/// </summary>
static class TreeProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	const string TextureCachePath = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\texture.cache";

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;
	static string F( float v ) => v.ToString( "0.##", CultureInfo.InvariantCulture );

	static void Print( string title, Dictionary<string, int> d, int max = 30 )
	{
		Console.WriteLine( $"{title}:" );
		foreach ( var (k, n) in d.OrderByDescending( x => x.Value ).ThenBy( x => x.Key ).Take( max ) ) Console.WriteLine( $"  {n,9}  {k}" );
		if ( d.Count > max ) Console.WriteLine( $"  ... {d.Count - max} more" );
	}

	static SrtCardMode Mode( string[] args ) =>
		args.Contains( "collapsed" ) ? SrtCardMode.Collapsed : args.Contains( "cross" ) ? SrtCardMode.Cross : SrtCardMode.Plane;

	// Tw3.Tool srt-build-sweep [plane|cross|collapsed] - SrtMeshBuild.Build on every .srt (the mount's model input): parts, leaf rule, materials,
	// texture resolution through texture.cache by exact path, index ranges, LOD start distances, collision shapes, bounds after card expansion.
	public static int BuildSweep( string[] args )
	{
		var mode = Mode( args );
		using var index = BundleIndex.Open( Bundles );
		using var cache = TextureCache.Open( TextureCachePath );
		int files = 0, failed = 0, parts = 0, leafParts = 0, cardParts = 0, states = 0, mixedStates = 0, badIndex = 0, nonMonotonic = 0, outside = 0, outsideFiles = 0;
		int capsules = 0, spheres = 0, withCollision = 0, missingDiffuse = 0, missingNormal = 0, noDiffuse = 0, noNormal = 0, zeroNormals = 0;
		long vertices = 0, triangles = 0, lod0Triangles = 0, signPlus = 0, signMinus = 0, leafSignPlus = 0, leafVertices = 0;
		float minRadius = float.MaxValue, maxRadius = 0, maxGrow = 0;
		string maxGrowFile = "";
		var lodCounts = new Dictionary<string, int>();
		var leafByDescription = new Dictionary<string, int>();
		var failures = new Dictionary<string, int>();
		var textureKinds = new Dictionary<string, int>();

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".srt", StringComparison.OrdinalIgnoreCase ) ).OrderBy( f => f.Key ) )
		{
			files++;
			SrtMeshBuild b;
			SrtGeometry g;
			try
			{
				g = SrtTree.Parse( entry.Bundle.Read( entry ) ).ReadGeometry();
				b = SrtMeshBuild.Build( g, path, mode );
			}
			catch ( Exception ex )
			{
				failed++;
				Bump( failures, ex.Message[..Math.Min( 80, ex.Message.Length )] );
				continue;
			}

			Bump( lodCounts, $"{b.LodCount} LODs" );
			for ( var k = 1; k < b.LodStart.Length; k++ )
				if ( b.LodStart[k] < b.LodStart[k - 1] )
				{
					nonMonotonic++;
					break;
				}

			if ( b.OutsideHeaderBounds > 0 )
			{
				outside += b.OutsideHeaderBounds;
				outsideFiles++;
			}

			var header = g.BoundsMax - g.BoundsMin;
			var built = b.Max - b.Min;
			var grow = MathF.Max( built.X - header.X, MathF.Max( built.Y - header.Y, built.Z - header.Z ) );
			if ( grow > maxGrow )
			{
				maxGrow = grow;
				maxGrowFile = path;
			}

			var leafStates = new HashSet<int>();
			var solidStates = new HashSet<int>();
			foreach ( var p in b.Parts )
			{
				parts++;
				if ( p.Leaf ) { leafParts++; leafStates.Add( p.RenderState ); } else solidStates.Add( p.RenderState );
				if ( p.HasCards ) cardParts++;
				Bump( leafByDescription, $"{(p.Leaf ? "leaf " : "solid")} '{b.Descriptions[p.RenderState]}'" );
				vertices += p.Positions.Length;
				triangles += p.Indices.Length / 3;
				if ( p.Lod == 0 ) lod0Triangles += p.Indices.Length / 3;
				if ( p.Indices.Any( i => i < 0 || i >= p.Positions.Length ) ) badIndex++;
				zeroNormals += p.Normals.Count( n => n.LengthSquared() < 1e-4f );
				var plus = p.TangentSigns.Count( s => s > 0 );
				signPlus += plus;
				signMinus += p.TangentSigns.Length - plus;
				if ( p.Leaf ) { leafSignPlus += plus; leafVertices += p.TangentSigns.Length; }
			}

			mixedStates += leafStates.Intersect( solidStates ).Count();
			for ( var s = 0; s < b.Diffuse.Count; s++ )
			{
				states++;
				foreach ( var (tex, isDiffuse) in new[] { (b.Diffuse[s], true), (b.Normal[s], false) } )
				{
					if ( tex is null )
					{
						if ( isDiffuse ) noDiffuse++; else noNormal++;
						continue;
					}

					if ( cache.ByPath.TryGetValue( tex, out var e ) )
						Bump( textureKinds, $"{(isDiffuse ? "diffuse" : "normal ")} {TextureLayout.Classify( e )} format 0x{e.FormatByte:X2}" );
					else if ( isDiffuse ) missingDiffuse++;
					else missingNormal++;
				}
			}

			if ( b.Collision.Count > 0 ) withCollision++;
			foreach ( var c in b.Collision )
			{
				if ( (c.Center1 - c.Center2).Length() < 1e-4f ) spheres++; else capsules++;
				minRadius = MathF.Min( minRadius, c.Radius );
				maxRadius = MathF.Max( maxRadius, c.Radius );
			}
		}

		Console.WriteLine( $"srt-build-sweep ({mode} cards): {files} files, built {files - failed}, failed {failed}" );
		foreach ( var (k, n) in failures ) Console.WriteLine( $"  fail {n}  {k}" );
		Console.WriteLine( $"parts (draw calls) {parts}: leaf {leafParts}, with leaf cards {cardParts}; vertices {vertices}, triangles {triangles} (LOD 0: {lod0Triangles})" );
		Console.WriteLine( $"parts with an index out of range: {badIndex}; vertices with a zero normal: {zeroNormals}" );
		Console.WriteLine( $"tangent signs from UVs: +1 {signPlus}, -1 {signMinus} (leaf parts: +1 {leafSignPlus} of {leafVertices})" );
		Console.WriteLine( $"main-pass states {states}: used by both leaf and solid parts {mixedStates}; diffuse missing in texture.cache {missingDiffuse} (empty {noDiffuse}), normal missing {missingNormal} (empty {noNormal})" );
		Console.WriteLine( $"LOD start distances not increasing: {nonMonotonic} files" );
		Console.WriteLine( $"vertices outside the header bounds after card expansion: {outside} in {outsideFiles} files; largest growth of the built box over the header box {F( maxGrow )} m ({maxGrowFile})" );
		Console.WriteLine( $"collision: {withCollision} files, {capsules} capsules, {spheres} spheres, radius {(capsules + spheres > 0 ? F( minRadius ) : "-")}..{F( maxRadius )} m" );
		Print( "LOD counts", lodCounts );
		Print( "leaf rule by state description", leafByDescription, 40 );
		Print( "textures by kind", textureKinds );
		return failed == 0 ? 0 : 1;
	}

	// Tw3.Tool foliage-world <world name | world folder> [cells] - what the mount's foliage prefabs of one world hold: every .flyr the world owns
	// (longest .w2w folder prefix, as FoliagePlacement.Register), per cell the tree-section types and instances (the prefab's ModelRenderers), the grass section
	// (skipped by the mount), and per distinct tree the instances and the LOD 0 draw calls and triangles of its model. "cells" prints one line per cell.
	public static int World( string[] args )
	{
		if ( args.Length < 2 ) { Console.Error.WriteLine( "usage: foliage-world <world name | folder> [cells]" ); return 2; }
		var arg = args[1].Replace( '\\', '/' ).Trim( '/' ).ToLowerInvariant();
		using var index = BundleIndex.Open( Bundles );

		var worldFolders = index.Files.Keys.Where( k => k.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ).Select( k => k[..(k.LastIndexOf( '/' ) + 1)] ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
		var folder = worldFolders.FirstOrDefault( f => f.TrimEnd( '/' ).Equals( arg, StringComparison.OrdinalIgnoreCase ) )
			?? worldFolders.FirstOrDefault( f => f.TrimEnd( '/' ).EndsWith( "/" + arg, StringComparison.OrdinalIgnoreCase ) );
		if ( folder is null ) { Console.Error.WriteLine( $"no world folder with a .w2w matches '{arg}'" ); return 2; }

		var cells = index.Files.Where( f => f.Key.EndsWith( ".flyr", StringComparison.OrdinalIgnoreCase ) && FoliagePaths.OwnerWorld( f.Key, worldFolders ) == folder ).OrderBy( f => f.Key ).ToList();
		Console.WriteLine( $"world {folder}: {cells.Count} .flyr cells" );
		if ( cells.Count > 0 )
			Console.WriteLine( $"  e.g. {cells[0].Key} -> {folder}foliage/{FoliagePaths.CellName( cells[0].Key[(cells[0].Key.LastIndexOf( '/' ) + 1)..] )}.prefab" );

		var perTree = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var grassPerTree = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var names = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var perCell = new List<(string Name, int Types, int Trees, int Grass, int ZeroScale)>();
		int failed = 0, unnamed = 0, zeroScale = 0;
		long treeInstances = 0, grassInstances = 0;
		float minScale = float.MaxValue, maxScale = 0;
		foreach ( var (path, entry) in cells )
		{
			var file = path[(path.LastIndexOf( '/' ) + 1)..];
			var name = FoliagePaths.CellName( file );
			if ( name is null ) unnamed++;
			name ??= Path.GetFileNameWithoutExtension( file );
			Bump( names, name );

			W2FoliageCell cell;
			try { cell = W2FoliageCell.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { failed++; Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); continue; }

			int trees = 0, grass = 0, zero = 0;
			foreach ( var (tree, list) in cell.Trees )
			{
				var srt = BundleIndex.NormalizePath( tree ).ToLowerInvariant();
				Bump( perTree, srt, list.Count );
				trees += list.Count;
				foreach ( var i in list )
				{
					if ( i.Scale <= 0 ) zero++;
					else { minScale = MathF.Min( minScale, i.Scale ); maxScale = MathF.Max( maxScale, i.Scale ); }
				}
			}

			foreach ( var (tree, list) in cell.Grass )
			{
				Bump( grassPerTree, BundleIndex.NormalizePath( tree ).ToLowerInvariant(), list.Count );
				grass += list.Count;
			}

			treeInstances += trees;
			grassInstances += grass;
			zeroScale += zero;
			perCell.Add( (name, cell.Trees.Count, trees, grass, zero) );
		}

		var duplicateNames = names.Count( n => n.Value > 1 );
		Console.WriteLine( $"parsed {cells.Count - failed}, failed {failed}; file names not foliage_x_y.flyr {unnamed}; duplicate prefab names {duplicateNames}" );
		Console.WriteLine( $"tree section (placed by the mount): {treeInstances} instances of {perTree.Count} distinct .srt; scale {(treeInstances > 0 ? F( minScale ) : "-")}..{F( maxScale )}, scale <= 0 (skipped) {zeroScale}" );
		Console.WriteLine( $"grass section (skipped): {grassInstances} instances of {grassPerTree.Count} distinct .srt" );

		var withTrees = perCell.Where( c => c.Trees > 0 ).Select( c => c.Trees ).OrderBy( n => n ).ToList();
		if ( withTrees.Count > 0 )
			Console.WriteLine( $"cells with trees {withTrees.Count} of {perCell.Count}: instances per cell min {withTrees[0]}, median {withTrees[withTrees.Count / 2]}, 90th percentile {withTrees[(int)(withTrees.Count * 0.9)]}, max {withTrees[^1]}" );

		// Per distinct tree: the model the mount builds (plane cards), its LOD 0 draw calls and triangles, times the instances.
		Console.WriteLine( "trees (instances, LODs, LOD 0 draw calls / triangles per model, materials, collision shapes, height m):" );
		long dcTotal = 0, triTotal = 0;
		var buildFailed = 0;
		foreach ( var (srt, count) in perTree.OrderByDescending( x => x.Value ) )
		{
			if ( !index.TryGet( srt, out var e ) ) { Console.WriteLine( $"  {count,7}  {srt}  MISSING" ); buildFailed++; continue; }
			try
			{
				var g = SrtTree.Parse( e.Bundle.Read( e ) ).ReadGeometry();
				var b = SrtMeshBuild.Build( g, srt, SrtCardMode.Plane );
				var lod0 = b.Parts.Where( p => p.Lod == 0 ).ToList();
				var tris = lod0.Sum( p => p.Indices.Length / 3 );
				dcTotal += (long)lod0.Count * count;
				triTotal += (long)tris * count;
				Console.WriteLine( $"  {count,7}  {srt}  {b.LodCount} LODs, {lod0.Count} dc / {tris} tris, {b.Diffuse.Count} materials, {b.Collision.Count} collision, {F( b.Max.Z - b.Min.Z )}" );
			}
			catch ( Exception ex ) { buildFailed++; Console.WriteLine( $"  {count,7}  {srt}  FAILED {ex.Message}" ); }
		}

		Console.WriteLine( $"all tree instances at LOD 0: {dcTotal} draw calls, {triTotal} triangles (no engine instancing assumed); models failing to build {buildFailed}" );

		if ( args.Contains( "cells" ) )
		{
			Console.WriteLine( "cells (prefab name, tree types, tree instances, grass instances, scale <= 0):" );
			foreach ( var c in perCell )
				Console.WriteLine( $"  {c.Name,-22} {c.Types,4} {c.Trees,6} {c.Grass,7} {c.ZeroScale,4}" );
		}

		return failed == 0 && buildFailed == 0 ? 0 : 1;
	}
	// Tw3.Tool foliage-export <world name | world folder> <out.json> [yawflip] - the mount's data/foliage/<world>.json (FoliageExport.Build with the mount's default switches):
	// writes it to <out.json> and prints its size, the largest cell, the instance and model counts, and the size per cell if it were split.
	public static int Export( string[] args )
	{
		if ( args.Length < 3 )
		{
			Console.Error.WriteLine( "usage: foliage-export <world> <out.json> [yawflip]" );
			return 2;
		}

		using var index = BundleIndex.Open( Bundles );
		var folders = FoliageExport.WorldFolders( index );
		var folder = folders.FirstOrDefault( f => FoliageExport.WorldKey( f ).Equals( args[1], StringComparison.OrdinalIgnoreCase ) || f.Equals( args[1], StringComparison.OrdinalIgnoreCase ) );
		if ( folder is null )
		{
			Console.Error.WriteLine( $"no world folder {args[1]}" );
			return 2;
		}

		var stats = new FoliageExportStats();
		var watch = System.Diagnostics.Stopwatch.StartNew();
		var json = FoliageExport.Build( index, folder, new FoliageExportOptions { FlipYaw = args.Contains( "yawflip" ) }, stats );
		var buildMs = watch.ElapsedMilliseconds;
		File.WriteAllText( args[2], json );

		using var doc = System.Text.Json.JsonDocument.Parse( json );
		var root = doc.RootElement;
		var cells = root.GetProperty( "cells" );
		long largest = 0;
		var largestName = "";
		var count = 0;
		foreach ( var c in cells.EnumerateArray() )
		{
			var size = System.Text.Encoding.UTF8.GetByteCount( c.GetRawText() );
			if ( size > largest ) { largest = size; largestName = c.GetProperty( "name" ).GetString() ?? ""; }
			count += c.GetProperty( "count" ).GetInt32();
		}

		var models = root.GetProperty( "models" );
		var withCollision = models.EnumerateArray().Count( m => m.GetProperty( "collision" ).GetBoolean() );
		var failedModels = models.EnumerateArray().Count( m => !m.GetProperty( "ok" ).GetBoolean() );
		Console.WriteLine( $"foliage-export {folder}: {FoliageExport.Utf8Size( json ):N0} bytes ({FoliageExport.Utf8Size( json ) / 1048576.0:0.00} MB) written to {args[2]} in {buildMs} ms" );
		Console.WriteLine( $"cells: {stats.Cells} .flyr, {stats.CellFailures} failed, {cells.GetArrayLength()} with trees; largest cell {largestName} {largest:N0} bytes" );
		Console.WriteLine( $"instances: {stats.Instances} exported (re-read {count}), {stats.ZeroScale} zero scale, {stats.MissingTreeInstances} of failed trees; grass skipped {stats.GrassSkipped}" );
		Console.WriteLine( $"models: {stats.Models} ({failedModels} failed, {withCollision} with collision)" );
		foreach ( var f in stats.Failures.Take( 20 ) ) Console.WriteLine( $"  fail {f}" );
		return stats.CellFailures == 0 && stats.ModelFailures == 0 && count == stats.Instances ? 0 : 1;
	}
}
