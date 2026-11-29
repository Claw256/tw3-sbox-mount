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
	const string GeneratorVersion = "tw3gen-v3";

	/// <summary>Standard fallback PBR graph (GBuffer pass, tag 0x25).</summary>
	public const string FallbackPbrGraph = @"engine\materials\graphs\pbr_std.w2mg";
	public const uint FallbackPbrTag = 0x25u;

	/// <summary>
	/// Maximum generated HLSL line count allowed for non-exempt (non-sky / non-terrain / non-water) graphs before
	/// skipping cold compilation to prevent <c>vfx_vulkan.dll</c> combo-explosion stalls during streaming.
	/// </summary>
	const int MaxNonExemptHlslLines = 250;

	/// <summary>
	/// Character detail-dissolve variants (e.g. <c>fx/shaders/characters/pbr_std_tint_mask_det_dissolve.w2mg</c>) emit
	/// 187+ line / 10.6 KB shaders with 5 textures, 12 material uniforms, 61 temporaries, and 4 static combos whose
	/// cold compilation stalls <c>vfx_vulkan.dll</c>. Redirect them directly to the already-compiled fallback PBR graph.
	/// </summary>
	static bool ShouldRedirectToFallbackPbr( string normGraphPath ) =>
		normGraphPath.Contains( "_det_dissolve", StringComparison.OrdinalIgnoreCase )
		|| normGraphPath.Contains( "pbr_std_tint_mask_det_dissolve", StringComparison.OrdinalIgnoreCase );

	static bool IsExemptFromLineCap( string graphPath ) =>
		graphPath.Contains( "sky_layered", StringComparison.OrdinalIgnoreCase )
		|| graphPath.Contains( "terrain_material", StringComparison.OrdinalIgnoreCase )
		|| graphPath.Contains( "water", StringComparison.OrdinalIgnoreCase );

	readonly Witcher3Mount _mount;
	readonly object _cacheLock = new();

	ShaderMetaProbe.Cache? _cache;
	Dictionary<string, List<ShaderMetaProbe.Rec>>? _recsByGraph;
	Dictionary<(string Graph, uint Tag), ShaderMetaProbe.Rec>? _recByGraphTag;
	bool _cacheLoadAttempted;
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
		if ( ShouldRedirectToFallbackPbr( norm ) )
			return FallbackPbrTag;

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
	/// Runs DXIL disassembly + <see cref="ShaderGenerator"/> on a background thread and <see cref="Shader.CompileAsync"/> on the main thread.
	/// </summary>
	public Task<Shader?> GetGraphShaderAsync( string graphPath, uint tag, bool needAlphaTest = false )
	{
		if ( _disposed || string.IsNullOrWhiteSpace( graphPath ) || tag == 0 )
			return Task.FromResult<Shader?>( null );

		// needAlphaTest is folded into the generated shader behind F_ALPHA_TEST from tag 0x4023 automatically.
		_ = needAlphaTest;

		if ( !EnsureCacheLoaded() || _cache is null || _recsByGraph is null || _recByGraphTag is null )
			return Task.FromResult<Shader?>( null );

		var norm = NormPath( graphPath );
		if ( ShouldRedirectToFallbackPbr( norm ) )
			return GetFallbackPbrShaderAsync();

		if ( !_recByGraphTag.TryGetValue( (norm, tag), out var rec ) || !_recsByGraph.TryGetValue( norm, out var recs ) )
			return Task.FromResult<Shader?>( null );

		var shaderName = GenBaseName( rec.Path, tag );
		var dsKey = rec.Keys.Length > 4 ? rec.Keys[4] : 0UL;
		var maskRec = FindRecord( recs, 0x4023u );
		var maskPsKey = maskRec?.Keys[1] ?? 0UL;
		var skySuffix = norm.Contains( "sky_layered", StringComparison.OrdinalIgnoreCase ) ? ":skyv2" : string.Empty;
		var versionStamp = $"{GeneratorVersion}:{Hex( rec.Keys[1] )}:{Hex( rec.Keys[0] )}:{Hex( dsKey )}:{Hex( maskPsKey )}{skySuffix}";

		var cache = _cache;
		var index = _mount.Index;
		var tw3Root = _mount.InstallRoot;
		var recPath = rec.Path;

		return _mount.Shaders.GetOrCompileAsync(
			shaderName,
			() => GenerateOnLargeStack( cache, index, recPath, tag, recs, tw3Root ),
			versionStamp );
	}

	/// <summary>Returns the runtime-compiled fallback PBR shader (<c>engine\materials\graphs\pbr_std.w2mg</c>, tag <c>0x25</c>).</summary>
	public Task<Shader?> GetFallbackPbrShaderAsync() => GetGraphShaderAsync( FallbackPbrGraph, FallbackPbrTag );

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

		if ( !IsExemptFromLineCap( graphPath ) )
		{
			var lineCount = CountLines( hlsl );
			if ( lineCount > MaxNonExemptHlslLines )
			{
				Log.Warning( $"ShaderGen skipped oversized shader {graphPath} (0x{tag:X}): {lineCount} lines > {MaxNonExemptHlslLines} (avoiding vfx_vulkan.dll cold-compile stall)" );
				return null;
			}
		}

		return hlsl;
	}

	static int CountLines( string text )
	{
		var lines = 1;
		foreach ( var ch in text )
		{
			if ( ch == '\n' )
				lines++;
		}
		return lines;
	}

	bool EnsureCacheLoaded()
	{
		if ( _cache is not null )
			return true;

		lock ( _cacheLock )
		{
			if ( _cache is not null )
				return true;
			if ( _cacheLoadAttempted || _disposed )
				return false;

			_cacheLoadAttempted = true;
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

				_recsByGraph = byGraph;
				_recByGraphTag = byGraphTag;
				_cache = cache;

				Log.Info( $"Indexed shaderdx12_0.cache: {cache.Entries.Count} DXIL blobs, {cache.Recs.Count} records across {byGraph.Count} graphs in {sw.ElapsedMilliseconds} ms" );
				return true;
			}
			catch ( Exception ex )
			{
				Log.Warning( $"Failed to open shaderdx12_0.cache: {ex.Message}" );
				return false;
			}
		}
	}

	public void Dispose()
	{
		lock ( _cacheLock )
		{
			_disposed = true;
			_cache = null;
			_recsByGraph = null;
			_recByGraphTag = null;
		}
	}
}
