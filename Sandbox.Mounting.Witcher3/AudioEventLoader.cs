using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.Audio;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Lazily parses Wwise <c>HIRC</c>/<c>STID</c> tables across every <c>.bnk</c> in <c>soundspc.cache</c>,
/// matches event names from bundle CSV/XML metadata via Wwise FNV-1 hashing, and exposes:
/// <list type="bullet">
///   <item><c>mount://witcher3/data/audio/banks.json</c> — soundbank summaries (<c>bankId</c>, <c>name</c>, counts)</item>
///   <item><c>mount://witcher3/data/audio/events.json</c> — compact event-to-<c>.wem</c> resolution map</item>
/// </list>
/// Also exposes programmatic lookup by both numeric FNV-1 Event ID and event name.
/// </summary>
static class AudioEventLoader
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly Regex TokenRegex = new( @"[A-Za-z][A-Za-z0-9_]{2,80}", RegexOptions.Compiled );

	static readonly object Lock = new();
	static Witcher3Mount? _mount;
	static WwiseBankIndex? _index;
	static Dictionary<uint, string>? _eventNames;

	/// <summary>
	/// Registers lazy JSON data loaders for <c>data/audio/banks.json</c> and <c>data/audio/events.json</c>.
	/// Does not read <c>soundspc.cache</c> or any bundle until first access.
	/// </summary>
	public static void Register( MountContext context, Witcher3Mount mount )
	{
		lock ( Lock )
		{
			_mount = mount;
			_index = null;
			_eventNames = null;
		}

		context.Add( ResourceType.Text, "data/audio/banks.json", new DataJsonLoader( BuildBanksJson ) );
		context.Add( ResourceType.Text, "data/audio/events.json", new DataJsonLoader( BuildEventsJson ) );

		Log.Info( "Registered audio event index (lazy): mount://witcher3/data/audio/banks.json, mount://witcher3/data/audio/events.json" );
	}

	/// <summary>Clears cached Wwise HIRC tables and mount reference on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( Lock )
		{
			_index = null;
			_eventNames = null;
			_mount = null;
		}
	}

	/// <summary>Ensures the Wwise <c>HIRC</c> index and matched event names are parsed (lazy, thread-safe).</summary>
	public static WwiseBankIndex EnsureLoaded( out IReadOnlyDictionary<uint, string> eventNames )
	{
		lock ( Lock )
		{
			if ( _index is not null && _eventNames is not null )
			{
				eventNames = _eventNames;
				return _index;
			}

			var mount = _mount ?? throw new InvalidOperationException( "AudioEventLoader is not registered" );
			var index = WwiseHirc.ParseAll( mount.Sounds );
			var names = MatchEventNamesFromMetadata( mount.Index, index );

			_index = index;
			_eventNames = names;
			eventNames = names;

			Log.Info( $"Parsed Wwise HIRC: {index.Banks.Count} banks, {index.ResolvedEvents.Count} events ({names.Count} named), {index.TotalWemLinks} resolved WEM links ({index.TotalParseErrors} errors)" );
			return index;
		}
	}

	/// <summary>Looks up resolved events by numeric Wwise FNV-1 Event ID.</summary>
	public static bool TryGetEvent( uint eventId, out IReadOnlyList<WwiseResolvedEvent> events, out string? knownName )
	{
		var index = EnsureLoaded( out var names );
		events = index.ResolveEvent( eventId );
		names.TryGetValue( eventId, out knownName );
		return events.Count > 0;
	}

	/// <summary>Looks up resolved events by event name (hashed with Wwise's lowercase FNV-1 32-bit hash).</summary>
	public static bool TryGetEvent( string eventName, out IReadOnlyList<WwiseResolvedEvent> events )
	{
		if ( string.IsNullOrWhiteSpace( eventName ) )
		{
			events = Array.Empty<WwiseResolvedEvent>();
			return false;
		}

		var index = EnsureLoaded( out _ );
		events = index.ResolveEvent( eventName.Trim() );
		return events.Count > 0;
	}

	/// <summary>Resolves all mount-relative <c>.wem</c> paths (<c>sounds/{bank}/{id}.wem</c> or <c>sounds/loose/{id}.wem</c>) for an event name.</summary>
	public static string[] ResolveWemPaths( string eventName )
	{
		var index = EnsureLoaded( out _ );
		return ResolveWemPaths( index, index.ResolveEvent( eventName ) );
	}

	/// <summary>Resolves all mount-relative <c>.wem</c> paths for a numeric Event ID.</summary>
	public static string[] ResolveWemPaths( uint eventId )
	{
		var index = EnsureLoaded( out _ );
		return ResolveWemPaths( index, index.ResolveEvent( eventId ) );
	}

	static string[] ResolveWemPaths( WwiseBankIndex index, IReadOnlyList<WwiseResolvedEvent> events )
	{
		if ( events.Count == 0 )
			return Array.Empty<string>();

		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var paths = new List<string>();
		foreach ( var ev in events )
		{
			foreach ( var wemId in ev.ResolvedWemIds )
			{
				var path = index.ResolveWemPath( wemId, ev.BankName );
				if ( seen.Add( path ) )
					paths.Add( path );
			}
		}

		return paths.ToArray();
	}

	static Dictionary<uint, string> MatchEventNamesFromMetadata( BundleIndex bundles, WwiseBankIndex wwise )
	{
		var matched = new Dictionary<uint, string>();
		if ( wwise.EventsById.Count == 0 )
			return matched;

		foreach ( var (path, entry) in bundles.Files )
		{
			if ( !path.EndsWith( ".csv", StringComparison.OrdinalIgnoreCase ) && !path.EndsWith( ".xml", StringComparison.OrdinalIgnoreCase ) )
				continue;

			byte[] raw;
			try
			{
				raw = entry.Bundle.Read( entry );
			}
			catch ( Exception )
			{
				continue;
			}

			var text = Encoding.UTF8.GetString( raw );
			foreach ( Match match in TokenRegex.Matches( text ) )
			{
				var token = match.Value;
				var hash = WwiseHirc.HashEventName( token );
				if ( wwise.EventsById.ContainsKey( hash ) )
					matched.TryAdd( hash, token );
			}
		}

		return matched;
	}

	sealed record BankSummaryJson( uint BankId, string Name, uint Version, int EmbeddedWemCount, int EventCount, int SoundCount, int MusicCount );
	sealed record EventSummaryJson( uint Id, string? Name, string Bank, string[] Actions, string[]? Wems );

	static string BuildBanksJson()
	{
		Witcher3Mount.Trace( "data", "data/audio/banks.json" );
		var index = EnsureLoaded( out _ );

		var banks = index.Banks
			.OrderBy( b => b.Name, StringComparer.OrdinalIgnoreCase )
			.Select( b => new BankSummaryJson(
				b.Header.BankId,
				b.Name,
				b.Header.Version,
				b.EmbeddedWems.Count,
				b.Events.Count,
				b.Sounds.Count,
				b.MusicObjectCount ) )
			.ToArray();

		return DataSerializers.Json( new { count = banks.Length, banks } );
	}

	static string BuildEventsJson()
	{
		Witcher3Mount.Trace( "data", "data/audio/events.json" );
		var index = EnsureLoaded( out var names );

		var list = new List<EventSummaryJson>( index.ResolvedEvents.Count );
		foreach ( var ev in index.ResolvedEvents )
		{
			names.TryGetValue( ev.EventId, out var name );

			var actions = ev.ActionTypes.Length == 0
				? Array.Empty<string>()
				: ev.ActionTypes.Select( a => a.ToString() ).ToArray();

			string[]? wems = null;
			if ( ev.ResolvedWemIds.Length > 0 )
			{
				wems = new string[ev.ResolvedWemIds.Length];
				for ( var i = 0; i < ev.ResolvedWemIds.Length; i++ )
					wems[i] = index.ResolveWemPath( ev.ResolvedWemIds[i], ev.BankName );
			}

			list.Add( new EventSummaryJson( ev.EventId, name, ev.BankName, actions, wems ) );
		}

		return DataSerializers.Json( new
		{
			count = list.Count,
			uniqueEventIds = index.EventsById.Count,
			namedCount = names.Count,
			resolvedWemLinks = index.TotalWemLinks,
			events = list,
		} );
	}

	/// <summary>Console command to verify Wwise HIRC bank/event parsing and sample resolved music/SFX events.</summary>
	[ConCmd( "witcher3_audio_events_test", Help = "Parse Wwise HIRC tables and log bank/event/WEM counts plus sample resolved music & SFX events. Optional arg: event name or numeric Event ID." )]
	public static void AudioEventsTestCommand( string? query = null )
	{
		WwiseBankIndex index;
		IReadOnlyDictionary<uint, string> names;
		try
		{
			index = EnsureLoaded( out names );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"[witcher3_audio_events_test] Failed to load Wwise HIRC index: {ex.Message}" );
			return;
		}

		var totalSounds = index.Banks.Sum( b => b.Sounds.Count );
		var totalMusic = index.Banks.Sum( b => b.MusicObjectCount );
		var eventsWithWems = index.ResolvedEvents.Count( e => e.ResolvedWemIds.Length > 0 );

		Log.Info(
			$"[witcher3_audio_events_test] Banks={index.Banks.Count}, Events={index.ResolvedEvents.Count} (unique={index.EventsById.Count}, named={names.Count}), " +
			$"Sounds={totalSounds}, MusicObjects={totalMusic}, EventsWithWems={eventsWithWems}, ResolvedWemLinks={index.TotalWemLinks}, ParseErrors={index.TotalParseErrors}" );

		if ( !string.IsNullOrWhiteSpace( query ) )
		{
			var trimmed = query.Trim();
			var id = uint.TryParse( trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed )
				? parsed
				: WwiseHirc.HashEventName( trimmed );

			var matches = index.ResolveEvent( id );
			names.TryGetValue( id, out var matchedName );
			if ( matches.Count == 0 )
			{
				Log.Warning( $"[witcher3_audio_events_test] No HIRC event found for '{trimmed}' (id={id} / 0x{id:X8})." );
				return;
			}

			foreach ( var ev in matches )
			{
				var sample = string.Join( ", ", ev.ResolvedWemIds.Take( 5 ).Select( w => index.ResolveWemPath( w, ev.BankName ) ) );
				Log.Info(
					$"[witcher3_audio_events_test] Match: id={ev.EventId} (0x{ev.EventId:X8}) name='{matchedName ?? trimmed}' bank={ev.BankName} " +
					$"actions=[{string.Join( ",", ev.ActionTypes )}] wems={ev.ResolvedWemIds.Length} [{sample}]" );
			}
			return;
		}

		var sampleMusic = index.ResolvedEvents.FirstOrDefault( e =>
			e.BankName.StartsWith( "music_", StringComparison.OrdinalIgnoreCase ) && e.ResolvedWemIds.Length > 0 );

		if ( sampleMusic is not null )
		{
			names.TryGetValue( sampleMusic.EventId, out var mName );
			var mPaths = string.Join( ", ", sampleMusic.ResolvedWemIds.Take( 4 ).Select( w => index.ResolveWemPath( w, sampleMusic.BankName ) ) );
			Log.Info(
				$"[witcher3_audio_events_test] Sample Music: bank={sampleMusic.BankName} eventId={sampleMusic.EventId} (0x{sampleMusic.EventId:X8}) " +
				$"name='{mName ?? "(unnamed)"}' actions=[{string.Join( ",", sampleMusic.ActionTypes )}] wems={sampleMusic.ResolvedWemIds.Length} [{mPaths}]" );
		}

		var sampleSfx = index.ResolvedEvents.FirstOrDefault( e =>
			e.BankName.Equals( "sign_igni", StringComparison.OrdinalIgnoreCase ) && e.ResolvedWemIds.Length > 0 )
			?? index.ResolvedEvents.FirstOrDefault( e => !e.BankName.StartsWith( "music_", StringComparison.OrdinalIgnoreCase ) && e.ResolvedWemIds.Length > 0 );

		if ( sampleSfx is not null )
		{
			names.TryGetValue( sampleSfx.EventId, out var sName );
			var sPaths = string.Join( ", ", sampleSfx.ResolvedWemIds.Take( 4 ).Select( w => index.ResolveWemPath( w, sampleSfx.BankName ) ) );
			Log.Info(
				$"[witcher3_audio_events_test] Sample SFX:   bank={sampleSfx.BankName} eventId={sampleSfx.EventId} (0x{sampleSfx.EventId:X8}) " +
				$"name='{sName ?? "(unnamed)"}' actions=[{string.Join( ",", sampleSfx.ActionTypes )}] wems={sampleSfx.ResolvedWemIds.Length} [{sPaths}]" );
		}
	}
}
