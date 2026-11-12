using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>A spawn-tree initializer (ISpawnTreeInitializer subclass: attitude, guard area, idle AI, immortality, ...) with its raw properties.</summary>
public sealed record CommunityInitializer( string TypeName, Cr2wStruct Properties );

/// <summary>One actor of a community entry (CSEntitiesEntry): the entity template, its appearances, the tags it gets, and its initializers.</summary>
public sealed record CommunityEntity( string Guid, string? TemplatePath, IReadOnlyList<string> Appearances, IReadOnlyList<string> SpawnTags, string MappinTag, IReadOnlyList<CommunityInitializer> Initializers );

/// <summary>A spawn timetable row (CSStoryPhaseSpawnTimetableEntry): <see cref="Seconds"/> is the game-time of day it starts (-1 when absent), <see cref="Quantity"/> the number of actors (0 when absent).</summary>
public sealed record CommunitySpawnTime( int Seconds, int Quantity, bool Respawn );

/// <summary>A story-phase entry of a community entry (CSStoryPhaseEntry): where and when the entry's actors spawn while the named story phase (tags) is active.</summary>
public sealed class CommunityPhase
{
	public string Guid { get; init; } = "";
	public IReadOnlyList<string> PhaseTags { get; init; } = [];
	public IReadOnlyList<string> SpawnPointTags { get; init; } = [];
	public string TimetableName { get; init; } = "";
	public bool StartInAP { get; init; }
	public bool UseLastAP { get; init; }
	public bool AlwaysSpawned { get; init; }
	public bool HiddenSpawn { get; init; }
	public List<CommunitySpawnTime> SpawnTimetable { get; } = [];
	public List<CommunityInitializer> Initializers { get; } = [];
	public Cr2wStruct Properties { get; init; } = new( [] );
}

/// <summary>A community table row (CSTableEntry): a group of actors and the story phases that spawn it.</summary>
public sealed class CommunityEntry
{
	public string Guid { get; init; } = "";
	public string EntryId { get; init; } = "";
	public string Comment { get; init; } = "";
	public List<CommunityEntity> Entities { get; } = [];
	public List<CommunityPhase> Phases { get; } = [];
}

/// <summary>An action category of a timetable (name, weight, action-point tags).</summary>
public sealed record CommunityActionCategory( string Name, float Weight, IReadOnlyList<string> ApTags );

/// <summary>One timetable slot: the time of day (seconds, -1 when none), the action layer and the categories NPCs choose from.</summary>
public sealed record CommunityTimetableSlot( int Seconds, string Layer, IReadOnlyList<CommunityActionCategory> Categories );

/// <summary>A named timetable (CSStoryPhaseTimetableEntry).</summary>
public sealed record CommunityTimetable( string Name, IReadOnlyList<CommunityTimetableSlot> Slots );

/// <summary>
/// A decoded .w2comm (CCommunity, chunk 0 of a file that also holds the spawn-tree initializers and AI parameter chunks). Verified over all 2,514 files, see docs\QUESTS.md.
/// </summary>
public sealed class W2Community
{
	public List<CommunityEntry> Entries { get; } = [];
	public List<CommunityTimetable> Timetables { get; } = [];
	public List<string> Problems { get; } = [];

	public static W2Community Parse( byte[] data ) => Parse( Cr2wFile.Parse( data ) );

