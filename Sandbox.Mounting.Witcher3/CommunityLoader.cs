using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// World community spawn tables and NPC schedules as lazily generated JSON text: <c>mount://witcher3/data/communities/&lt;world&gt;.json</c>,
/// <c>mount://witcher3/data/communities/all.json</c>, and <c>data/communities/index.json</c> listing the worlds.
/// Registration reads only the bundle table of contents; each world is decoded on its first load and the engine keeps the text.
/// </summary>
static class CommunityLoader
{
	static readonly Sandbox.Diagnostics.Logger Logger = new( "witcher3" );
	static readonly object RegistryLock = new();
	static BundleIndex? _index;
	static readonly Dictionary<string, (string WorldPath, string Prefix)> Worlds = new( StringComparer.OrdinalIgnoreCase );

	public static void Register( MountContext context, BundleIndex index )
	{
		var worlds = new List<(string Name, string Path, string Source)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		lock ( RegistryLock )
		{
			_index = index;
			Worlds.Clear();

			foreach ( var (path, _) in index.Files )
			{
				if ( !path.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ) continue;
				var parts = path.Replace( '\\', '/' ).Split( '/', StringSplitOptions.RemoveEmptyEntries );
				if ( parts.Length < 2 ) continue;
				var name = parts[^2];
				if ( !seen.Add( name ) ) continue;

				var worldPath = BundleIndex.NormalizePath( path );
				var prefix = string.Join( '/', parts[..^1] ) + "/";
				var world = name;
				Worlds[world] = (worldPath, prefix);

				context.Add( ResourceType.Text, $"data/communities/{name}.json", new DataJsonLoader( () => BuildWorld( index, worldPath, prefix, world ) ) { Flags = ResourceFlags.DeveloperOnly } );
				worlds.Add( (name, $"data/communities/{name}.json", worldPath) );
			}
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/communities/all.json", new DataJsonLoader( () => BuildAll( index ) ) { Flags = ResourceFlags.DeveloperOnly } );
		context.Add( ResourceType.Text, "data/communities/index.json", new DataJsonLoader( () => DataSerializers.Json( new
		{
			all = "data/communities/all.json",
			worlds = worlds.Select( w => new { name = w.Name, path = w.Path, source = w.Source } ).ToList(),
		} ) ) );

		Logger.Info( $"Registered communities for {worlds.Count} worlds + all (decoded on first load)" );
	}

	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			_index = null;
			Worlds.Clear();
		}
	}

	/// <summary>Console command that loads community tables for <c>prolog_village</c> (or the specified world, or <c>all</c>) and logs file, spawnset, and timetable entry counts.</summary>
	[ConCmd( "witcher3_communities_test", Help = "Load community tables for a world (default: prolog_village, or 'all') and log .w2comm, spawnset, and timetable entry counts." )]
	public static void CommunitiesTestCommand( string? worldArg = null )
	{
		var world = string.IsNullOrWhiteSpace( worldArg ) ? "prolog_village" : worldArg.Trim();

		BundleIndex? index;
		(string WorldPath, string Prefix) info = ("", "");
		var isAll = world.Equals( "all", StringComparison.OrdinalIgnoreCase );

		lock ( RegistryLock )
		{
			index = _index;
			if ( index is null || (!isAll && !Worlds.TryGetValue( world, out info )) )
			{
				Logger.Warning( $"[witcher3_communities_test] World '{world}' is not registered (mount active: {index is not null})." );
				return;
			}
		}

		try
		{
			var stats = new CommunityStats();
			var records = isAll
				? CommunityExport.BuildAll( index, stats )
				: CommunityExport.BuildForWorld( index, info.WorldPath, info.Prefix, stats );
			Logger.Info( $"[witcher3_communities_test] {world}: files={records.Count} (.w2comm), spawnsets={stats.Spawnsets}, phases={stats.Phases}, timetableEntries={stats.TimetableEntries} ({stats.CommunityFailures} failed)" );
		}
		catch ( Exception e )
		{
			Logger.Warning( $"[witcher3_communities_test] {world} failed: {e.Message}" );
		}
	}

	static string BuildWorld( BundleIndex index, string worldPath, string prefix, string world )
	{
		try
		{
			var stats = new CommunityStats();
			var records = CommunityExport.BuildForWorld( index, worldPath, prefix, stats );
			Logger.Info( $"Communities {world}: {records.Count} files, {stats.Spawnsets} spawnsets, {stats.TimetableEntries} timetable entries ({stats.CommunityFailures} failed)" );
			return CommunityExport.ToJson( records, false );
		}
		catch ( Exception e )
		{
			Logger.Warning( $"Communities {world} failed, serving no records: {e.Message}" );
			return "[]";
		}
	}

	static string BuildAll( BundleIndex index )
	{
		try
		{
			var stats = new CommunityStats();
			var records = CommunityExport.BuildAll( index, stats );
			Logger.Info( $"Communities all: {records.Count} files, {stats.Spawnsets} spawnsets, {stats.TimetableEntries} timetable entries ({stats.CommunityFailures} failed)" );
			return CommunityExport.ToJson( records, false );
		}
		catch ( Exception e )
		{
			Logger.Warning( $"Communities all failed, serving no records: {e.Message}" );
			return "[]";
		}
	}
}
