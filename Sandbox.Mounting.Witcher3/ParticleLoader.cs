using System.Text.Json;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Mounts The Witcher 3 <c>.w2p</c> (<c>CParticleSystem</c>) particle definitions lazily via
/// <see cref="ResourceLoader.ResolveChild"/> at <c>mount://witcher3/data/particles/&lt;pathWithoutExt&gt;.json</c>,
/// plus <c>mount://witcher3/data/particles/index.json</c>.
/// </summary>
static class ParticleLoader
{
	const string ParticleExtension = ".w2p";
	const string DefaultTestStem = "fx/environment/cloud/clear_layer_mesh";

	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object RegistryLock = new();
	static ParticleRootLoader? _rootLoader;

	/// <summary>
	/// Indexes all <c>.w2p</c> files in <paramref name="index"/> and registers the lazy parent loader
	/// at <c>data/particles</c> plus the index at <c>data/particles/index.json</c>.
	/// </summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		var entries = new Dictionary<string, BundleEntry>( StringComparer.OrdinalIgnoreCase );
		var stems = new List<string>();

		foreach ( var (path, entry) in index.Files )
		{
			if ( !path.EndsWith( ParticleExtension, StringComparison.OrdinalIgnoreCase ) )
				continue;

			var stem = path[..^ParticleExtension.Length];
			if ( entries.TryAdd( stem, entry ) )
				stems.Add( stem );
		}

		stems.Sort( StringComparer.Ordinal );
		var root = new ParticleRootLoader( entries, stems ) { Flags = ResourceFlags.DeveloperOnly };

		lock ( RegistryLock )
			_rootLoader = root;

		context.Add( ResourceType.Text, "data/particles", root );
		context.Add( ResourceType.Text, "data/particles/index.json", new DataJsonLoader( root.BuildIndexJson ) );

		Log.Info( $"Registered {stems.Count} .w2p particle systems (lazy ResolveChild at mount://witcher3/data/particles/<pathWithoutExt>.json)" );
	}

	/// <summary>Clears cached particle registry references on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( RegistryLock )
			_rootLoader = null;
	}

	/// <summary>Console command that tests resolving and decoding a <c>.w2p</c> particle system via <see cref="ResourceLoader.ResolveChild"/>.</summary>
	[ConCmd( "witcher3_particle_test", Help = "Test decoding a Witcher 3 .w2p particle system via ResolveChild. Usage: witcher3_particle_test [pathWithoutExt]" )]
	public static async Task ParticleTestCommand( string? pathArg = null )
	{
		ParticleRootLoader? root;
		lock ( RegistryLock )
			root = _rootLoader;

		if ( root is null )
		{
			Log.Warning( "[witcher3_particle_test] ParticleLoader is not registered." );
			return;
		}

		var stem = NormalizeStem( string.IsNullOrWhiteSpace( pathArg ) ? DefaultTestStem : pathArg );
		var mountPath = $"data/particles/{stem}.json";
		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );

		string? json = null;
		var res = mount?.GetByPath( mountPath );
		if ( res is not null )
			json = await res.GetOrCreate() as string;

		if ( string.IsNullOrEmpty( json ) )
		{
			var child = root.ResolveChildForTest( $"{stem}.json" );
			json = child?.LoadJson();
		}

		if ( string.IsNullOrEmpty( json ) )
		{
			Log.Warning( $"[witcher3_particle_test] FAILED to resolve mount://witcher3/{mountPath} (total registered={root.Count})" );
			return;
		}

		using var doc = JsonDocument.Parse( json );
		var emitters = doc.RootElement.TryGetProperty( "emitters", out var em ) && em.ValueKind == JsonValueKind.Array ? em.GetArrayLength() : 0;
		var firstSummary = "";
		if ( emitters > 0 )
		{
			var e0 = em[0];
			var name = e0.TryGetProperty( "name", out var n ) ? n.GetString() : "";
			var drawer = e0.TryGetProperty( "drawerType", out var d ) ? d.GetString() : "";
			var graph = e0.TryGetProperty( "materialGraph", out var g ) ? g.GetString() : "";
			var texCount = e0.TryGetProperty( "textures", out var t ) && t.ValueKind == JsonValueKind.Array ? t.GetArrayLength() : 0;
			firstSummary = $" | emitter[0]='{name}' drawer={drawer} graph={graph} textures={texCount}";
		}

		Log.Info( $"[witcher3_particle_test] OK: mount://witcher3/{mountPath} ({json.Length} chars) | emitters={emitters}{firstSummary}" );
	}

	internal static string NormalizeStem( string raw )
	{
		var s = raw.Trim().Replace( '\\', '/' );
		const string mountPrefix = "mount://witcher3/";
		if ( s.StartsWith( mountPrefix, StringComparison.OrdinalIgnoreCase ) )
			s = s[mountPrefix.Length..];
		const string dataPrefix = "data/particles/";
		if ( s.StartsWith( dataPrefix, StringComparison.OrdinalIgnoreCase ) )
			s = s[dataPrefix.Length..];
		if ( s.EndsWith( ".json", StringComparison.OrdinalIgnoreCase ) )
			s = s[..^5];
		if ( s.EndsWith( ParticleExtension, StringComparison.OrdinalIgnoreCase ) )
			s = s[..^ParticleExtension.Length];
		return s.Trim( '/' );
	}
}

/// <summary>
/// Lazy parent loader registered at <c>mount://witcher3/data/particles</c>.
/// Resolves <c>&lt;pathWithoutExt&gt;.json</c> (and <c>index.json</c>) via <see cref="ResourceLoader.ResolveChild"/>.
/// </summary>
sealed class ParticleRootLoader( Dictionary<string, BundleEntry> entriesByStem, List<string> sortedStems ) : ResourceLoader<Witcher3Mount>
{
	string? _cachedIndexJson;

	internal int Count => sortedStems.Count;

	internal string BuildIndexJson()
		=> _cachedIndexJson ??= JsonSerializer.Serialize( new { kind = "particles", count = sortedStems.Count, paths = sortedStems } );

	internal ParticleChildLoader? ResolveChildForTest( string name )
		=> ResolveChild( name, out _ ) as ParticleChildLoader;

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Text;
		if ( string.IsNullOrWhiteSpace( name ) )
			return null;

		var trimmed = name.Trim().Replace( '\\', '/' ).Trim( '/' );
		if ( trimmed.Equals( "index.json", StringComparison.OrdinalIgnoreCase ) )
			return new DataJsonLoader( BuildIndexJson );

		var stem = ParticleLoader.NormalizeStem( trimmed );
		if ( !entriesByStem.TryGetValue( stem, out var entry ) )
			return null;

		return new ParticleChildLoader( entry );
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "particles_index", Path );
		return BuildIndexJson();
	}
}

/// <summary>Lazy child loader that decodes one <c>.w2p</c> particle system to JSON on demand.</summary>
sealed class ParticleChildLoader( BundleEntry entry ) : ResourceLoader<Witcher3Mount>
{
	internal string LoadJson()
	{
		var raw = entry.Bundle.Read( entry );
		return W2Particle.Parse( raw ).ToJson();
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "particle", Path );
		return LoadJson();
	}
}