	public static W2Community Parse( Cr2wFile f )
	{
		if ( f.Chunks.Count == 0 || f.Chunks[0].TypeName != "CCommunity" )
			throw new InvalidDataException( "chunk 0 is not a CCommunity" );

		var n = f.Chunks.Count;
		var trees = new Cr2wStruct[n];
		for ( var i = 0; i < n; i++ )
		{
			trees[i] = Cr2wReader.ReadChunk( f, f.Chunks[i], out var end );
			if ( end != f.Chunks[i].DataOffset + f.Chunks[i].DataSize )
				throw new InvalidDataException( $"chunk {i} {f.Chunks[i].TypeName}: unread bytes" );
		}

		var c = new W2Community();

		List<CommunityInitializer> Initializers( Cr2wStruct owner )
		{
			var list = new List<CommunityInitializer>();
			var holder = owner.Ptr( "initializers" );
			if ( holder < 0 ) return list;
			if ( holder >= n || f.Chunks[holder].TypeName != "CCommunityInitializers" ) { c.Problems.Add( $"initializers pointer {holder} is not a CCommunityInitializers" ); return list; }
			foreach ( var i in trees[holder].Ptrs( "initializers" ) )
			{
				if ( i >= n ) { c.Problems.Add( $"initializer {i} out of range" ); continue; }
				list.Add( new CommunityInitializer( f.Chunks[i].TypeName, trees[i] ) );
			}
			return list;
		}

		foreach ( var row in trees[0].Get<Cr2wArray>( "communityTable" )?.Items.OfType<Cr2wStruct>() ?? [] )
		{
			var entry = new CommunityEntry { Guid = row.Guid(), EntryId = row.Str( "entryID" ), Comment = row.Str( "comment" ) };
			foreach ( var e in row.Get<Cr2wArray>( "entities" )?.Items.OfType<Cr2wStruct>() ?? [] )
				entry.Entities.Add( new CommunityEntity( e.Guid(), e.Soft( "entityTemplate" ), e.Texts( "appearances" ), e.Texts( "entitySpawnTags" ), e.Str( "mappinTag" ), Initializers( e ) ) );
			foreach ( var p in row.Get<Cr2wArray>( "storyPhases" )?.Items.OfType<Cr2wStruct>() ?? [] )
			{
				var phase = new CommunityPhase
				{
					Guid = p.Guid(),
					PhaseTags = p.Get<Cr2wStruct>( "storyPhaseName" )?.Texts( "tags" ) ?? [],
					SpawnPointTags = p.Texts( "spawnPointTags" ),
					TimetableName = p.Str( "timetableName" ),
					StartInAP = p.Flag( "startInAP" ),
					UseLastAP = p.Flag( "useLastAP" ),
					AlwaysSpawned = p.Flag( "alwaysSpawned" ),
					HiddenSpawn = p.Flag( "isHiddenSpawn" ),
					Properties = p,
				};
				foreach ( var t in p.Get<Cr2wArray>( "spawnTimetable" )?.Items.OfType<Cr2wStruct>() ?? [] )
					phase.SpawnTimetable.Add( new CommunitySpawnTime( t.Has( "time" ) ? t.GameSeconds( "time" ) : -1, (int)t.Int( "quantity" ), t.Flag( "respawn" ) ) );
				phase.Initializers.AddRange( Initializers( p ) );
				entry.Phases.Add( phase );
			}
			c.Entries.Add( entry );
		}

		foreach ( var tt in trees[0].Get<Cr2wArray>( "storyPhaseTimetable" )?.Items.OfType<Cr2wStruct>() ?? [] )
		{
			var slots = new List<CommunityTimetableSlot>();
			foreach ( var cat in tt.Get<Cr2wArray>( "actionCategies" )?.Items.OfType<Cr2wStruct>() ?? [] )
			{
				var seconds = cat.Has( "time" ) ? cat.GameSeconds( "time" ) : -1;
				foreach ( var action in cat.Get<Cr2wArray>( "actions" )?.Items.OfType<Cr2wStruct>() ?? [] )
				{
					var layer = action.Get<Cr2wStruct>( "layerName" )?.Str( "layerName" ) ?? "";
					var cats = new List<CommunityActionCategory>();
					foreach ( var ac in action.Get<Cr2wArray>( "actionCategories" )?.Items.OfType<Cr2wStruct>() ?? [] )
						cats.Add( new CommunityActionCategory( ac.Str( "name" ), ac.Has( "weight" ) ? ac.Real( "weight" ) : 1f, ac.Texts( "apTags" ) ) );
					slots.Add( new CommunityTimetableSlot( seconds, layer, cats ) );
				}
			}
			c.Timetables.Add( new CommunityTimetable( tt.Str( "name" ), slots ) );
		}

		return c;
	}
}
