using System.Buffers.Binary;
using System.Text;
using Tw3.Archive;

namespace Tw3.Audio;

/// <summary>Wwise media stream storage mode in <c>AkBankSourceData</c>.</summary>
public enum WwiseStreamType : byte
{
	Embedded = 0,
	Prefetch = 1,
	Streamed = 2,
}

/// <summary>Wwise <c>CAkAction</c> action type (high byte of <c>ulActionType</c>).</summary>
public enum WwiseActionType : byte
{
	Stop = 0x01,
	Pause = 0x02,
	Resume = 0x03,
	Play = 0x04,
	Mute = 0x0A,
	Unmute = 0x0B,
	SetVoicePitch = 0x0C,
	ResetVoicePitch = 0x0D,
	SetVoiceVolume = 0x0E,
	SetBusVolume = 0x10,
	SetState = 0x12,
	SetGameParameter = 0x13,
	SetSwitch = 0x19,
	Seek = 0x1E,
	Trigger = 0x21,
}

/// <summary>Wwise <c>HIRC</c> object type tag.</summary>
public enum WwiseHircObjectType : byte
{
	Settings = 1,
	Sound = 2,
	EventAction = 3,
	Event = 4,
	RandomSequenceContainer = 5,
	SwitchContainer = 6,
	ActorMixer = 7,
	Bus = 8,
	LayerContainer = 9,
	MusicSegment = 10,
	MusicTrack = 11,
	MusicSwitchContainer = 12,
	MusicPlaylistContainer = 13,
	Attenuation = 14,
}

/// <summary>Wwise <c>BKHD</c> bank header summary.</summary>
public sealed record WwiseBankHeader( uint Version, uint BankId );

/// <summary>One bank ID-to-name entry from a <c>STID</c> chunk.</summary>
public sealed record WwiseStidEntry( uint BankId, string Name );

/// <summary>One media source reference from <c>AkBankSourceData</c>.</summary>
public sealed record WwiseSoundSource( uint SourceId, WwiseStreamType StreamType, uint PluginId );

/// <summary>Parsed <c>CAkSound</c> (<c>type = 2</c>).</summary>
public sealed record WwiseSoundObject( uint Id, uint SourceId, WwiseStreamType StreamType, uint PluginId, uint DirectParentId );

/// <summary>Parsed <c>CAkAction</c> (<c>type = 3</c>).</summary>
public sealed record WwiseEventAction( uint Id, byte Scope, WwiseActionType ActionType, uint ReferenceId );

/// <summary>Parsed <c>CAkEvent</c> (<c>type = 4</c>).</summary>
public sealed record WwiseEventObject( uint Id, uint[] ActionIds );

/// <summary>Parsed hierarchy container (<c>type = 5, 6, 7, 8, 10, 12, 13</c>) with its child object IDs.</summary>
public sealed record WwiseContainerObject( uint Id, WwiseHircObjectType Type, uint DirectParentId, uint[] ChildIds );

/// <summary>Parsed <c>CAkMusicTrack</c> (<c>type = 11</c>) with its <c>.wem</c> source references.</summary>
public sealed record WwiseMusicTrackObject( uint Id, WwiseSoundSource[] Sources );

/// <summary>One Wwise event resolved through its actions and container/music hierarchy to concrete <c>.wem</c> source IDs.</summary>
public sealed record WwiseResolvedEvent( uint EventId, string BankName, uint BankId, WwiseActionType[] ActionTypes, uint[] ResolvedWemIds );

/// <summary>Parsed <c>BKHD</c>, <c>STID</c>, <c>DIDX</c>, and <c>HIRC</c> contents of a single Wwise soundbank.</summary>
public sealed class WwiseBankData
{
	public required string Name { get; init; }
	public required string EntryName { get; init; }
	public required WwiseBankHeader Header { get; init; }
	public required IReadOnlyList<WwiseStidEntry> StringIds { get; init; }
	public required IReadOnlyList<BankWem> EmbeddedWems { get; init; }
	public required IReadOnlyDictionary<uint, WwiseSoundObject> Sounds { get; init; }
	public required IReadOnlyDictionary<uint, WwiseEventAction> Actions { get; init; }
	public required IReadOnlyDictionary<uint, WwiseEventObject> Events { get; init; }
	public required IReadOnlyDictionary<uint, WwiseContainerObject> Containers { get; init; }
	public required IReadOnlyDictionary<uint, WwiseMusicTrackObject> MusicTracks { get; init; }
	public required int MusicObjectCount { get; init; }
	public required int ParseErrors { get; init; }
}

