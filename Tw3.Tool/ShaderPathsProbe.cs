using Tw3.Archive;
using Tw3.CR2W;

/// <summary>
/// shader-paths [filter]: distinct graph paths of the shader metadata table with record counts and the tags that have a pixel shader.
/// shader-mask-flags: for every .w2mg in the bundles, the graph flags isMasked / canOverrideMasked / blendMode / isTwoSided against the presence of a
/// pixel shader at tag 0x4023 (the alpha-test permutation) and at tag 0x23 in the shader metadata (tests the reading "tag bit 0x4000 = alpha test").
/// </summary>
static class ShaderPathsProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	public static int Run( string filter )
	{
		var c = ShaderMetaProbe.Load();
		ShaderMetaProbe.Parse( c );
		if ( c.Stop != "" ) { Console.WriteLine( "parse stopped: " + c.Stop ); return 1; }
		foreach ( var g in c.Recs.Where( r => r.Path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ).GroupBy( r => r.Path ).OrderBy( g => g.Key ) )
			Console.WriteLine( $"{g.Key}\trecords {g.Count()}\tps tags {string.Join( ",", g.Where( r => r.Keys[1] != 0 ).Select( r => r.Tag.ToString( "X" ) ).Distinct().Take( 12 ) )}" );
		return 0;
	}

	public static int MaskFlags()
	{
		var c = ShaderMetaProbe.Load();
		ShaderMetaProbe.Parse( c );
		var byPath = c.Recs.GroupBy( r => BundleIndex.NormalizePath( r.Path ).ToLowerInvariant() ).ToDictionary( g => g.Key, g => g.ToList() );
		using var index = BundleIndex.Open( Bundles );
		var tally = new Dictionary<string, int>();
		int graphs = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); } catch { continue; }
			var chunk = file.Chunks.FirstOrDefault( x => x.TypeName == "CMaterialGraph" );
			if ( chunk is null ) continue;
			var tree = Cr2wReader.ReadChunk( file, chunk, out _ );
			bool B( string n ) => tree.Get( n ) is Cr2wScalar { Integer: not 0 };
			var blend = tree.Get( "blendMode" ) is Cr2wScalar { Text: { } t } ? t : "opaque";
			byPath.TryGetValue( BundleIndex.NormalizePath( path ).ToLowerInvariant(), out var recs );
			bool has4023 = recs?.Any( r => r.Tag == 0x4023 && r.Keys[1] != 0 ) ?? false;
			bool has23 = recs?.Any( r => r.Tag == 0x23 && r.Keys[1] != 0 ) ?? false;
			string key = $"isMasked={B( "isMasked" )} canOverrideMasked={B( "canOverrideMasked" )} {blend} records={( recs is null ? "none" : "yes" )} ps@0x23={has23} ps@0x4023={has4023}";
			tally[key] = tally.GetValueOrDefault( key ) + 1;
			graphs++;
		}
		Console.WriteLine( $"{graphs} graphs" );
		foreach ( var (k, n) in tally.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,5}  {k}" );
		return 0;
	}
}
