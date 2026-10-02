using Tw3.Archive;

/// <summary>Finds paths present in several bundles and says whether the copies are the same file.</summary>
static class Dupes
{
	public static int Run( string bundlesDir )
	{
		var groups = new Dictionary<string, List<BundleEntry>>( StringComparer.OrdinalIgnoreCase );
		var bundles = Directory.GetFiles( bundlesDir, "*.bundle" ).OrderBy( p => p, StringComparer.OrdinalIgnoreCase )
			.Select( BundleFile.Open ).ToList();

		long total = 0;
		foreach ( var b in bundles )
		foreach ( var e in b.Entries )
		{
			total++;
			var key = BundleIndex.NormalizePath( e.Name );
			if ( !groups.TryGetValue( key, out var list ) ) groups[key] = list = [];
			list.Add( e );
		}

		var dupes = groups.Where( g => g.Value.Count > 1 ).ToList();
		var identical = dupes.Where( g => g.Value.All( e => e.Crc32 == g.Value[0].Crc32 && e.Size == g.Value[0].Size ) ).ToList();
		var differing = dupes.Except( identical ).ToList();
		var sameBundle = dupes.Count( g => g.Value.GroupBy( e => e.Bundle ).Any( x => x.Count() > 1 ) );

		Console.WriteLine( $"{total} entries, {groups.Count} unique paths, {dupes.Count} paths appear more than once" );
		Console.WriteLine( $"  identical copies: {identical.Count}   differing copies: {differing.Count}   repeated inside one bundle: {sameBundle}" );

		Console.WriteLine( "\nbundle pairs for differing paths (top 15):" );
		foreach ( var g in differing.GroupBy( d => string.Join( " + ", d.Value.Select( e => Path.GetFileNameWithoutExtension( e.Bundle.Path ) ).Distinct() ) )
			.OrderByDescending( x => x.Count() ).Take( 15 ) )
			Console.WriteLine( $"  {g.Count(),7}  {g.Key}" );

		Console.WriteLine( "\nextensions of differing paths:" );
		foreach ( var g in differing.GroupBy( d => Path.GetExtension( d.Key ) ).OrderByDescending( x => x.Count() ).Take( 12 ) )
			Console.WriteLine( $"  {g.Count(),7}  {g.Key}" );

		Console.WriteLine( "\nsamples of differing paths:" );
		foreach ( var d in differing.Take( 8 ) )
			Console.WriteLine( $"  {d.Key}: " + string.Join( " | ", d.Value.Select( e => $"{Path.GetFileNameWithoutExtension( e.Bundle.Path )} size={e.Size} crc={e.Crc32:X8}" ) ) );

		foreach ( var b in bundles ) b.Dispose();
		return 0;
	}
}
