using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Offline sweeps for the water system: per-tile water heights of every world and the water/river/waterfall surface meshes.</summary>
static class WaterProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	/// <summary>Dispatches the water-* commands.</summary>
	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "water-sweep": return Sweep();
			default: Console.Error.WriteLine( $"unknown water command {args[0]}" ); return 2;
		}
	}

	// Tw3.Tool water-sweep - (1) minWaterHeight per terrain tile of every .w2w, (2) every .w2mesh whose material
	// resolves to a water/river/waterfall graph, (3) the environment\water\ folder inventory. Numbers quoted in docs\S4_WORLD.md.
	public static int Sweep()
	{
		using var index = BundleIndex.Open( Bundles );

		Console.WriteLine( "== standing water: minWaterHeight per terrain tile of every world (.w2w CClipMap)" );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ).OrderBy( f => f.Key ) )
		{
			W2World w;
			try { w = W2World.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); continue; }

			var planes = W2Water.WaterTiles( w.Terrain );
			var heights = planes.Select( p => p.Height ).ToList();
			var distinct = heights.Distinct().Count();
			Console.WriteLine( $"  {path}: tiles {w.Terrain.NumTilesPerEdge}x{w.Terrain.NumTilesPerEdge}, with water {planes.Count}, distinct heights {distinct}" +
				(heights.Count > 0 ? $", heights {heights.Min():F2}..{heights.Max():F2}" : "") +
				$"; water shaders disabled {w.Environment.DisableWaterShaders}" );
			Console.WriteLine( $"      sky: sun {(Present( index, w.Environment.SunMesh ))}, moon {(Present( index, w.Environment.MoonMesh ))}, skybox {(Present( index, w.Environment.SkyboxMesh ))}; env {w.Environment.EnvironmentDefinition ?? "-"} ({(Present( index, w.Environment.EnvironmentDefinition ))})" );
		}

		Console.WriteLine( "\n== surface meshes: material graphs of every .w2mesh" );
		int meshes = 0, bad = 0, withKind = 0;
		var kinds = new Dictionary<string, int>();
		var graphs = new Dictionary<string, int>();
		var waterFolders = new Dictionary<string, int>();
		var examples = new Dictionary<string, string>();
		var prologWater = new List<string>();
		var failures = new Dictionary<string, int>();
		var materialCache = new Dictionary<string, string?>( StringComparer.OrdinalIgnoreCase );

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			meshes++;
			W2Mesh mesh;
			try { mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { bad++; Bump( failures, ex.Message[..Math.Min( 70, ex.Message.Length )] ); continue; }

			var resolved = new List<string?>();
			foreach ( var m in mesh.Materials )
				resolved.Add( ResolveGraph( index, materialCache, mesh, m ) );
			foreach ( var g in resolved.Where( g => g is not null ).Select( g => BundleIndex.NormalizePath( g! ) ) )
				Bump( graphs, g );

			var kind = W2Water.ClassifyMesh( path, resolved );
			if ( kind == WaterSurfaceKind.None ) continue;
			if ( path.Contains( "prolog", StringComparison.OrdinalIgnoreCase ) ) prologWater.Add( $"{kind,-10} {path}" );
			withKind++;
			Bump( kinds, kind.ToString() );
			if ( !examples.ContainsKey( kind.ToString() ) ) examples[kind.ToString()] = path;
			var folder = string.Join( "/", path.Split( '/' )[..Math.Min( 3, path.Split( '/' ).Length )] );
			Bump( waterFolders, folder );
		}

		Console.WriteLine( $".w2mesh {meshes}: parsed {meshes - bad}, failed {bad}; water-ish meshes {withKind}" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  fail {n}  {k}" );
		foreach ( var (k, n) in kinds ) Console.WriteLine( $"  {n,8}  {k}   e.g. {examples[k]}" );
		Console.WriteLine( "water-ish graphs referenced by meshes:" );
		foreach ( var (k, n) in graphs.Where( g => W2Water.ClassifyGraph( g.Key ) != WaterSurfaceKind.None ).OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( "water-ish meshes by top folder:" );
		foreach ( var (k, n) in waterFolders.OrderByDescending( x => x.Value ).Take( 15 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( $"water-ish meshes whose path contains 'prolog': {prologWater.Count}" );
		foreach ( var l in prologWater ) Console.WriteLine( $"  {l}" );

		Console.WriteLine( "\n== environment/water folder inventory (bundle paths by extension)" );
		var exts = new Dictionary<string, int>();
		foreach ( var path in index.Files.Keys.Where( p => p.StartsWith( "environment/water/", StringComparison.OrdinalIgnoreCase ) ) )
			Bump( exts, Path.GetExtension( path ).ToLowerInvariant() );
		foreach ( var (k, n) in exts.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,8}  {k}" );
		return 0;
	}

	static string Present( BundleIndex index, string? path ) => path is null ? "-" : index.TryGet( path, out _ ) ? "present" : "MISSING";

	/// <summary>Follows a mesh material to its base material graph (.w2mg) through CMaterialInstance baseMaterial handles.</summary>
	static string? ResolveGraph( BundleIndex index, Dictionary<string, string?> cache, W2Mesh mesh, MaterialRef material )
	{
		if ( material.ImportPath is { } import )
			return ResolveImport( index, cache, import, 0 );
		if ( material.ChunkIndex >= 0 )
			return ResolveChunk( index, cache, mesh.File, mesh.File.Chunks[material.ChunkIndex], 0 );
		return null;
	}

	static string? ResolveImport( BundleIndex index, Dictionary<string, string?> cache, string path, int depth )
	{
		path = BundleIndex.NormalizePath( path );
		if ( depth > 6 ) return null;
		if ( path.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) return path;
		if ( cache.TryGetValue( path, out var done ) ) return done;
		cache[path] = null; // break reference cycles
		if ( !path.EndsWith( ".w2mi", StringComparison.OrdinalIgnoreCase ) || !index.TryGet( path, out var entry ) ) return null;

		var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
		var chunk = f.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialInstance" );
		var graph = chunk is null ? null : ResolveChunk( index, cache, f, chunk, depth + 1 );
		cache[path] = graph;
		return graph;
	}

	static string? ResolveChunk( BundleIndex index, Dictionary<string, string?> cache, Cr2wFile file, Cr2wChunk chunk, int depth )
	{
		if ( depth > 6 ) return null;
		var tree = Cr2wReader.ReadChunk( file, chunk, out _ );
		var b = tree.Get( "baseMaterial" );
		if ( b is not Cr2wScalar s || s.Integer == 0 ) return null;
		if ( s.Integer < 0 )
			return -s.Integer <= file.Imports.Count ? ResolveImport( index, cache, file.Imports[(int)(-s.Integer - 1)].Path, depth + 1 ) : null;
		return s.Integer <= file.Chunks.Count ? ResolveChunk( index, cache, file, file.Chunks[(int)s.Integer - 1], depth + 1 ) : null;
	}
}
