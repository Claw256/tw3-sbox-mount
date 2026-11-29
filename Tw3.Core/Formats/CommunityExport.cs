using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>One spawn-time entry within a story phase (<see cref="CommunitySpawnTime"/>), with game-time in both seconds and hours.</summary>
public sealed record CommunitySpawnTimeRecord( int Seconds, float? Hour, int Quantity, bool Respawn );

/// <summary>One action category within a timetable slot (<see cref="CommunityActionCategory"/>).</summary>
public sealed record CommunityActionCategoryRecord( string Name, float Weight, IReadOnlyList<string> ApTags );

/// <summary>One timetable hour slot (<see cref="CommunityTimetableSlot"/>) attached to a spawnset or community.</summary>
public sealed record CommunityTimetableEntryRecord(
	string TimetableName,
	int Seconds,
	float? Hour,
	string Layer,
	IReadOnlyList<CommunityActionCategoryRecord> Categories );

/// <summary>One story phase of a spawnset (<see cref="CommunityPhase"/>).</summary>
public sealed record CommunityPhaseRecord(
	IReadOnlyList<string> PhaseTags,
	IReadOnlyList<string> SpawnPointTags,
	string? TimetableName,
	bool StartInAP,
	bool UseLastAP,
	bool AlwaysSpawned,
	bool HiddenSpawn,
	IReadOnlyList<CommunitySpawnTimeRecord> SpawnTimetable );

/// <summary>One actor spawnset of a <c>.w2comm</c> community table.</summary>
public sealed record CommunitySpawnsetRecord(
	string Name,
	string? Comment,
	string? Template,
	IReadOnlyList<string> Appearances,
	IReadOnlyList<string> Tags,
	string? MappinTag,
	IReadOnlyList<string> SpawnpointTags,
	IReadOnlyList<CommunityPhaseRecord> Phases,
	IReadOnlyList<CommunityTimetableEntryRecord> Timetable );

/// <summary>One decoded <c>.w2comm</c> file exported as JSON.</summary>
public sealed record CommunityFileRecord(
	string Path,
	IReadOnlyList<CommunitySpawnsetRecord> Spawnsets,
	IReadOnlyList<CommunityTimetableEntryRecord> Timetables );

/// <summary>Counts and diagnostics for one <see cref="CommunityExport"/> build.</summary>
public sealed class CommunityStats
{
	public int CommunityFiles;
	public int CommunityFailures;
	public int Spawnsets;
	public int Phases;
	public int TimetableEntries;
	public List<string> FailureMessages { get; } = [];
}

