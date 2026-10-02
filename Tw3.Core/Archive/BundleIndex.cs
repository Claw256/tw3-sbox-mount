namespace Tw3.Archive;

/// <summary>
/// A virtual file system over every bundle in content0/bundles. Paths are normalized to
/// forward slashes and looked up case-insensitively. When several bundles contain the same
/// path, the first bundle (by file name) wins and the clash is counted in <see cref="DuplicateCount"/>.
/// </summary>
public sealed class BundleIndex : IDisposable
{
	readonly List<BundleFile> _bundles = [];
	readonly Dictionary<string, BundleEntry> _files = new( StringComparer.OrdinalIgnoreCase );

	public IReadOnlyList<BundleFile> Bundles => _bundles;
	public IReadOnlyDictionary<string, BundleEntry> Files => _files;
	public int DuplicateCount { get; private set; }

	public static string NormalizePath( string path ) => path.Replace( '\\', '/' ).Trim( '/' );

	/// <summary>Opens every *.bundle in the folder and indexes its TOC. Payloads are not read.</summary>
	public static BundleIndex Open( string bundlesDir )
	{
		var index = new BundleIndex();

		var paths = Directory.GetFiles( bundlesDir, "*.bundle" )
			.OrderBy( p => p, StringComparer.OrdinalIgnoreCase );

		foreach ( var path in paths )
		{
			var bundle = BundleFile.Open( path );
			index._bundles.Add( bundle );

			foreach ( var entry in bundle.Entries )
			{
				if ( !index._files.TryAdd( NormalizePath( entry.Name ), entry ) )
					index.DuplicateCount++;
			}
		}

		return index;
	}

	public bool TryGet( string path, out BundleEntry entry ) => _files.TryGetValue( NormalizePath( path ), out entry! );

	public byte[] Read( string path )
	{
		if ( !TryGet( path, out var entry ) )
			throw new FileNotFoundException( $"Not in any bundle: {path}" );

		return entry.Bundle.Read( entry );
	}

	public void Dispose()
	{
		foreach ( var bundle in _bundles )
			bundle.Dispose();

		_bundles.Clear();
		_files.Clear();
	}
}
