using Tw3.Archive;
using Tw3.Formats;

/// <summary>Parses every .xbm in the bundles and tallies what we learn.</summary>
static class XbmScan
{
	public static int Run( string bundlesDir, string cachePath )
	{
		using var index = BundleIndex.Open( bundlesDir );
		using var cache = TextureCache.Open( cachePath );

		var cacheByName = new Dictionary<string, List<TextureCacheEntry>>( StringComparer.OrdinalIgnoreCase );
		foreach ( var e in cache.Entries )
		{
			var key = BundleIndex.NormalizePath( e.Name );
			if ( !cacheByName.TryGetValue( key, out var l ) ) cacheByName[key] = l = [];
			l.Add( e );
		}

		var xbms = index.Files.Where( f => f.Key.EndsWith( ".xbm", StringComparison.OrdinalIgnoreCase ) ).ToList();
		Console.WriteLine( $"{xbms.Count} .xbm files" );

		int ok = 0, bad = 0, embedded = 0, keyMatches = 0, keyMisses = 0;
		var failures = new Dictionary<string, int>();
		var toCache = new Dictionary<string, int>(); // "compression/rawformat -> cache format byte"
		var inline = new Dictionary<string, int>(); // "compression/rawformat -> bytes per block (from the mip table)"
		var inlineMismatch = 0;

		foreach ( var (path, entry) in xbms )
		{
			Xbm x;
			try
			{
				x = Xbm.Parse( entry.Bundle.Read( entry ) );
				ok++;
			}
			catch ( Exception ex )
			{
				bad++;
				var k = ex.Message.Length > 70 ? ex.Message[..70] : ex.Message;
				failures[k] = failures.GetValueOrDefault( k ) + 1;
				if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" );
				continue;
			}

			var label = $"{x.Compression}/{x.RawFormat}";

			if ( cacheByName.TryGetValue( path, out var matches ) )
			{
				var m = matches[0];
				toCache[$"{label} -> {m.FormatByte:X2}"] = toCache.GetValueOrDefault( $"{label} -> {m.FormatByte:X2}" ) + 1;
				if ( x.CacheKey == m.Hash ) keyMatches++; else keyMisses++;
				continue;
			}

			embedded++;
			var verdict = x.TryToTextureEntry( path, out var te, out var why ) ? $"OK {te.Format} {te.Width}x{te.Height} mips={te.MipCount}" : $"UNSUPPORTED: {why}";
			var key = verdict.StartsWith( "OK" ) ? $"OK {te.Format}" : verdict;
			inline[key] = inline.GetValueOrDefault( key ) + 1;
			if ( !verdict.StartsWith( "OK" ) && inlineMismatch++ < 6 ) Console.WriteLine( $"  {path}: {verdict}  [{label} {x.Width}x{x.Height} mips={x.Mips.Count} resident={x.ResidentData.Length}]" );
		}

		Console.WriteLine( $"parsed ok {ok}, failed {bad}; with cache entry: {ok - embedded} (cacheKey==hash: {keyMatches}, differs: {keyMisses}); inline: {embedded}" );
		foreach ( var (k, n) in failures.OrderByDescending( f => f.Value ) ) Console.WriteLine( $"  failure x{n}: {k}" );

		Console.WriteLine( "\ncompression/format -> cache format byte (for xbm that have a cache entry):" );
		foreach ( var (k, n) in toCache.OrderBy( p => p.Key ) ) Console.WriteLine( $"  {n,6}  {k}" );

		Console.WriteLine( $"\ninline-data xbm outcomes ({inlineMismatch} not usable):" );
		foreach ( var (k, n) in inline.OrderByDescending( p => p.Value ) ) Console.WriteLine( $"  {n,6}  {k}" );

		return bad == 0 ? 0 : 1;
	}
}
