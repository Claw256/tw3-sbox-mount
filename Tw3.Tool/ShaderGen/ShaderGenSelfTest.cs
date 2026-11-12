using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Tw3.Archive;

/// <summary>
/// shader-gen-selftest &lt;expr_json dir&gt; [--record] [--baseline file] [--samples n]: the repeatable regression gate of the shader generator.
///  1. shader-gen-verify-all over the directory: file / PASS / FAIL counts and the worst error among the PASS files.
///  2. shader-gen of every k-th file of the directory (default 10 samples, graph and tag from the file name): SHA-256 of the .shader and .expr.json.
///  3. shader-gen-sweep into a temporary directory: SHA-256 of gen_status.tsv.
/// With --record the results are written as the baseline (default &lt;TW3_SCRATCH&gt;\shadergen_selftest\baseline.tsv); without it they are compared with the baseline and the command fails on any difference.
/// Run --record with the build to be compared against first, then run without it after changing the generator.
/// </summary>
static class ShaderGenSelfTest
{
	public static int Run( string[] args )
	{
		string? dir = null, baseline = null; bool record = false; int samples = 10;
		for ( int i = 1; i < args.Length; i++ )
		{
			if ( args[i] == "--record" ) record = true;
			else if ( args[i] == "--baseline" && i + 1 < args.Length ) baseline = args[++i];
			else if ( args[i] == "--samples" && i + 1 < args.Length ) samples = int.Parse( args[++i] );
			else dir = args[i];
		}
		if ( dir is null ) { Console.WriteLine( "usage: shader-gen-selftest <expr_json dir> [--record] [--baseline file] [--samples n]" ); return 1; }
		baseline ??= Path.Combine( Scratch, "shadergen_selftest", "baseline.tsv" );

		var results = new SortedDictionary<string, string>( StringComparer.Ordinal );
		VerifyAll( dir, results );
		WithStack( () => { Samples( dir, samples, results ); return 0; } );
		Sweep( results );

		if ( record )
		{
			Directory.CreateDirectory( Path.GetDirectoryName( baseline )! );
			File.WriteAllLines( baseline, results.Select( kv => kv.Key + "\t" + kv.Value ) );
			Console.WriteLine( $"shader-gen-selftest: recorded {results.Count} results in {baseline}" );
			return 0;
		}
		if ( !File.Exists( baseline ) ) { Console.WriteLine( "shader-gen-selftest: no baseline at " + baseline + " (run with --record on the reference build)" ); return 1; }
		var expected = File.ReadAllLines( baseline ).Select( l => l.Split( '\t' ) ).Where( p => p.Length == 2 ).ToDictionary( p => p[0], p => p[1] );
		int diffs = 0;
		foreach ( var (k, v) in results )
			if ( !expected.TryGetValue( k, out var e ) || e != v ) { Console.WriteLine( $"DIFF {k}: baseline {( expected.TryGetValue( k, out var e2 ) ? e2 : "<missing>" )} now {v}" ); diffs++; }
		foreach ( var k in expected.Keys.Where( k => !results.ContainsKey( k ) ) ) { Console.WriteLine( "DIFF " + k + ": in the baseline but not produced now" ); diffs++; }
		Console.WriteLine( diffs == 0 ? $"shader-gen-selftest: PASS ({results.Count} results identical to the baseline)" : $"shader-gen-selftest: FAIL ({diffs} differences)" );
		return diffs == 0 ? 0 : 1;
	}

	static string Sha( string path ) => Convert.ToHexString( SHA256.HashData( File.ReadAllBytes( path ) ) ).ToLowerInvariant();

