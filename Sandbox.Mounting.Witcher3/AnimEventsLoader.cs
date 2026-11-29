using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Lazily serves animation event tracks (<c>.w2anims</c> inline events and <c>.w2animev</c> event files) as JSON text resources:
/// <list type="bullet">
///   <item><description><c>mount://witcher3/data/animevents/index.json</c> — directory of all indexed <c>.w2anims</c> and <c>.w2animev</c> sets</description></item>
///   <item><description><c>mount://witcher3/data/animevents/&lt;setPathWithoutExt&gt;.json</c> — lazily resolved via <see cref="ResourceLoader.ResolveChild"/> on <c>data/animevents</c></description></item>
/// </list>
/// </summary>
public static class AnimEventsLoader
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object RegistryLock = new();

	static AnimEventsRootLoader? _rootLoader;

	/// <summary>
	/// Scans <paramref name="index"/> for <c>.w2anims</c> and <c>.w2animev</c> files and registers the lazy
	/// <c>data/animevents</c> parent loader (with <see cref="ResourceLoader.ResolveChild"/>) plus <c>data/animevents/index.json</c>.
	/// Does not read any bundle payloads during registration.
	/// </summary>
	public static void Register( MountContext context, BundleIndex index )
	{
		var sets = new Dictionary<string, AnimEventSetRecord>( StringComparer.OrdinalIgnoreCase );
		var animsCount = 0;
		var animevCount = 0;

		foreach ( var (path, entry) in index.Files )
		{
			if ( path.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) )
			{
				var key = path[..^8];
				sets[key] = sets.TryGetValue( key, out var existing )
					? existing with { AnimsPath = path, AnimsEntry = entry }
					: new AnimEventSetRecord( key, path, entry, null, null );
				animsCount++;
			}
			else if ( path.EndsWith( ".w2animev", StringComparison.OrdinalIgnoreCase ) )
			{
				var key = path[..^9];
				sets[key] = sets.TryGetValue( key, out var existing )
					? existing with { AnimevPath = path, AnimevEntry = entry }
					: new AnimEventSetRecord( key, null, null, path, entry );
				animevCount++;
			}
		}

		var orderedKeys = sets.Keys.OrderBy( static k => k, StringComparer.OrdinalIgnoreCase ).ToArray();
		var root = new AnimEventsRootLoader( sets, orderedKeys, animsCount, animevCount )
		{
			Flags = ResourceFlags.DeveloperOnly,
		};

		lock ( RegistryLock )
		{
			_rootLoader = root;
		}

		context.Add( ResourceType.Text, "data/animevents", root );
		context.Add( ResourceType.Text, "data/animevents/index.json", new DataJsonLoader( root.BuildIndexJson ) { Flags = ResourceFlags.DeveloperOnly } );

		Log.Info( $"Registered animation events: {orderedKeys.Length} sets ({animsCount} .w2anims, {animevCount} .w2animev, lazy ResolveChild at mount://witcher3/data/animevents/<setPathWithoutExt>.json)" );
	}

	/// <summary>Clears cached animation-event registry state on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			_rootLoader?.ClearCache();
			_rootLoader = null;
		}
	}

	/// <summary>Parses and returns animation events for <paramref name="setPathWithoutExt"/> (cached per set), or null if unknown.</summary>
	public static W2AnimEvents? LoadSet( string setPathWithoutExt )
	{
		AnimEventsRootLoader? root;
		lock ( RegistryLock )
		{
			root = _rootLoader;
		}

		return root?.LoadParsed( NormalizeSetKey( setPathWithoutExt ) );
	}

	internal static string NormalizeSetKey( string name )
	{
		var key = name.Trim().Replace( '\\', '/' ).TrimStart( '/' );
		if ( key.EndsWith( ".json", StringComparison.OrdinalIgnoreCase ) )
			key = key[..^5];
		if ( key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) )
			key = key[..^8];
		else if ( key.EndsWith( ".w2animev", StringComparison.OrdinalIgnoreCase ) )
			key = key[..^9];
		return key;
	}

	/// <summary>Console command that tests Geralt's sword combat animation events (or a specified set path) via <see cref="ResourceLoader.ResolveChild"/>.</summary>
	[ConCmd( "witcher3_animevents_test", Help = "Test parsing animation events (default: animations/man/combat/man_geralt_sword). Usage: witcher3_animevents_test [setPathWithoutExt]" )]
	public static void AnimEventsTestCommand( string? setPath = null )
	{
		AnimEventsRootLoader? root;
		lock ( RegistryLock )
		{
			root = _rootLoader;
		}

		if ( root is null )
		{
			Log.Warning( "[witcher3_animevents_test] AnimEventsLoader is not registered." );
			return;
		}

		var target = string.IsNullOrWhiteSpace( setPath )
			? "animations/man/combat/man_geralt_sword"
			: NormalizeSetKey( setPath );

		var child = root.ResolveChildForTest( target + ".json" );
		if ( child is null )
		{
			Log.Warning( $"[witcher3_animevents_test] Set not found via ResolveChild: '{target}' (indexed {root.SetCount} sets)." );
			return;
		}

		try
		{
			var parsed = root.LoadParsed( target );
			var json = child.LoadJson();
			if ( parsed is null )
			{
				Log.Warning( $"[witcher3_animevents_test] Failed to parse '{target}'." );
				return;
			}

			var typeBreakdown = parsed.Events
				.GroupBy( static e => e.EventType, StringComparer.Ordinal )
				.OrderByDescending( static g => g.Count() )
				.Take( 8 )
				.Select( static g => $"{g.Key}={g.Count()}" );

			Log.Info(
				$"[witcher3_animevents_test] IndexedSets={root.SetCount} (.w2anims={root.AnimsCount}, .w2animev={root.AnimevCount}) | " +
				$"Target='{target}' | Clips={parsed.ByAnimation.Count}, Events={parsed.Events.Count}, JsonBytes={json.Length}" );
			Log.Info( $"[witcher3_animevents_test] Top event types: {string.Join( ", ", typeBreakdown )}" );

			if ( parsed.ExternalEventFiles.Count > 0 )
				Log.Info( $"[witcher3_animevents_test] External .w2animev refs: {string.Join( ", ", parsed.ExternalEventFiles )}" );

			// Sample combat attack clip with CPreAttackEvent hit window if present, else first clip.
			var sampleClip = parsed.ByAnimation
				.FirstOrDefault( static kv => kv.Value.Any( static e => e.HitWindow is not null ) );
			if ( sampleClip.Value is null )
				sampleClip = parsed.ByAnimation.FirstOrDefault();

			if ( sampleClip.Value is not null )
			{
				Log.Info( $"[witcher3_animevents_test] Sample clip '{sampleClip.Key}' ({sampleClip.Value.Count} events):" );
				foreach ( var ev in sampleClip.Value.Take( 8 ) )
				{
					var detail = ev.HitWindow is { } hw
						? $"hitWindow(attack={hw.AttackName}, range={hw.RangeName}, swing={hw.SwingType}, sound={hw.SoundAttackType})"
						: ev.SoundEventName is not null
							? $"sound='{ev.SoundEventName}' bone='{ev.Bone}'"
							: ev.EffectName is not null
								? $"effect='{ev.EffectName}'"
								: ev.EnumVariant is { } en
									? $"enum={en.EnumType}:{en.EnumValue}"
									: "";
					Log.Info( $"  t={ev.StartTime:F3}s dur={ev.Duration:F3}s [{ev.EventType}] '{ev.EventName}' {detail}" );
				}
			}
		}
		catch ( Exception ex )
		{
			Log.Warning( $"[witcher3_animevents_test] Error loading '{target}': {ex.Message}" );
		}
	}
}