/// <summary>
/// Exports <c>.w2comm</c> community spawn tables and NPC schedules via <see cref="W2Community"/>.
/// Supports both per-world filtering (matching <c>levels/&lt;world&gt;/...</c> or referencing the world's spawnpoint / action-point tags or layer names)
/// and full-install export (<c>all</c>). No engine dependency; used by <c>mount://witcher3/data/communities/&lt;world&gt;.json</c>.
/// </summary>
public static class CommunityExport
{
	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	static readonly JsonSerializerOptions IndentedJsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		WriteIndented = true,
	};

	static readonly HashSet<string> PointComponentTypes = new( StringComparer.Ordinal )
	{
		"CSpawnPointComponent",
		"CWayPointComponent",
		"CWanderPointComponent",
		"CActionPointComponent",
	};

	/// <summary>
	/// Exports all <c>.w2comm</c> files belonging to one world: those under <paramref name="prefix"/> (<c>levels/&lt;world&gt;/</c>)
	/// plus any <c>.w2comm</c> referencing a spawnpoint tag, action-point tag, or layer name present in the world's layers.
	/// </summary>
	public static List<CommunityFileRecord> BuildForWorld( BundleIndex index, string worldPath, string prefix, CommunityStats stats )
	{
		var (worldTags, worldLayers) = CollectWorldIndex( index, worldPath, prefix );
		var records = new List<CommunityFileRecord>();

		foreach ( var (path, entry) in EnumerateCommunityFiles( index ) )
		{
			W2Community comm;
			try
			{
				comm = W2Community.Parse( entry.Bundle.Read( entry ) );
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
			{
				stats.CommunityFailures++;
				if ( stats.FailureMessages.Count < 20 )
					stats.FailureMessages.Add( $"{path}: {ex.Message}" );
				continue;
			}

			if ( !MatchesWorld( path, prefix, comm, worldTags, worldLayers ) )
				continue;

			records.Add( Convert( path, comm, stats ) );
		}

		return records;
	}

	/// <summary>Exports every <c>.w2comm</c> file in the bundle index.</summary>
	public static List<CommunityFileRecord> BuildAll( BundleIndex index, CommunityStats stats )
	{
		var records = new List<CommunityFileRecord>();
		foreach ( var (path, entry) in EnumerateCommunityFiles( index ) )
		{
			try
			{
				var comm = W2Community.Parse( entry.Bundle.Read( entry ) );
				records.Add( Convert( path, comm, stats ) );
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
			{
				stats.CommunityFailures++;
				if ( stats.FailureMessages.Count < 20 )
					stats.FailureMessages.Add( $"{path}: {ex.Message}" );
			}
		}

		return records;
	}

	/// <summary>Serializes community records to camelCase JSON.</summary>
	public static string ToJson( IReadOnlyList<CommunityFileRecord> records, bool indented = false )
		=> JsonSerializer.Serialize( records, indented ? IndentedJsonOptions : JsonOptions );

	static IEnumerable<(string Path, BundleEntry Entry)> EnumerateCommunityFiles( BundleIndex index )
		=> index.Files
			.Where( kv => kv.Key.EndsWith( ".w2comm", StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( kv => kv.Key, StringComparer.OrdinalIgnoreCase )
			.Select( kv => (kv.Key, kv.Value) );

	static (HashSet<string> Tags, HashSet<string> Layers) CollectWorldIndex( BundleIndex index, string worldPath, string prefix )
	{
		var world = W2World.Parse( index.Read( worldPath ) );
		var worldTags = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var worldLayers = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var seenLayers = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		foreach ( var (_, info) in world.AllLayers() )
		{
			var p = BundleIndex.NormalizePath( info.DepotPath );
			if ( !p.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) || !index.TryGet( p, out _ ) || !seenLayers.Add( p ) )
				continue;

			if ( !string.IsNullOrEmpty( info.ShortName ) )
				worldLayers.Add( info.ShortName );
			var rel = p[prefix.Length..];
			worldLayers.Add( rel );
			if ( rel.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) )
				worldLayers.Add( rel[..^4] );

			try
			{
				var bytes = index.Read( p );
				var layer = W2Layer.Parse( bytes );
				var file = Cr2wFile.Parse( bytes );

				foreach ( var e in layer.Entities )
				{
					foreach ( var t in e.Tags )
						if ( !string.IsNullOrEmpty( t ) )
							worldTags.Add( t );
				}

				for ( var i = 0; i < file.Chunks.Count; i++ )
				{
					var c = file.Chunks[i];
					if ( !PointComponentTypes.Contains( c.TypeName ) )
						continue;

					var s = TryRead( file, i );
					if ( s?.Get<Cr2wArray>( "tags" ) is not { Items.Count: > 0 } arr )
						continue;

					foreach ( var item in arr.Items.OfType<Cr2wScalar>() )
						if ( !string.IsNullOrEmpty( item.Text ) )
							worldTags.Add( item.Text );
				}
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
			{
			}
		}

		return (worldTags, worldLayers);
	}

	static bool MatchesWorld( string commPath, string prefix, W2Community comm, HashSet<string> worldTags, HashSet<string> worldLayers )
	{
		if ( commPath.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) )
			return true;

		foreach ( var entry in comm.Entries )
		{
			foreach ( var phase in entry.Phases )
			{
				foreach ( var tag in phase.SpawnPointTags )
					if ( !string.IsNullOrEmpty( tag ) && worldTags.Contains( tag ) )
						return true;
			}
		}

		foreach ( var tt in comm.Timetables )
		{
			foreach ( var slot in tt.Slots )
			{
				if ( !string.IsNullOrEmpty( slot.Layer ) )
				{
					var normLayer = slot.Layer.Replace( '\\', '/' ).Trim( '/' );
					if ( worldLayers.Contains( normLayer ) )
						return true;
				}

				foreach ( var cat in slot.Categories )
					foreach ( var tag in cat.ApTags )
						if ( !string.IsNullOrEmpty( tag ) && worldTags.Contains( tag ) )
							return true;
			}
		}

		return false;
	}

	static CommunityFileRecord Convert( string path, W2Community comm, CommunityStats stats )
	{
		stats.CommunityFiles++;

		var allTimetables = new List<CommunityTimetableEntryRecord>();
		var timetablesByName = new Dictionary<string, List<CommunityTimetableEntryRecord>>( StringComparer.OrdinalIgnoreCase );

		foreach ( var tt in comm.Timetables )
		{
			var list = new List<CommunityTimetableEntryRecord>( tt.Slots.Count );
			foreach ( var slot in tt.Slots )
			{
				var cats = slot.Categories
					.Select( c => new CommunityActionCategoryRecord( c.Name, MathF.Round( c.Weight, 3 ), c.ApTags ) )
					.ToList();
				var rec = new CommunityTimetableEntryRecord( tt.Name, slot.Seconds, ToHour( slot.Seconds ), slot.Layer, cats );
				list.Add( rec );
				allTimetables.Add( rec );
				stats.TimetableEntries++;
			}

			if ( !string.IsNullOrEmpty( tt.Name ) )
				timetablesByName[tt.Name] = list;
		}

		var spawnsets = new List<CommunitySpawnsetRecord>();
		foreach ( var entry in comm.Entries )
		{
			var phases = new List<CommunityPhaseRecord>( entry.Phases.Count );
			var spawnpointTagSet = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var spawnpointTags = new List<string>();
			var referencedTimetable = new List<CommunityTimetableEntryRecord>();
			var seenTimetableNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

			foreach ( var p in entry.Phases )
			{
				stats.Phases++;
				foreach ( var spTag in p.SpawnPointTags )
					if ( !string.IsNullOrEmpty( spTag ) && spawnpointTagSet.Add( spTag ) )
						spawnpointTags.Add( spTag );

				var spawnTimes = p.SpawnTimetable
					.Select( st => new CommunitySpawnTimeRecord( st.Seconds, ToHour( st.Seconds ), st.Quantity, st.Respawn ) )
					.ToList();

				phases.Add( new CommunityPhaseRecord(
					p.PhaseTags,
					p.SpawnPointTags,
					NullIfEmpty( p.TimetableName ),
					p.StartInAP,
					p.UseLastAP,
					p.AlwaysSpawned,
					p.HiddenSpawn,
					spawnTimes ) );

				if ( !string.IsNullOrEmpty( p.TimetableName )
					&& seenTimetableNames.Add( p.TimetableName )
					&& timetablesByName.TryGetValue( p.TimetableName, out var slots ) )
				{
					referencedTimetable.AddRange( slots );
				}
			}

			if ( entry.Entities.Count == 0 )
			{
				var name = FirstNonEmpty( entry.EntryId, entry.Comment, entry.Guid );
				var comment = !string.IsNullOrEmpty( entry.Comment ) && !entry.Comment.Equals( name, StringComparison.Ordinal ) ? entry.Comment : null;
				spawnsets.Add( new CommunitySpawnsetRecord( name, comment, null, [], [], null, spawnpointTags, phases, referencedTimetable ) );
				stats.Spawnsets++;
				continue;
			}

			foreach ( var ent in entry.Entities )
			{
				var name = FirstNonEmpty( entry.EntryId, entry.Comment, ent.Guid, entry.Guid );
				var comment = !string.IsNullOrEmpty( entry.Comment ) && !entry.Comment.Equals( name, StringComparison.Ordinal ) ? entry.Comment : null;
				var template = ent.TemplatePath is { Length: > 0 } tp ? BundleIndex.NormalizePath( tp ) : null;
				spawnsets.Add( new CommunitySpawnsetRecord(
					name,
					comment,
					template,
					ent.Appearances,
					ent.SpawnTags,
					NullIfEmpty( ent.MappinTag ),
					spawnpointTags,
					phases,
					referencedTimetable ) );
				stats.Spawnsets++;
			}
		}

		return new CommunityFileRecord( path, spawnsets, allTimetables );
	}

	static float? ToHour( int seconds ) => seconds >= 0 ? MathF.Round( seconds / 3600f, 2 ) : null;

	static string? NullIfEmpty( string? s ) => string.IsNullOrEmpty( s ) ? null : s;

	static string FirstNonEmpty( params string?[] values )
	{
		foreach ( var v in values )
			if ( !string.IsNullOrEmpty( v ) )
				return v;
		return "";
	}

	static Cr2wStruct? TryRead( Cr2wFile file, int chunkIndex )
	{
		try { return Cr2wReader.ReadChunk( file, file.Chunks[chunkIndex], out _ ); }
		catch ( InvalidDataException ) { return null; }
	}
}
