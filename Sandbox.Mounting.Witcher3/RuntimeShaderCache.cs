using System.Collections.Concurrent;
using System.Text;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// <c>LoadAsync()</c>-safe runtime shader compilation and local <c>.shader_c</c> cache manager.
/// Deduplicates concurrent compiles per shader name, reuses persisted <c>.shader_c</c> artifacts across
/// launches when their version stamp matches, and falls back cleanly on compile failure.
/// </summary>
public sealed class RuntimeShaderCache : IDisposable
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3.shaders" );
	static readonly TimeSpan CompileTimeout = TimeSpan.FromSeconds( 45 );

	readonly ConcurrentDictionary<string, Task<Shader?>> _tasks = new( StringComparer.OrdinalIgnoreCase );
	readonly SemaphoreSlim _compileGate = new( 1, 1 );
	readonly string _cacheDir;
	readonly bool _isMountedAssetCache;
	readonly string? _sboxRoot;

	int _cachedHits;
	int _compiledCount;
	int _failedCount;

	/// <summary>Resolved on-disk directory for cached <c>.shader_c</c> and <c>.stamp</c> files.</summary>
	public string CacheDirectory => _cacheDir;

	/// <summary>Number of shaders loaded directly from persisted <c>.shader_c</c> without recompiling.</summary>
	public int CachedCount => Volatile.Read( ref _cachedHits );

	/// <summary>Number of shaders compiled at runtime via <see cref="Shader.CompileAsync(string, string, CancellationToken)"/>.</summary>
	public int CompiledCount => Volatile.Read( ref _compiledCount );

	/// <summary>Number of shader compile/load attempts that failed and returned <c>null</c>.</summary>
	public int FailedCount => Volatile.Read( ref _failedCount );

	/// <summary>Total number of unique shader keys tracked in this session.</summary>
	public int TrackedCount => _tasks.Count;

	/// <summary>Returns true if <paramref name="name"/> is already loaded and valid in the in-memory session cache.</summary>
	public bool IsCachedInMemory( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return false;

		var key = NormalizeName( name );
		return _tasks.TryGetValue( key, out var task ) && task.IsCompletedSuccessfully && task.Result is { IsValid: true };
	}

	/// <summary>Returns true if a valid persisted <c>.shader_c</c> with matching <paramref name="versionStamp"/> exists on disk.</summary>
	public bool HasValidDiskCache( string name, string versionStamp )
	{
		if ( !_isMountedAssetCache || string.IsNullOrWhiteSpace( name ) )
			return false;

		var key = NormalizeName( name );
		var cachedShaderFile = Path.Combine( _cacheDir, $"{key}.shader_c" );
		var stampFile = Path.Combine( _cacheDir, $"{key}.stamp" );
		return HasValidDiskCache( cachedShaderFile, stampFile, versionStamp ?? string.Empty );
	}

	public RuntimeShaderCache()
	{
		(_cacheDir, _isMountedAssetCache, _sboxRoot) = ResolveCacheDirectory();
	}

	/// <summary>
	/// Returns a sanitized shader name suitable for <see cref="GetOrCompileAsync"/> (e.g. <c>tw3_rt_foo_bar</c>).
	/// </summary>
	public static string SanitizeName( string raw, string prefix = "tw3_rt_" )
	{
		var sb = new StringBuilder( prefix.Length + raw.Length );
		sb.Append( prefix );
		foreach ( var ch in raw )
		{
			if ( char.IsAsciiLetterOrDigit( ch ) )
				sb.Append( char.ToLowerInvariant( ch ) );
			else
				sb.Append( '_' );
		}

		return sb.ToString();
	}

	/// <summary>
	/// Loads a cached runtime shader or compiles it asynchronously via <see cref="Shader.CompileAsync(string, string, CancellationToken)"/>.
	/// Safe to call concurrently from <c>ResourceLoader.LoadAsync()</c>; never blocks the main thread.
	/// </summary>
	/// <param name="name">Logical shader name (without <c>.shader</c> extension, e.g. <c>tw3_rt_foo</c>).</param>
	/// <param name="generateHlsl">Callback invoked on a background thread on cache miss to generate the full <c>.shader</c> source.</param>
	/// <param name="versionStamp">Opaque version/hash stamp; cached <c>.shader_c</c> is reused only if its <c>.stamp</c> matches.</param>
	public Task<Shader?> GetOrCompileAsync( string name, Func<string?> generateHlsl, string versionStamp )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( name );
		ArgumentNullException.ThrowIfNull( generateHlsl );

		var key = NormalizeName( name );
		return _tasks.GetOrAdd( key, k => LoadOrCompileCoreAsync( k, generateHlsl, versionStamp ?? string.Empty ) );
	}

	/// <summary>Clears in-memory shader task entries and resets session counters.</summary>
	public void Clear()
	{
		_tasks.Clear();
		Interlocked.Exchange( ref _cachedHits, 0 );
		Interlocked.Exchange( ref _compiledCount, 0 );
		Interlocked.Exchange( ref _failedCount, 0 );
	}

	public void Dispose() => Clear();

	async Task<Shader?> LoadOrCompileCoreAsync( string name, Func<string?> generateHlsl, string versionStamp )
	{
		var cachedShaderFile = Path.Combine( _cacheDir, $"{name}.shader_c" );
		var stampFile = Path.Combine( _cacheDir, $"{name}.stamp" );
		var failedFile = Path.Combine( _cacheDir, $"{name}.failed" );

		// 0. Fast-fail if this exact shader+version previously failed or timed out
		if ( HasValidFailedSentinel( failedFile, versionStamp ) )
		{
			Interlocked.Increment( ref _failedCount );
			PublishOnDemandProgress( name, compiling: false );
			return null;
		}

		// 1. Fast path: persisted .shader_c with matching version stamp in mounted Assets/shaders/witcher3/cache
		if ( _isMountedAssetCache && HasValidDiskCache( cachedShaderFile, stampFile, versionStamp ) )
		{
			try
			{
				if ( !ThreadSafe.IsMainThread )
					await GameTask.MainThread();

				var loaded = Shader.Load( $"shaders/witcher3/cache/{name}.shader" );
				if ( loaded is { IsValid: true } )
				{
					Interlocked.Increment( ref _cachedHits );
					PublishOnDemandProgress( name, compiling: false );
					return loaded;
				}
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Cached shader load failed for '{name}', recompiling: {ex.Message}" );
			}
		}

		PublishOnDemandProgress( name, compiling: true );

		// 2. Cache miss: generate HLSL on a background thread
		string? hlsl;
		try
		{
			hlsl = await Task.Run( generateHlsl ).ConfigureAwait( false );
		}
		catch ( Exception ex )
		{
			Interlocked.Increment( ref _failedCount );
			WriteFailedSentinel( failedFile, versionStamp, $"HLSL generation failed: {ex.Message}" );
			Log.Warning( $"HLSL generation failed for '{name}': {ex.Message}" );
			PublishOnDemandProgress( name, compiling: false );
			return null;
		}

		if ( string.IsNullOrWhiteSpace( hlsl ) )
		{
			Interlocked.Increment( ref _failedCount );
			WriteFailedSentinel( failedFile, versionStamp, "empty HLSL source" );
			Log.Warning( $"HLSL generator returned empty source for '{name}'" );
			PublishOnDemandProgress( name, compiling: false );
			return null;
		}

		// 3. Compile on the main thread (serialized so vfx_vulkan isn't hammered concurrently, bounded by CompileTimeout)
		await _compileGate.WaitAsync().ConfigureAwait( false );
		try
		{
			PublishOnDemandProgress( name, compiling: true );

			if ( !ThreadSafe.IsMainThread )
				await GameTask.MainThread();

			using var cts = new CancellationTokenSource( CompileTimeout );
			var compileTask = Shader.CompileAsync( name, hlsl, cts.Token );
			var completed = await Task.WhenAny( compileTask, Task.Delay( CompileTimeout ) );
			if ( completed != compileTask )
			{
				cts.Cancel();
				_ = compileTask.ContinueWith( t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted );
				Interlocked.Increment( ref _failedCount );
				WriteFailedSentinel( failedFile, versionStamp, $"timed out after {CompileTimeout.TotalSeconds:0}s" );
				Log.Warning( $"Shader compile timed out after {CompileTimeout.TotalSeconds:0}s for '{name}'; falling back." );
				return null;
			}

			var compiled = await compileTask;
			if ( compiled is not { IsValid: true } )
			{
				Interlocked.Increment( ref _failedCount );
				WriteFailedSentinel( failedFile, versionStamp, "invalid/null shader result" );
				Log.Warning( $"Shader.CompileAsync returned invalid/null shader for '{name}'" );
				return null;
			}

			Interlocked.Increment( ref _compiledCount );
			DeleteFailedSentinel( failedFile );
			PersistCompiledShader( name, cachedShaderFile, stampFile, versionStamp );
			return compiled;
		}
		catch ( OperationCanceledException )
		{
			Interlocked.Increment( ref _failedCount );
			WriteFailedSentinel( failedFile, versionStamp, $"timed out after {CompileTimeout.TotalSeconds:0}s" );
			Log.Warning( $"Shader compile cancelled/timed out after {CompileTimeout.TotalSeconds:0}s for '{name}'; falling back." );
			return null;
		}
		catch ( ShaderCompileException ex )
		{
			Interlocked.Increment( ref _failedCount );
			var detail = ex.Errors is { Count: > 0 }
				? string.Join( Environment.NewLine, ex.Errors.Take( 6 ) )
				: ex.Message;
			WriteFailedSentinel( failedFile, versionStamp, detail );
			Log.Warning( $"Shader compile failed for '{name}': {detail}" );
			return null;
		}
		catch ( Exception ex )
		{
			Interlocked.Increment( ref _failedCount );
			WriteFailedSentinel( failedFile, versionStamp, ex.Message );
			Log.Warning( $"Unexpected error compiling shader '{name}': {ex.Message}" );
			return null;
		}
		finally
		{
			_compileGate.Release();
			PublishOnDemandProgress( name, compiling: false );
		}
	}

	void PublishOnDemandProgress( string shaderName, bool compiling )
	{
		if ( Witcher3Mount.IsPrewarming )
			return;

		var cached = CachedCount;
		var compiled = CompiledCount;
		var failed = FailedCount;
		var done = cached + compiled + failed;
		var total = Math.Max( TrackedCount, done );

		if ( compiling )
		{
			Witcher3Mount.SetShaderProgress( "compiling", done, total, cached, compiled, failed, ShortDisplayName( shaderName ) );
		}
		else if ( done >= total )
		{
			Witcher3Mount.SetShaderProgress( "done", done, total, cached, compiled, failed, "ready" );
		}
		else
		{
			Witcher3Mount.SetShaderProgress( "compiling", done, total, cached, compiled, failed, ShortDisplayName( shaderName ) );
		}
	}

	static string ShortDisplayName( string name )
	{
		if ( string.IsNullOrEmpty( name ) )
			return string.Empty;

		const string genPrefix = "tw3_gen_";
		if ( name.StartsWith( genPrefix, StringComparison.OrdinalIgnoreCase ) )
			name = name[genPrefix.Length..];

		const string engineGraphs = "engine_materials_graphs_";
		if ( name.StartsWith( engineGraphs, StringComparison.OrdinalIgnoreCase ) )
			name = name[engineGraphs.Length..];

		return name;
	}

	static bool HasValidFailedSentinel( string failedFile, string versionStamp )
	{
		try
		{
			if ( !File.Exists( failedFile ) )
				return false;

			var firstLine = File.ReadLines( failedFile ).FirstOrDefault()?.Trim() ?? string.Empty;
			return string.Equals( firstLine, versionStamp.Trim(), StringComparison.Ordinal );
		}
		catch
		{
			return false;
		}
	}

	void WriteFailedSentinel( string failedFile, string versionStamp, string reason )
	{
		try
		{
			System.IO.Directory.CreateDirectory( _cacheDir );
			File.WriteAllText( failedFile, $"{versionStamp.Trim()}{Environment.NewLine}{reason}" );
		}
		catch { }
	}

	static void DeleteFailedSentinel( string failedFile )
	{
		try
		{
			if ( File.Exists( failedFile ) )
				File.Delete( failedFile );
		}
		catch { }
	}

	static bool HasValidDiskCache( string cachedShaderFile, string stampFile, string versionStamp )
	{
		try
		{
			if ( !File.Exists( cachedShaderFile ) || !File.Exists( stampFile ) )
				return false;

			var existingStamp = File.ReadAllText( stampFile ).Trim();
			return string.Equals( existingStamp, versionStamp.Trim(), StringComparison.Ordinal );
		}
		catch
		{
			return false;
		}
	}

	void PersistCompiledShader( string name, string cachedShaderFile, string stampFile, string versionStamp )
	{
		try
		{
			var sourceCompiled = FindEngineCompiledShader( name );
			if ( sourceCompiled is null )
				return;

			System.IO.Directory.CreateDirectory( _cacheDir );

			var tempCopy = cachedShaderFile + ".tmp";
			File.Copy( sourceCompiled, tempCopy, overwrite: true );
			File.Move( tempCopy, cachedShaderFile, overwrite: true );
			File.WriteAllText( stampFile, versionStamp );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Could not persist compiled shader '{name}' to {_cacheDir}: {ex.Message}" );
		}
	}

	string? FindEngineCompiledShader( string name )
	{
		var fileName = $"{name}.shader_c";
		var candidates = new List<string>( 3 );

		if ( !string.IsNullOrEmpty( _sboxRoot ) )
			candidates.Add( Path.Combine( _sboxRoot, ".source2", "shadercache", "compiled", fileName ) );

		candidates.Add( Path.Combine( Environment.CurrentDirectory, ".source2", "shadercache", "compiled", fileName ) );

		try
		{
			candidates.Add( Path.GetFullPath( Path.Combine( AppContext.BaseDirectory, "..", "..", ".source2", "shadercache", "compiled", fileName ) ) );
		}
		catch { }

		foreach ( var path in candidates )
		{
			if ( File.Exists( path ) )
				return path;
		}

		return null;
	}

	static string NormalizeName( string name )
	{
		var clean = name.Trim().Replace( '\\', '/' );
		var slash = clean.LastIndexOf( '/' );
		if ( slash >= 0 )
			clean = clean[(slash + 1)..];

		if ( clean.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) )
			clean = clean[..^".shader".Length];

		return clean.ToLowerInvariant();
	}

	static (string CacheDir, bool IsMountedAssetCache, string? SboxRoot) ResolveCacheDirectory()
	{
		// 1. Assembly location: <sbox>/mounts/Witcher3/package.local.witcher3.dll
		try
		{
			var asmLocation = typeof( RuntimeShaderCache ).Assembly.Location;
			if ( !string.IsNullOrEmpty( asmLocation ) )
			{
				var asmDir = Path.GetDirectoryName( asmLocation );
				if ( !string.IsNullOrEmpty( asmDir ) && System.IO.Directory.Exists( Path.Combine( asmDir, "Assets" ) ) )
				{
					var sboxRoot = Path.GetFullPath( Path.Combine( asmDir, "..", ".." ) );
					return (Path.Combine( asmDir, "Assets", "shaders", "witcher3", "cache" ), true, sboxRoot);
				}
			}
		}
		catch { }

		// 2. Environment.CurrentDirectory -> mounts/Witcher3/Assets/shaders/witcher3/cache
		try
		{
			var mountDir = Path.Combine( Environment.CurrentDirectory, "mounts", "Witcher3" );
			if ( System.IO.Directory.Exists( mountDir ) )
				return (Path.Combine( mountDir, "Assets", "shaders", "witcher3", "cache" ), true, Environment.CurrentDirectory);
		}
		catch { }

		// 3. AppContext.BaseDirectory -> ../../mounts/Witcher3/Assets/shaders/witcher3/cache
		try
		{
			var sboxRoot = Path.GetFullPath( Path.Combine( AppContext.BaseDirectory, "..", ".." ) );
			var mountDir = Path.Combine( sboxRoot, "mounts", "Witcher3" );
			if ( System.IO.Directory.Exists( mountDir ) )
				return (Path.Combine( mountDir, "Assets", "shaders", "witcher3", "cache" ), true, sboxRoot);
		}
		catch { }

		// 4. Fallback: %LOCALAPPDATA%\tw3_mount\shadercache
		var localAppData = Environment.GetFolderPath( Environment.SpecialFolder.LocalApplicationData );
		var fallback = Path.Combine( localAppData, "tw3_mount", "shadercache" );
		return (fallback, false, null);
	}
}
