using System.Diagnostics;
using Tw3.Archive;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Bridges The Witcher 3's <c>content\content0\shaderdx12_0.cache</c> and the in-process DXIL <see cref="ShaderGenerator"/>
/// to <see cref="RuntimeShaderCache"/>, compiling every graph shader on demand via <c>Shader.CompileAsync</c> with zero
/// shipped <c>.shader</c>/<c>.shader_c</c> files.
/// </summary>
public sealed class RuntimeShaderBridge : IDisposable
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3.shaders" );

	/// <summary>Bump whenever ShaderGen's HLSL output changes so persisted <c>.shader_c</c> caches recompile automatically.</summary>
	const string GeneratorVersion = "tw3gen-v4";

	/// <summary>Standard fallback PBR graph (GBuffer pass, tag 0x25).</summary>
	public const string FallbackPbrGraph = @"engine\materials\graphs\pbr_std.w2mg";
	public const uint FallbackPbrTag = 0x25u;

	readonly Witcher3Mount _mount;
	readonly object _cacheLock = new();

	ShaderMetaProbe.Cache? _cache;
	Dictionary<string, List<ShaderMetaProbe.Rec>>? _recsByGraph;
	Dictionary<(string Graph, uint Tag), ShaderMetaProbe.Rec>? _recByGraphTag;
	Task<bool>? _cacheLoadTask;
	bool _disposed;

	public RuntimeShaderBridge( Witcher3Mount mount )
	{
		_mount = mount;
	}

	/// <summary>True once <c>shaderdx12_0.cache</c> has been indexed successfully.</summary>
	public bool IsCacheLoaded => _cache is not null;

	/// <summary>Total number of indexed material shader records, or 0 if not yet loaded.</summary>
	public int RecordCount => _cache?.Recs.Count ?? 0;

	/// <summary>
	/// Resolves the best colour pass tag for a material graph: <c>0x25</c> (GBuffer) for opaque graphs when available,
	/// else forward passes (<c>0x21</c>, <c>0x28</c>, <c>0x29</c>). Returns <c>0</c> if the graph has no colour record.
	/// </summary>
	public uint ResolveColourTag( string graphPath, bool isOpaque )
	{
		if ( !EnsureCacheLoaded() || _recsByGraph is null )
			return 0;

		var norm = NormPath( graphPath );
		if ( !_recsByGraph.TryGetValue( norm, out var recs ) )
			return 0;

		if ( isOpaque && FindRecord( recs, 0x25u ) is not null )
			return 0x25u;

		foreach ( var tag in new uint[] { 0x21u, 0x28u, 0x29u } )
		{
			if ( FindRecord( recs, tag ) is not null )
				return tag;
		}

		return 0;
	}

	/// <summary>
	/// Compiles (or loads from local <c>.shader_c</c> cache) the s&amp;box <see cref="Shader"/> for a Witcher 3 material graph and tag.
	/// Runs cache indexing + DXIL disassembly + <see cref="ShaderGenerator"/> on a background thread and <see cref="Shader.CompileAsync"/> on the main thread.
	/// </summary>
	public async Task<Shader?> GetGraphShaderAsync( string graphPath, uint tag, bool needAlphaTest = false )
	{
		if ( _disposed || string.IsNullOrWhiteSpace( graphPath ) || tag == 0 )
			return null;

		// needAlphaTest is folded into the generated shader behind F_ALPHA_TEST from tag 0x4023 automatically.
		_ = needAlphaTest;

		if ( _cache is null && !await EnsureCacheLoadedAsync().ConfigureAwait( false ) )
			return null;

		var cache = _cache;
		var recsByGraph = _recsByGraph;
		var recByGraphTag = _recByGraphTag;
		if ( cache is null || recsByGraph is null || recByGraphTag is null )
			return null;

		var norm = NormPath( graphPath );
		if ( !recByGraphTag.TryGetValue( (norm, tag), out var rec ) || !recsByGraph.TryGetValue( norm, out var recs ) )
			return null;

		var (shaderName, versionStamp) = BuildShaderCacheKey( rec, norm, recs );

		var index = _mount.Index;
		var tw3Root = _mount.InstallRoot;
		var recPath = rec.Path;

		return await _mount.Shaders.GetOrCompileAsync(
			shaderName,
			() => GenerateOnLargeStack( cache, index, recPath, tag, recs, tw3Root ),
			versionStamp ).ConfigureAwait( false );
	}

	/// <summary>Returns the runtime-compiled fallback PBR shader (<c>engine\materials\graphs\pbr_std.w2mg</c>, tag <c>0x25</c>).</summary>
	public Task<Shader?> GetFallbackPbrShaderAsync() => GetGraphShaderAsync( FallbackPbrGraph, FallbackPbrTag );

	/// <summary>
	/// Returns true when the indexed <c>shaderdx12_0.cache</c> contains a non-redirected colour record for (<paramref name="graphPath"/>, <paramref name="tag"/>).
	/// Requires <see cref="EnsureCacheLoadedAsync"/> to have completed first.
	/// </summary>
	public bool HasGraphTag( string graphPath, uint tag )
	{
		if ( string.IsNullOrWhiteSpace( graphPath ) || tag == 0 || _recByGraphTag is null )
			return false;

		var norm = NormPath( graphPath );
		return _recByGraphTag.ContainsKey( (norm, tag) );
	}

	/// <summary>
	/// Resolves the logical <see cref="RuntimeShaderCache"/> key and version stamp for (<paramref name="graphPath"/>, <paramref name="tag"/>).
	/// Requires <see cref="EnsureCacheLoadedAsync"/> to have completed first.
	/// </summary>
	public bool TryGetShaderCacheKey( string graphPath, uint tag, out string shaderName, out string versionStamp )
	{
		shaderName = string.Empty;
		versionStamp = string.Empty;

		if ( string.IsNullOrWhiteSpace( graphPath ) || tag == 0 || _recByGraphTag is null || _recsByGraph is null )
			return false;

		var norm = NormPath( graphPath );
		if ( !_recByGraphTag.TryGetValue( (norm, tag), out var rec ) || !_recsByGraph.TryGetValue( norm, out var recs ) )
			return false;

		(shaderName, versionStamp) = BuildShaderCacheKey( rec, norm, recs );
		return true;
	}

	/// <summary>
	/// Scans persisted <c>*.stamp</c> files in <paramref name="cacheDir"/> and returns the matching
	/// (<c>GraphPath</c>, <c>Tag</c>) pairs present in <c>shaderdx12_0.cache</c>, skipping unsupported/redirected graphs.
	/// </summary>
	public List<(string GraphPath, uint Tag)> FindCachedGraphTags( string cacheDir )
	{
		var results = new List<(string GraphPath, uint Tag)>();
		var recByGraphTag = _recByGraphTag;
		if ( recByGraphTag is null || string.IsNullOrWhiteSpace( cacheDir ) || !System.IO.Directory.Exists( cacheDir ) )
			return results;

		var cachedNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		try
		{
			foreach ( var stampPath in System.IO.Directory.EnumerateFiles( cacheDir, "tw3_gen_*.stamp" ) )
			{
				var stem = Path.GetFileNameWithoutExtension( stampPath );
				if ( string.IsNullOrEmpty( stem ) )
					continue;

				var compiledPath = Path.Combine( cacheDir, stem + ".shader_c" );
				if ( File.Exists( compiledPath ) )
					cachedNames.Add( stem );
			}
		}
		catch
		{
			return results;
		}

		if ( cachedNames.Count == 0 )
			return results;

		foreach ( var ((norm, tag), rec) in recByGraphTag )
		{
			var baseName = GenBaseName( rec.Path, tag );
			if ( cachedNames.Contains( baseName ) )
				results.Add( (rec.Path, tag) );
		}

		results.Sort( static ( a, b ) =>
		{
			var cmp = StringComparer.OrdinalIgnoreCase.Compare( a.GraphPath, b.GraphPath );
			return cmp != 0 ? cmp : a.Tag.CompareTo( b.Tag );
		} );
		return results;
	}

	static (string ShaderName, string VersionStamp) BuildShaderCacheKey( ShaderMetaProbe.Rec rec, string norm, List<ShaderMetaProbe.Rec> recs )
	{
		var shaderName = GenBaseName( rec.Path, rec.Tag );
		var dsKey = rec.Keys.Length > 4 ? rec.Keys[4] : 0UL;
		var maskRec = FindRecord( recs, 0x4023u );
		var maskPsKey = maskRec?.Keys[1] ?? 0UL;
		var skySuffix = norm.Contains( "sky_layered", StringComparison.OrdinalIgnoreCase ) ? ":skyv2" : string.Empty;
		var versionStamp = $"{GeneratorVersion}:{Hex( rec.Keys[1] )}:{Hex( rec.Keys[0] )}:{Hex( dsKey )}:{Hex( maskPsKey )}{skySuffix}";
		return (shaderName, versionStamp);
	}

	static string? GenerateOnLargeStack(
		ShaderMetaProbe.Cache cache,
		BundleIndex index,
		string graphPath,
		uint tag,
		List<ShaderMetaProbe.Rec> recs,
		string? tw3Root )
	{
		string? hlsl = null;
		GenResult? result = null;
		Exception? failure = null;

		// Complex DXIL graphs (e.g. terrain_material.w2mg) can recurse deeply during backward tracing;
		// run on an 8 MB stack thread to stay well clear of the default 1 MB thread-pool stack limit.
		var thread = new Thread( () =>
		{
			try
			{
				(hlsl, result) = GenerateShaderSource( cache, index, graphPath, tag, recs, tw3Root );
			}
			catch ( Exception ex )
			{
				failure = ex;
			}
		}, 8 * 1024 * 1024 )
		{
			IsBackground = true,
			Name = "TW3.ShaderGen"
		};

		thread.Start();
		thread.Join();

		if ( failure is not null )
		{
			Log.Warning( $"ShaderGen exception for {graphPath} (0x{tag:X}): {failure.Message}" );
			return null;
		}

		if ( string.IsNullOrWhiteSpace( hlsl ) )
		{
			Log.Warning( $"ShaderGen failed for {graphPath} (0x{tag:X}): {result?.Error ?? "empty output"}" );
			return null;
		}

		return hlsl;
	}

	/// <summary>
	/// Asynchronously indexes <c>content\content0\shaderdx12_0.cache</c> on a background thread so callers never block the main thread.
	/// Safe to call concurrently; shares a single in-flight indexing task across async and synchronous callers.
	/// </summary>
	public Task<bool> EnsureCacheLoadedAsync()
	{
		if ( _cache is not null )
			return Task.FromResult( true );

		lock ( _cacheLock )
		{
			if ( _cache is not null )
				return Task.FromResult( true );
			if ( _disposed )
				return Task.FromResult( false );

			_cacheLoadTask ??= Task.Run( LoadCacheCore );
			return _cacheLoadTask;
		}
	}

	bool EnsureCacheLoaded()
	{
		if ( _cache is not null )
			return true;

		return EnsureCacheLoadedAsync().GetAwaiter().GetResult();
	}

	bool LoadCacheCore()
	{
		var root = _mount.InstallRoot;
		if ( string.IsNullOrWhiteSpace( root ) )
		{
			Log.Warning( "Cannot open shaderdx12_0.cache: Witcher 3 install root is unknown." );
			return false;
		}

		var cachePath = Path.Combine( root, "content", "content0", "shaderdx12_0.cache" );
		if ( !File.Exists( cachePath ) )
		{
			Log.Warning( $"shaderdx12_0.cache not found at {cachePath}" );
			return false;
		}

		try
		{
			var sw = Stopwatch.StartNew();
			var cache = ShaderMetaProbe.Load( cachePath );
			ShaderMetaProbe.Parse( cache );
			if ( !string.IsNullOrEmpty( cache.Stop ) )
				Log.Warning( $"shaderdx12_0.cache metadata parse stopped early: {cache.Stop}" );

			var byGraph = new Dictionary<string, List<ShaderMetaProbe.Rec>>( StringComparer.OrdinalIgnoreCase );
			var byGraphTag = new Dictionary<(string Graph, uint Tag), ShaderMetaProbe.Rec>();

			foreach ( var rec in cache.Recs )
			{
				var norm = NormPath( rec.Path );
				if ( !byGraph.TryGetValue( norm, out var list ) )
					byGraph[norm] = list = new List<ShaderMetaProbe.Rec>();
				list.Add( rec );

				if ( rec.Keys[1] != 0 )
				{
					var key = (norm, rec.Tag);
					if ( !byGraphTag.TryGetValue( key, out var existing ) || rec.Offset < existing.Offset )
						byGraphTag[key] = rec;
				}
			}

			lock ( _cacheLock )
			{
				if ( _disposed )
					return false;

				_recsByGraph = byGraph;
				_recByGraphTag = byGraphTag;
				_cache = cache;
			}

			Log.Info( $"Indexed shaderdx12_0.cache: {cache.Entries.Count} DXIL blobs, {cache.Recs.Count} records across {byGraph.Count} graphs in {sw.ElapsedMilliseconds} ms" );
			return true;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Failed to open shaderdx12_0.cache: {ex.Message}" );
			return false;
		}
	}

	public void Dispose()
	{
		lock ( _cacheLock )
		{
			_disposed = true;
			_cacheLoadTask = null;
			_cache = null;
			_recsByGraph = null;
			_recByGraphTag = null;
		}
	}
}
