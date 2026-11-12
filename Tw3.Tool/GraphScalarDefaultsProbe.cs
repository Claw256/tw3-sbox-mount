using Tw3.Archive;
using Tw3.CR2W;

/// <summary>
/// graph-scalar-defaults: over every CMaterialParameterScalar chunk of every .w2mg, how often the `scalar` property is written (and with which values)
/// versus omitted. The CR2W rule is that a property equal to its default is omitted, so the value that is never written is the default.
/// </summary>
static class GraphScalarDefaultsProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	public static int Run()
	{
		using var index = BundleIndex.Open( Bundles );
		int total = 0, omitted = 0;
		var values = new Dictionary<double, int>();
		var omittedNames = new Dictionary<string, int>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); } catch { continue; }
			foreach ( var c in file.Chunks.Where( x => x.TypeName == "CMaterialParameterScalar" ) )
			{
				var t = Cr2wReader.ReadChunk( file, c, out _ );
				total++;
				if ( t.Get( "scalar" ) is Cr2wScalar s ) values[s.Real] = values.GetValueOrDefault( s.Real ) + 1;
				else { omitted++; var n = t.Get( "parameterName" ) is Cr2wScalar { Text: { } nm } ? nm : "?"; omittedNames[n] = omittedNames.GetValueOrDefault( n ) + 1; }
			}
		}
		Console.WriteLine( $"{total} CMaterialParameterScalar chunks: scalar written in {total - omitted}, omitted in {omitted}" );
		Console.WriteLine( "most common written values: " + string.Join( ", ", values.OrderByDescending( x => x.Value ).Take( 12 ).Select( x => $"{x.Key:G6} x{x.Value}" ) ) );
		Console.WriteLine( $"written value exactly 1: {values.GetValueOrDefault( 1.0 )}; exactly 0: {values.GetValueOrDefault( 0.0 )}" );
		Console.WriteLine( "most common omitted names: " + string.Join( ", ", omittedNames.OrderByDescending( x => x.Value ).Take( 25 ).Select( x => $"{x.Key} x{x.Value}" ) ) );
		return 0;
	}
}
