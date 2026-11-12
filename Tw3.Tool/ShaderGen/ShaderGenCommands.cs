using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

/// Command bodies of shader-gen and shader-gen-sweep (thin wrappers over ShaderGenerator).
internal static class ShaderGenCommands
{
	internal static string GenDefaultOutDir() => Path.Combine( Scratch, "shadergen" );

	internal static void GenPrint( GenResult r )
	{
		Console.WriteLine( $"{r.Graph} tag 0x{r.TagHex.ToUpperInvariant()}: {r.Status.ToUpperInvariant()}" + ( r.Error.Length > 0 ? " - " + r.Error : "" ) );
		if ( r.ShaderPath.Length > 0 ) Console.WriteLine( "  shader: " + r.ShaderPath + "\n  expr:   " + r.ExprPath + $"   ({r.Nodes} distinct nodes)" );
		foreach ( var n in r.Notes ) Console.WriteLine( "  note: " + n );
		foreach ( var a in r.Approximations ) Console.WriteLine( "  approximation: " + a );
		if ( r.Check.Length > 0 ) Console.WriteLine( "  " + r.Check );
	}

	// Tw3.Tool shader-gen <graph path or unique substring> <tagHex> [outDir]
	internal static int GenRun( string graph, string tagHex, string? outDir ) => WithStack( () =>
	{
		var c = LoadCache();
		var paths = c.Recs.Select( r => r.Path ).Distinct().ToList();
		var exact = paths.Where( p => NormPath( p ) == NormPath( graph ) || NormPath( p ) == NormPath( graph ) + ".w2mg" ).ToList();
		var hits = exact.Count > 0 ? exact : paths.Where( p => p.Contains( graph, StringComparison.OrdinalIgnoreCase ) ).ToList();
		if ( hits.Count == 0 ) { Console.WriteLine( "no graph matches " + graph ); return 1; }
		if ( hits.Count > 1 ) Console.WriteLine( $"{hits.Count} graphs match; using {hits[0]}. Others: {string.Join( ", ", hits.Skip( 1 ).Take( 6 ) )}" );
		uint tag = Convert.ToUInt32( tagHex.StartsWith( "0x", StringComparison.OrdinalIgnoreCase ) ? tagHex[2..] : tagHex, 16 );
		using var index = BundleIndex.Open( Bundles );
		var r = GenerateShader( c, index, hits[0], tag, outDir ?? GenDefaultOutDir() );
		GenPrint( r );
		return r.Status == "failed" ? 1 : 0;
	} );

	// Tw3.Tool shader-gen-sweep [outDir] [graph substring...]: every blended graph that a mesh imports (the shader-alpha-sweep set), forward main tag of each
	internal static int GenSweep( string? outDir, string[] filters ) => WithStack( () =>
	{
		var sw = Stopwatch.StartNew();
		outDir ??= GenDefaultOutDir();
		var c = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var graphs = BlendedGraphs( index );
		var counts = GraphMeshCounts( index, graphs );
		var byPath = c.Recs.GroupBy( r => NormPath( r.Path ) ).ToDictionary( g => g.Key, g => g.ToList() );
		var lines = new List<string>();
		int complete = 0, partial = 0, failed = 0;
		var allOps = new SortedSet<string>();
		foreach ( var (path, (meshes, mode)) in counts.OrderByDescending( kv => kv.Value.Meshes ) )
		{
			if ( filters.Length > 0 && !filters.Any( f => path.Contains( f, StringComparison.OrdinalIgnoreCase ) ) ) continue;
			GenResult r;
			if ( !byPath.TryGetValue( NormPath( path ), out var recs ) ) { r = new GenResult { Graph = path, Status = "failed", Error = "no shader records" }; }
			else
			{
				var pick = PickRecord( recs, null, out _ );
				if ( pick is null ) r = new GenResult { Graph = path, Status = "failed", Error = "no forward record" };
				else r = GenerateShader( c, index, recs[0].Path, pick.Tag, outDir );
			}
			foreach ( var o in r.OpsSeen ) allOps.Add( o );
			if ( r.Status == "complete" ) complete++; else if ( r.Status == "partial" ) partial++; else failed++;
			lines.Add( $"{r.Status}\t{path}\t{meshes}\t{mode}\t0x{r.TagHex.ToUpperInvariant()}\t{r.Nodes}\t{( r.AlphaExact ? "alphaExact" : "-" )}\t{( r.ColourExact ? "colourExact" : "-" )}\t{r.CheckErr:E1}\t{r.Error}\t{string.Join( " | ", r.Approximations.Take( 12 ) )}" );
			Console.WriteLine( $"{r.Status,-8} {meshes,4} {path} 0x{r.TagHex.ToUpperInvariant()}" + ( r.Error.Length > 0 ? " - " + r.Error : "" ) + ( r.Approximations.Count > 0 ? $" ({r.Approximations.Count} approximations)" : "" ) );
		}
		Directory.CreateDirectory( outDir );
		File.WriteAllLines( Path.Combine( outDir, "gen_status.tsv" ), new[] { "status\tgraph\tmeshes\tmode\ttag\tnodes\talpha\tcolour\tjsonCheckMaxRelErr\terror\tapproximations" }.Concat( lines ) );
		Console.WriteLine( "ops seen in expression trees: " + string.Join( " ", allOps ) );
		Console.WriteLine( $"{complete} complete, {partial} partial, {failed} failed; status table: {Path.Combine( outDir, "gen_status.tsv" )}; {sw.Elapsed.TotalSeconds:F0}s" );
		return 0;
	} );
}