	static void VerifyAll( string dir, SortedDictionary<string, string> results )
	{
		var saved = Console.Out; var sw = new StringWriter();
		Console.SetOut( sw );
		try { GenVerify.RunAll( dir ); } finally { Console.SetOut( saved ); }
		var text = sw.ToString();
		var m = Regex.Match( text, @"shader-gen-verify-all: (\d+) files, (\d+) PASS, (\d+) FAIL" );
		double worst = 0;
		foreach ( Match p in Regex.Matches( text, @"^PASS .*max rel err (\S+) \(limit", RegexOptions.Multiline ) ) worst = Math.Max( worst, double.Parse( p.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture ) );
		results["verify-all.counts"] = m.Success ? $"{m.Groups[1].Value} files / {m.Groups[2].Value} PASS / {m.Groups[3].Value} FAIL" : "no summary line";
		results["verify-all.worstPassError"] = worst.ToString( "E2", Inv );
		results["verify-all.outputSha256"] = Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( text ) ) ).ToLowerInvariant();
		Console.WriteLine( "verify-all: " + results["verify-all.counts"] + ", worst PASS error " + results["verify-all.worstPassError"] );
	}

	static void Samples( string dir, int samples, SortedDictionary<string, string> results )
	{
		var files = Directory.GetFiles( dir, "*.expr.json" ).OrderBy( f => f, StringComparer.OrdinalIgnoreCase ).ToList();
		if ( files.Count == 0 ) return;
		var cache = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var slugs = new Dictionary<string, string>();
		foreach ( var p in cache.Recs.Select( r => r.Path ).Distinct() ) { slugs.TryAdd( GenSlug( p ), p ); }
		var tmp = Path.Combine( Path.GetTempPath(), "tw3_selftest_" + Environment.ProcessId );
		Directory.CreateDirectory( tmp );
		try
		{
			// every k-th file, plus a spread of the GBuffer (tag 0x25) files so both permutations are covered
			int step = Math.Max( 1, files.Count / samples );
			var gbuf = files.Where( f => f.EndsWith( "_25.expr.json", StringComparison.OrdinalIgnoreCase ) ).ToList();
			var picks = new List<int>();
			for ( int i = 0; i < files.Count && picks.Count < samples; i += step ) picks.Add( i );
			for ( int g = 0; g < 3 && gbuf.Count > 0; g++ ) picks.Add( files.IndexOf( gbuf[g * gbuf.Count / 3] ) );
			foreach ( var i in picks.Distinct() )
			{
				var name = Path.GetFileName( files[i] );
				var m = Regex.Match( name, @"^tw3_gen_(.+)_([0-9a-fA-F]+)\.expr\.json$" );
				if ( !m.Success || !slugs.TryGetValue( m.Groups[1].Value, out var graph ) ) { results["sample." + name] = "graph not resolved"; continue; }
				var r = GenerateShader( cache, index, graph, Convert.ToUInt32( m.Groups[2].Value, 16 ), tmp );
				results["sample." + name + ".status"] = r.Status;
				results["sample." + name + ".shader"] = r.ShaderPath.Length > 0 ? Sha( r.ShaderPath ) : "-";
				results["sample." + name + ".expr"] = r.ExprPath.Length > 0 ? Sha( r.ExprPath ) : "-";
			}
		}
		finally { try { Directory.Delete( tmp, true ); } catch { } }
		Console.WriteLine( $"samples: {results.Keys.Count( k => k.StartsWith( "sample." ) && k.EndsWith( ".status" ) )} graphs generated" );
	}

	static void Sweep( SortedDictionary<string, string> results )
	{
		var tmp = Path.Combine( Path.GetTempPath(), "tw3_selftest_sweep_" + Environment.ProcessId );
		var saved = Console.Out; Console.SetOut( TextWriter.Null );
		try { GenSweep( tmp, Array.Empty<string>() ); } finally { Console.SetOut( saved ); }
		try { results["sweep.gen_status.tsv"] = Sha( Path.Combine( tmp, "gen_status.tsv" ) ); }
		finally { try { Directory.Delete( tmp, true ); } catch { } }
		Console.WriteLine( "sweep: gen_status.tsv " + results["sweep.gen_status.tsv"][..12] );
	}
}