/// <summary>
/// Indexed <c>HIRC</c>/<c>STID</c> audio hierarchy across every <c>.bnk</c> in a <see cref="SoundCache"/>,
/// with event-to-<c>.wem</c> resolution by both numeric FNV-1 Event ID and event name.
/// </summary>
public sealed class WwiseBankIndex
{
	public required IReadOnlyList<WwiseBankData> Banks { get; init; }
	public required IReadOnlyDictionary<uint, string> BankNamesById { get; init; }
	public required IReadOnlyList<WwiseResolvedEvent> ResolvedEvents { get; init; }
	public required IReadOnlyDictionary<uint, WwiseResolvedEvent[]> EventsById { get; init; }
	public required IReadOnlySet<uint> LooseWemIds { get; init; }
	public required IReadOnlyDictionary<uint, string> EmbeddedWemBankById { get; init; }
	public required IReadOnlyDictionary<string, IReadOnlySet<uint>> EmbeddedWemsByBank { get; init; }
	public required int TotalWemLinks { get; init; }
	public required int TotalParseErrors { get; init; }

	/// <summary>Looks up all resolved event entries matching a numeric Wwise Event ID.</summary>
	public IReadOnlyList<WwiseResolvedEvent> ResolveEvent( uint eventId )
		=> EventsById.TryGetValue( eventId, out var list ) ? list : Array.Empty<WwiseResolvedEvent>();

	/// <summary>Hashes <paramref name="eventName"/> with Wwise's lowercase FNV-1 32-bit hash and looks up matching resolved events.</summary>
	public IReadOnlyList<WwiseResolvedEvent> ResolveEvent( string eventName )
		=> string.IsNullOrEmpty( eventName ) ? Array.Empty<WwiseResolvedEvent>() : ResolveEvent( WwiseHirc.HashEventName( eventName ) );

	/// <summary>
	/// Resolves a numeric <c>.wem</c> source ID to its mount-relative sound path (<c>sounds/{bank}/{id}.wem</c>
	/// or <c>sounds/loose/{id}.wem</c>), preferring the event's own bank when embedded there.
	/// </summary>
	public string ResolveWemPath( uint wemId, string bankName )
	{
		if ( EmbeddedWemsByBank.TryGetValue( bankName, out var inBank ) && inBank.Contains( wemId ) )
			return $"sounds/{bankName}/{wemId}.wem";

		if ( LooseWemIds.Contains( wemId ) )
			return $"sounds/loose/{wemId}.wem";

		if ( EmbeddedWemBankById.TryGetValue( wemId, out var otherBank ) )
			return $"sounds/{otherBank}/{wemId}.wem";

		return $"sounds/loose/{wemId}.wem";
	}
}

/// <summary>
/// Parser for Wwise v150 (The Witcher 3 Next-Gen) soundbank chunks (<c>BKHD</c>, <c>STID</c>, <c>DIDX</c>, <c>HIRC</c>)
/// and event-to-<c>.wem</c> hierarchy resolution.
/// </summary>
public static class WwiseHirc
{
	const uint Fnv1OffsetBasis = 2166136261u;
	const uint Fnv1Prime = 16777619u;

	/// <summary>
	/// Computes Wwise's lowercase 32-bit FNV-1 hash (offset <c>2166136261</c>, prime <c>16777619</c>)
	/// used for event names, bank names, states, and switches.
	/// </summary>
	public static uint HashEventName( string name )
	{
		ArgumentNullException.ThrowIfNull( name );

		var hash = Fnv1OffsetBasis;
		for ( var i = 0; i < name.Length; i++ )
		{
			var c = name[i];
			if ( c is >= 'A' and <= 'Z' )
				c = (char)(c + ('a' - 'A'));

			hash *= Fnv1Prime;
			hash ^= (byte)c;
		}

		return hash;
	}