sealed record AnimEventSetRecord(
	string Key,
	string? AnimsPath,
	BundleEntry? AnimsEntry,
	string? AnimevPath,
	BundleEntry? AnimevEntry );

/// <summary>
/// Parent loader at <c>data/animevents</c>. Loading it directly returns the set index JSON;
/// <see cref="ResolveChild"/> lazily resolves any <c>&lt;setPathWithoutExt&gt;.json</c> child.
/// </summary>
sealed class AnimEventsRootLoader(
	Dictionary<string, AnimEventSetRecord> setsByKey,
	string[] orderedKeys,
	int animsCount,
	int animevCount ) : ResourceLoader<Witcher3Mount>
{
	readonly object _cacheLock = new();
	readonly Dictionary<string, W2AnimEvents> _parsedCache = new( StringComparer.OrdinalIgnoreCase );

	public int SetCount => orderedKeys.Length;
	public int AnimsCount => animsCount;
	public int AnimevCount => animevCount;

	public void ClearCache()
	{
		lock ( _cacheLock )
		{
			_parsedCache.Clear();
		}
	}

	public string BuildIndexJson()
	{
		Witcher3Mount.Trace( "data", "data/animevents/index.json" );
		var entries = orderedKeys.Select( k =>
		{
			var rec = setsByKey[k];
			return new
			{
				set = rec.Key,
				path = $"data/animevents/{rec.Key}.json",
				hasAnims = rec.AnimsEntry is not null,
				hasAnimev = rec.AnimevEntry is not null,
			};
		} ).ToArray();

		return DataSerializers.Json( new
		{
			count = entries.Length,
			animsCount,
			animevCount,
			sets = entries,
		} );
	}

	public W2AnimEvents? LoadParsed( string key )
	{
		if ( !setsByKey.TryGetValue( key, out var rec ) )
			return null;

		lock ( _cacheLock )
		{
			if ( _parsedCache.TryGetValue( rec.Key, out var cached ) )
				return cached;
		}

		W2AnimEvents parsed;
		if ( rec.AnimsEntry is not null && rec.AnimevEntry is not null )
		{
			var a = W2AnimEvents.Parse( rec.AnimsEntry.Bundle.Read( rec.AnimsEntry ) );
			var b = W2AnimEvents.Parse( rec.AnimevEntry.Bundle.Read( rec.AnimevEntry ) );
			parsed = W2AnimEvents.Merge( [a, b] );
		}
		else if ( rec.AnimsEntry is not null )
		{
			parsed = W2AnimEvents.Parse( rec.AnimsEntry.Bundle.Read( rec.AnimsEntry ) );
		}
		else if ( rec.AnimevEntry is not null )
		{
			parsed = W2AnimEvents.Parse( rec.AnimevEntry.Bundle.Read( rec.AnimevEntry ) );
		}
		else
		{
			return null;
		}

		lock ( _cacheLock )
		{
			_parsedCache[rec.Key] = parsed;
		}

		return parsed;
	}

	public string BuildSetJson( AnimEventSetRecord rec )
	{
		var parsed = LoadParsed( rec.Key )
			?? throw new InvalidDataException( $"animation event set '{rec.Key}' could not be loaded" );

		var sourceType = rec.AnimsEntry is not null && rec.AnimevEntry is not null
			? "w2anims+w2animev"
			: rec.AnimsEntry is not null
				? "w2anims"
				: "w2animev";

		return DataSerializers.Json( new
		{
			set = rec.Key,
			sourceType,
			requiredSfxTag = parsed.RequiredSfxTag,
			externalEventFiles = parsed.ExternalEventFiles.Count > 0 ? parsed.ExternalEventFiles : null,
			animationCount = parsed.ByAnimation.Count,
			totalEvents = parsed.Events.Count,
			animations = parsed.ByAnimation,
		} );
	}

	internal AnimEventSetChildLoader? ResolveChildForTest( string name )
		=> ResolveChild( name, out _ ) as AnimEventSetChildLoader;

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Text;
		if ( string.IsNullOrEmpty( name ) )
			return null;

		var trimmed = name.Trim().Replace( '\\', '/' ).TrimStart( '/' );
		if ( trimmed.Equals( "index.json", StringComparison.OrdinalIgnoreCase ) )
			return new DataJsonLoader( BuildIndexJson );

		var key = AnimEventsLoader.NormalizeSetKey( trimmed );
		if ( string.IsNullOrEmpty( key ) || !setsByKey.TryGetValue( key, out var rec ) )
			return null;

		return new AnimEventSetChildLoader( this, rec );
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "data", Path );
		return BuildIndexJson();
	}
}

/// <summary>Lazy child loader for one <c>data/animevents/&lt;setPathWithoutExt&gt;.json</c> document.</summary>
sealed class AnimEventSetChildLoader( AnimEventsRootLoader parent, AnimEventSetRecord record ) : ResourceLoader<Witcher3Mount>
{
	internal string LoadJson() => parent.BuildSetJson( record );

	protected override object Load()
	{
		Witcher3Mount.Trace( "animevents", Path );
		return LoadJson();
	}
}