	/// <summary>Parses a single <c>.bnk</c> entry from <paramref name="cache"/> (skips reading the <c>DATA</c> payload).</summary>
	public static WwiseBankData ParseBank( SoundCache cache, SoundCacheEntry bank )
	{
		var stem = Path.GetFileNameWithoutExtension( bank.Name );
		var chunks = WwiseBank.ReadChunks( cache, bank );

		var header = new WwiseBankHeader( 0, 0 );
		var stids = new List<WwiseStidEntry>();
		var embeddedWems = new List<BankWem>();
		byte[]? hircPayload = null;
		byte[]? didxPayload = null;
		long dataStart = 0;
		uint dataSize = 0;

		foreach ( var chunk in chunks )
		{
			switch ( chunk.Tag )
			{
				case "BKHD" when chunk.Size >= 8:
				{
					var b = cache.Read( bank, chunk.PayloadOffset, Math.Min( chunk.Size, 16 ) );
					header = new WwiseBankHeader(
						BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 0 ) ),
						BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 4 ) ) );
					break;
				}
				case "STID" when chunk.Size >= 8:
				{
					var b = cache.Read( bank, chunk.PayloadOffset, chunk.Size );
					ParseStid( b, stids );
					break;
				}
				case "DIDX" when chunk.Size >= 12:
				{
					didxPayload = cache.Read( bank, chunk.PayloadOffset, chunk.Size );
					break;
				}
				case "DATA":
				{
					dataStart = chunk.PayloadOffset;
					dataSize = (uint)chunk.Size;
					break;
				}
				case "HIRC" when chunk.Size >= 4:
				{
					hircPayload = cache.Read( bank, chunk.PayloadOffset, chunk.Size );
					break;
				}
			}
		}

		if ( didxPayload is not null )
			ParseDidx( didxPayload, dataStart, dataSize, embeddedWems );

		return BuildBankData( stem, bank.Name, header, stids, embeddedWems, hircPayload );
	}

	/// <summary>Parses a complete in-memory <c>.bnk</c> buffer.</summary>
	public static WwiseBankData ParseBank( string entryName, ReadOnlySpan<byte> data )
	{
		var stem = Path.GetFileNameWithoutExtension( entryName );
		var header = new WwiseBankHeader( 0, 0 );
		var stids = new List<WwiseStidEntry>();
		var embeddedWems = new List<BankWem>();
		ReadOnlySpan<byte> hircPayload = default;
		ReadOnlySpan<byte> didxPayload = default;
		long dataStart = 0;
		uint dataSize = 0;

		var at = 0;
		while ( at + 8 <= data.Length )
		{
			var tag = Encoding.ASCII.GetString( data.Slice( at, 4 ) );
			var size = BinaryPrimitives.ReadUInt32LittleEndian( data.Slice( at + 4, 4 ) );
			var payloadOffset = at + 8;
			if ( payloadOffset + size > data.Length )
				break;

			var slice = data.Slice( payloadOffset, (int)size );
			switch ( tag )
			{
				case "BKHD" when slice.Length >= 8:
					header = new WwiseBankHeader(
						BinaryPrimitives.ReadUInt32LittleEndian( slice ),
						BinaryPrimitives.ReadUInt32LittleEndian( slice[4..] ) );
					break;
				case "STID" when slice.Length >= 8:
					ParseStid( slice, stids );
					break;
				case "DIDX" when slice.Length >= 12:
					didxPayload = slice;
					break;
				case "DATA":
					dataStart = payloadOffset;
					dataSize = size;
					break;
				case "HIRC" when slice.Length >= 4:
					hircPayload = slice;
					break;
			}

			at = payloadOffset + (int)size;
		}

		if ( !didxPayload.IsEmpty )
			ParseDidx( didxPayload, dataStart, dataSize, embeddedWems );

		return BuildBankData( stem, entryName, header, stids, embeddedWems, hircPayload );
	}

	/// <summary>Parses every <c>.bnk</c> in <paramref name="cache"/> and resolves all <c>HIRC</c> events to <c>.wem</c> source IDs.</summary>
	public static WwiseBankIndex ParseAll( SoundCache cache )
	{
		var banks = new List<WwiseBankData>();
		var looseWems = new HashSet<uint>();
		var bankNamesById = new Dictionary<uint, string>();
		var embeddedByBank = new Dictionary<string, IReadOnlySet<uint>>( StringComparer.OrdinalIgnoreCase );
		var embeddedBankById = new Dictionary<uint, string>();

		// Global fallback maps for cross-bank references (bank-local objects always take priority).
		var globalSounds = new Dictionary<uint, WwiseSoundObject>();
		var globalMusicTracks = new Dictionary<uint, WwiseMusicTrackObject>();
		var globalContainers = new Dictionary<uint, WwiseContainerObject>();
		var globalActions = new Dictionary<uint, WwiseEventAction>();

		var totalParseErrors = 0;

		foreach ( var entry in cache.Entries )
		{
			if ( entry.Name.EndsWith( ".wem", StringComparison.OrdinalIgnoreCase ) )
			{
				if ( uint.TryParse( Path.GetFileNameWithoutExtension( entry.Name ), out var wemId ) )
					looseWems.Add( wemId );
				continue;
			}

			if ( !entry.Name.EndsWith( ".bnk", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var bank = ParseBank( cache, entry );
			banks.Add( bank );
			totalParseErrors += bank.ParseErrors;

			if ( bank.Header.BankId != 0 )
				bankNamesById.TryAdd( bank.Header.BankId, bank.Name );

			foreach ( var stid in bank.StringIds )
				bankNamesById.TryAdd( stid.BankId, stid.Name );

			var wemSet = new HashSet<uint>( bank.EmbeddedWems.Count );
			foreach ( var wem in bank.EmbeddedWems )
			{
				wemSet.Add( wem.Id );
				embeddedBankById.TryAdd( wem.Id, bank.Name );
			}
			embeddedByBank[bank.Name] = wemSet;

			foreach ( var kv in bank.Sounds )
				globalSounds.TryAdd( kv.Key, kv.Value );
			foreach ( var kv in bank.MusicTracks )
				globalMusicTracks.TryAdd( kv.Key, kv.Value );
			foreach ( var kv in bank.Containers )
				globalContainers.TryAdd( kv.Key, kv.Value );
			foreach ( var kv in bank.Actions )
				globalActions.TryAdd( kv.Key, kv.Value );
		}

		var resolvedEvents = new List<WwiseResolvedEvent>();
		var byIdBuckets = new Dictionary<uint, List<WwiseResolvedEvent>>();
		var totalWemLinks = 0;

		var visited = new HashSet<uint>();
		var collectedWems = new List<uint>();
		var collectedWemSet = new HashSet<uint>();
		var actionTypes = new List<WwiseActionType>();

		foreach ( var bank in banks )
		{
			foreach ( var ev in bank.Events.Values )
			{
				visited.Clear();
				collectedWems.Clear();
				collectedWemSet.Clear();
				actionTypes.Clear();

				foreach ( var actionId in ev.ActionIds )
				{
					if ( !bank.Actions.TryGetValue( actionId, out var action ) && !globalActions.TryGetValue( actionId, out action ) )
						continue;

					if ( !actionTypes.Contains( action.ActionType ) )
						actionTypes.Add( action.ActionType );

					if ( action.ActionType == WwiseActionType.Play && action.ReferenceId != 0 )
						CollectWems( bank, action.ReferenceId, globalSounds, globalMusicTracks, globalContainers, visited, collectedWemSet, collectedWems );
				}

				var resolved = new WwiseResolvedEvent(
					ev.Id,
					bank.Name,
					bank.Header.BankId,
					actionTypes.Count == 0 ? Array.Empty<WwiseActionType>() : actionTypes.ToArray(),
					collectedWems.Count == 0 ? Array.Empty<uint>() : collectedWems.ToArray() );

				resolvedEvents.Add( resolved );
				totalWemLinks += resolved.ResolvedWemIds.Length;

				if ( !byIdBuckets.TryGetValue( ev.Id, out var bucket ) )
				{
					bucket = new List<WwiseResolvedEvent>( 1 );
					byIdBuckets[ev.Id] = bucket;
				}
				bucket.Add( resolved );
			}
		}

		var eventsById = new Dictionary<uint, WwiseResolvedEvent[]>( byIdBuckets.Count );
		foreach ( var kv in byIdBuckets )
			eventsById[kv.Key] = kv.Value.ToArray();

		return new WwiseBankIndex
		{
			Banks = banks,
			BankNamesById = bankNamesById,
			ResolvedEvents = resolvedEvents,
			EventsById = eventsById,
			LooseWemIds = looseWems,
			EmbeddedWemBankById = embeddedBankById,
			EmbeddedWemsByBank = embeddedByBank,
			TotalWemLinks = totalWemLinks,
			TotalParseErrors = totalParseErrors,
		};
	}

	static void CollectWems(
		WwiseBankData bank,
		uint objectId,
		Dictionary<uint, WwiseSoundObject> globalSounds,
		Dictionary<uint, WwiseMusicTrackObject> globalMusicTracks,
		Dictionary<uint, WwiseContainerObject> globalContainers,
		HashSet<uint> visited,
		HashSet<uint> wemSet,
		List<uint> wems )
	{
		if ( !visited.Add( objectId ) )
			return;

		if ( bank.Sounds.TryGetValue( objectId, out var sound ) || globalSounds.TryGetValue( objectId, out sound ) )
		{
			if ( sound.SourceId != 0 && wemSet.Add( sound.SourceId ) )
				wems.Add( sound.SourceId );
			return;
		}

		if ( bank.MusicTracks.TryGetValue( objectId, out var track ) || globalMusicTracks.TryGetValue( objectId, out track ) )
		{
			foreach ( var src in track.Sources )
			{
				if ( src.SourceId != 0 && wemSet.Add( src.SourceId ) )
					wems.Add( src.SourceId );
			}
			return;
		}

		if ( bank.Containers.TryGetValue( objectId, out var container ) || globalContainers.TryGetValue( objectId, out container ) )
		{
			foreach ( var childId in container.ChildIds )
				CollectWems( bank, childId, globalSounds, globalMusicTracks, globalContainers, visited, wemSet, wems );
		}
	}

	static void ParseStid( ReadOnlySpan<byte> payload, List<WwiseStidEntry> stids )
	{
		if ( payload.Length < 8 )
			return;

		// u32 stringType (1), u32 count, followed by count * (u32 bankId, u8 nameLen, ascii[nameLen])
		var count = BinaryPrimitives.ReadUInt32LittleEndian( payload[4..] );
		var pos = 8;

		for ( uint i = 0; i < count && pos + 5 <= payload.Length; i++ )
		{
			var bankId = BinaryPrimitives.ReadUInt32LittleEndian( payload[pos..] );
			var nameLen = payload[pos + 4];
			pos += 5;

			if ( pos + nameLen > payload.Length )
				break;

			var name = Encoding.UTF8.GetString( payload.Slice( pos, nameLen ) );
			pos += nameLen;
			stids.Add( new WwiseStidEntry( bankId, name ) );
		}
	}

	static void ParseDidx( ReadOnlySpan<byte> table, long dataStart, uint dataSize, List<BankWem> wems )
	{
		for ( var i = 0; i + 12 <= table.Length; i += 12 )
		{
			var id = BinaryPrimitives.ReadUInt32LittleEndian( table[i..] );
			var offset = BinaryPrimitives.ReadUInt32LittleEndian( table[(i + 4)..] );
			var size = BinaryPrimitives.ReadUInt32LittleEndian( table[(i + 8)..] );

			if ( dataSize == 0 || (long)offset + size <= dataSize )
				wems.Add( new BankWem( id, (int)(dataStart + offset), (int)size ) );
		}
	}

	static WwiseBankData BuildBankData(
		string stem,
		string entryName,
		WwiseBankHeader header,
		List<WwiseStidEntry> stids,
		List<BankWem> embeddedWems,
		ReadOnlySpan<byte> hircPayload )
	{
		var sounds = new Dictionary<uint, WwiseSoundObject>();
		var actions = new Dictionary<uint, WwiseEventAction>();
		var events = new Dictionary<uint, WwiseEventObject>();
		var containers = new Dictionary<uint, WwiseContainerObject>();
		var musicTracks = new Dictionary<uint, WwiseMusicTrackObject>();
		var musicObjectCount = 0;
		var parseErrors = 0;

		if ( hircPayload.Length >= 4 )
		{
			var count = BinaryPrimitives.ReadUInt32LittleEndian( hircPayload );
			var pos = 4;

			for ( uint i = 0; i < count && pos + 5 <= hircPayload.Length; i++ )
			{
				var type = (WwiseHircObjectType)hircPayload[pos];
				var sectionSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( hircPayload[(pos + 1)..] );
				var sectionEnd = pos + 5 + sectionSize;

				if ( sectionSize < 4 || sectionEnd > hircPayload.Length )
				{
					parseErrors++;
					break;
				}

				var objectId = BinaryPrimitives.ReadUInt32LittleEndian( hircPayload[(pos + 5)..] );
				var payload = hircPayload.Slice( pos + 9, sectionSize - 4 );
				pos = sectionEnd;

				if ( !ParseHircObject( type, objectId, payload, sounds, actions, events, containers, musicTracks, ref musicObjectCount ) )
					parseErrors++;
			}
		}

		return new WwiseBankData
		{
			Name = stem,
			EntryName = entryName,
			Header = header,
			StringIds = stids,
			EmbeddedWems = embeddedWems,
			Sounds = sounds,
			Actions = actions,
			Events = events,
			Containers = containers,
			MusicTracks = musicTracks,
			MusicObjectCount = musicObjectCount,
			ParseErrors = parseErrors,
		};
	}

	static bool ParseHircObject(
		WwiseHircObjectType type,
		uint objectId,
		ReadOnlySpan<byte> payload,
		Dictionary<uint, WwiseSoundObject> sounds,
		Dictionary<uint, WwiseEventAction> actions,
		Dictionary<uint, WwiseEventObject> events,
		Dictionary<uint, WwiseContainerObject> containers,
		Dictionary<uint, WwiseMusicTrackObject> musicTracks,
		ref int musicObjectCount )
	{
		var r = new SpanReader( payload );

		switch ( type )
		{
			case WwiseHircObjectType.Sound:
			{
				if ( !TryReadBankSourceData( ref r, out var src ) )
					return false;
				if ( !TrySkipNodeBaseParams( ref r, out var parentId ) )
					return false;

				sounds[objectId] = new WwiseSoundObject( objectId, src.SourceId, src.StreamType, src.PluginId, parentId );
				return true;
			}

			case WwiseHircObjectType.EventAction:
			{
				if ( r.Remaining < 6 )
					return false;

				var scope = r.ReadU8();
				var actionType = (WwiseActionType)r.ReadU8();
				var referenceId = r.ReadU32();
				actions[objectId] = new WwiseEventAction( objectId, scope, actionType, referenceId );
				return true;
			}

			case WwiseHircObjectType.Event:
			{
				if ( !r.TryReadVarInt( out var actionCount ) || actionCount > 100_000 || (long)actionCount * 4 > r.Remaining )
					return false;

				var ids = new uint[actionCount];
				for ( var i = 0; i < ids.Length; i++ )
					ids[i] = r.ReadU32();

				events[objectId] = new WwiseEventObject( objectId, ids );
				return true;
			}

			case WwiseHircObjectType.RandomSequenceContainer:
			{
				if ( !TrySkipNodeBaseParams( ref r, out var parentId ) )
					return false;
				// RanSeqCntr header: sLoopCount(2), sLoopModMin(2), sLoopModMax(2), fTransitionTime(4),
				// fTransitionTimeModMin(4), fTransitionTimeModMax(4), wAvoidRepeatCount(2), eTransitionMode(1),
				// eRandomMode(1), eMode(1), byBitVector(1) = 24 bytes.
				if ( !r.TrySkip( 24 ) || !TryReadChildren( ref r, out var children ) )
					return false;

				containers[objectId] = new WwiseContainerObject( objectId, type, parentId, children );
				return true;
			}

			case WwiseHircObjectType.SwitchContainer:
			{
				if ( !TrySkipNodeBaseParams( ref r, out var parentId ) )
					return false;
				// SwitchCntr header: eGroupType(1), ulGroupID(4), ulDefaultSwitch(4), bIsContinuousValidation(1) = 10 bytes.
				if ( !r.TrySkip( 10 ) || !TryReadChildren( ref r, out var children ) )
					return false;

				containers[objectId] = new WwiseContainerObject( objectId, type, parentId, children );
				return true;
			}

			case WwiseHircObjectType.ActorMixer:
			case WwiseHircObjectType.LayerContainer:
			{
				if ( !TrySkipNodeBaseParams( ref r, out var parentId ) || !TryReadChildren( ref r, out var children ) )
					return false;

				containers[objectId] = new WwiseContainerObject( objectId, type, parentId, children );
				return true;
			}

			case WwiseHircObjectType.MusicSegment:
			case WwiseHircObjectType.MusicSwitchContainer:
			case WwiseHircObjectType.MusicPlaylistContainer:
			{
				musicObjectCount++;
				// MusicNodeParams starts with u8 uFlags before NodeBaseParams + Children.
				if ( !r.TrySkip( 1 ) || !TrySkipNodeBaseParams( ref r, out var parentId ) || !TryReadChildren( ref r, out var children ) )
					return false;

				containers[objectId] = new WwiseContainerObject( objectId, type, parentId, children );
				return true;
			}

			case WwiseHircObjectType.MusicTrack:
			{
				musicObjectCount++;
				// u8 uFlags, u32 numSources, AkBankSourceData[numSources]
				if ( r.Remaining < 5 )
					return false;

				r.Skip( 1 );
				var numSources = r.ReadU32();
				if ( numSources > 10_000 )
					return false;

				var sources = numSources == 0 ? Array.Empty<WwiseSoundSource>() : new WwiseSoundSource[numSources];
				for ( var i = 0; i < sources.Length; i++ )
				{
					if ( !TryReadBankSourceData( ref r, out sources[i] ) )
						return false;
				}

				musicTracks[objectId] = new WwiseMusicTrackObject( objectId, sources );
				return true;
			}

			default:
				return true;
		}
	}

	static bool TryReadBankSourceData( ref SpanReader r, out WwiseSoundSource source )
	{
		source = default!;
		if ( r.Remaining < 14 )
			return false;

		var pluginId = r.ReadU32();
		var streamType = (WwiseStreamType)r.ReadU8();
		var sourceId = r.ReadU32();
		r.Skip( 4 ); // uInMemoryMediaSize
		r.Skip( 1 ); // uSourceBits

		var pluginType = pluginId & 0x0Fu;
		if ( pluginType is 2u or 5u )
		{
			if ( r.Remaining < 4 )
				return false;
			var paramSize = (int)r.ReadU32();
			if ( paramSize < 0 || !r.TrySkip( paramSize ) )
				return false;
		}

		source = new WwiseSoundSource( sourceId, streamType, pluginId );
		return true;
	}

	/// <summary>Skips a Wwise v150 <c>NodeBaseParams</c> block and returns <c>DirectParentID</c>.</summary>
	static bool TrySkipNodeBaseParams( ref SpanReader r, out uint directParentId )
	{
		directParentId = 0;

		// NodeInitialFxParams (v145+: 6 bytes per FX entry: u8 idx, u32 fxId, u8 bitVector)
		if ( r.Remaining < 2 )
			return false;
		r.Skip( 1 ); // bIsOverrideParentFX
		var numFx = r.ReadU8();
		if ( numFx > 0 )
		{
			if ( !r.TrySkip( 1 + numFx * 6 ) ) // u8 bitsFXBypass + entries
				return false;
		}

		// NodeInitialMetadataParams (v136+: 6 bytes per entry)
		if ( r.Remaining < 2 )
			return false;
		r.Skip( 1 ); // bIsOverrideParentMetadata
		var numMeta = r.ReadU8();
		if ( !r.TrySkip( numMeta * 6 ) )
			return false;

		// OverrideBusId (4) + DirectParentID (4) + byBitVector (1)
		if ( r.Remaining < 9 )
			return false;
		r.Skip( 4 );
		directParentId = r.ReadU32();
		r.Skip( 1 );

		// NodeInitialParams: AkPropBundle (5 bytes/prop) + ranged AkPropBundle (9 bytes/prop)
		if ( r.Remaining < 1 )
			return false;
		var propCount = r.ReadU8();
		if ( !r.TrySkip( propCount * 5 ) )
			return false;

		if ( r.Remaining < 1 )
			return false;
		var rangedPropCount = r.ReadU8();
		if ( !r.TrySkip( rangedPropCount * 9 ) )
			return false;

		// PositioningParams
		if ( r.Remaining < 1 )
			return false;
		var bitsPos = r.ReadU8();
		if ( (bitsPos & 0x01) != 0 && (bitsPos & 0x02) != 0 )
		{
			if ( !r.TrySkip( 1 ) ) // bits3d
				return false;

			var posType = (bitsPos >> 5) & 0x03;
			if ( posType is 1 or 2 )
			{
				if ( r.Remaining < 9 )
					return false;
				r.Skip( 5 ); // ePathMode(1) + transitionTime(4)
				var numVertices = r.ReadU32();
				if ( numVertices > 100_000 || !r.TrySkip( (int)numVertices * 16 ) )
					return false;

				if ( r.Remaining < 4 )
					return false;
				var numPlaylist = r.ReadU32();
				if ( numPlaylist > 100_000 || !r.TrySkip( (int)numPlaylist * 20 ) )
					return false;
			}
		}

		// AuxParams
		if ( r.Remaining < 1 )
			return false;
		var auxBits = r.ReadU8();
		if ( (auxBits & 0x08) != 0 && !r.TrySkip( 16 ) )
			return false;
		if ( !r.TrySkip( 4 ) ) // reflectionsAuxBus
			return false;

		// AdvSettingsParams (6 bytes)
		if ( !r.TrySkip( 6 ) )
			return false;

		// StateChunk (v145+: inline AkState props)
		if ( !r.TryReadVarInt( out var numStateProps ) || numStateProps > 10_000 )
			return false;
		for ( uint i = 0; i < numStateProps; i++ )
		{
			if ( !r.TryReadVarInt( out _ ) || !r.TrySkip( 2 ) )
				return false;
		}

		if ( !r.TryReadVarInt( out var numStateGroups ) || numStateGroups > 10_000 )
			return false;
		for ( uint i = 0; i < numStateGroups; i++ )
		{
			if ( !r.TrySkip( 5 ) || !r.TryReadVarInt( out var numStates ) || numStates > 10_000 )
				return false;
			for ( uint s = 0; s < numStates; s++ )
			{
				if ( r.Remaining < 6 )
					return false;
				r.Skip( 4 ); // stateId
				var statePropCount = r.ReadU16();
				if ( !r.TrySkip( statePropCount * 6 ) )
					return false;
			}
		}

		// InitialRTPC
		if ( r.Remaining < 2 )
			return false;
		var numRtpc = r.ReadU16();
		for ( var i = 0; i < numRtpc; i++ )
		{
			if ( !r.TrySkip( 6 ) || !r.TryReadVarInt( out _ ) || !r.TrySkip( 5 ) || r.Remaining < 2 )
				return false;
			var numPoints = r.ReadU16();
			if ( !r.TrySkip( numPoints * 12 ) )
				return false;
		}

		return true;
	}

	static bool TryReadChildren( ref SpanReader r, out uint[] children )
	{
		children = Array.Empty<uint>();
		if ( r.Remaining < 4 )
			return false;

		var count = r.ReadU32();
		if ( count > 100_000 || (long)count * 4 > r.Remaining )
			return false;

		if ( count == 0 )
			return true;

		children = new uint[count];
		for ( var i = 0; i < children.Length; i++ )
			children[i] = r.ReadU32();

		return true;
	}

	ref struct SpanReader( ReadOnlySpan<byte> data )
	{
		readonly ReadOnlySpan<byte> _data = data;
		int _pos;

		public int Remaining => _data.Length - _pos;

		public byte ReadU8() => _data[_pos++];

		public ushort ReadU16()
		{
			var v = BinaryPrimitives.ReadUInt16LittleEndian( _data[_pos..] );
			_pos += 2;
			return v;
		}

		public uint ReadU32()
		{
			var v = BinaryPrimitives.ReadUInt32LittleEndian( _data[_pos..] );
			_pos += 4;
			return v;
		}

		public void Skip( int count ) => _pos += count;

		public bool TrySkip( int count )
		{
			if ( count < 0 || count > Remaining )
				return false;
			_pos += count;
			return true;
		}

		public bool TryReadVarInt( out uint value )
		{
			value = 0;
			for ( var i = 0; i < 5; i++ )
			{
				if ( Remaining < 1 )
					return false;

				var b = _data[_pos++];
				value = (value << 7) | (uint)(b & 0x7F);
				if ( (b & 0x80) == 0 )
					return true;
			}

			return false;
		}
	}
}
