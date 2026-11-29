using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Interactive world entities per world as lazily generated JSON text: <c>mount://witcher3/data/interactables/&lt;world&gt;.json</c>
/// (the records of <see cref="InteractablesExport"/>) and <c>data/interactables/index.json</c> listing the worlds.
/// Registration reads only the bundle table of contents; a world is decoded on its first load and the engine keeps the text.
/// </summary>
static class InteractablesLoader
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

				context.Add( ResourceType.Text, $"data/interactables/{name}.json", new DataJsonLoader( () => Build( index, worldPath, prefix, world ) ) { Flags = ResourceFlags.DeveloperOnly } );
				worlds.Add( (name, $"data/interactables/{name}.json", worldPath) );
			}
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/interactables/index.json", new DataJsonLoader( () => DataSerializers.Json( new { worlds = worlds.Select( w => new { name = w.Name, path = w.Path, source = w.Source } ).ToList() } ) ) );
		Logger.Info( $"Registered interactables for {worlds.Count} worlds (decoded on first load)" );
	}

	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			_index = null;
			Worlds.Clear();
		}
	}

	/// <summary>Console command that loads interactables for <c>prolog_village</c> (or the specified world) and logs category breakdown and total count.</summary>
	[ConCmd( "witcher3_interactables_test", Help = "Load interactable entities for a world (default: prolog_village) and log category breakdown and total count." )]
	public static void InteractablesTestCommand( string? worldArg = null )
	{
		var world = string.IsNullOrWhiteSpace( worldArg ) ? "prolog_village" : worldArg.Trim();

		BundleIndex? index;
		(string WorldPath, string Prefix) info;
		lock ( RegistryLock )
		{
			index = _index;
			if ( index is null || !Worlds.TryGetValue( world, out info ) )
			{
				Logger.Warning( $"[witcher3_interactables_test] World '{world}' is not registered (mount active: {index is not null})." );
				return;
			}
		}

		try
		{
			var stats = new InteractablesStats();
			var records = InteractablesExport.Build( index, info.WorldPath, info.Prefix, stats );
			var breakdown = string.Join( ", ", stats.ByCategory.OrderByDescending( kv => kv.Value ).Select( kv => $"{kv.Key}={kv.Value}" ) );
			Logger.Info( $"[witcher3_interactables_test] {world}: total={records.Count} across {stats.Layers} layers ({stats.LayerFailures} failed) | {breakdown}" );
		}
		catch ( Exception e )
		{
			Logger.Warning( $"[witcher3_interactables_test] {world} failed: {e.Message}" );
		}
	}

	static string Build( BundleIndex index, string worldPath, string prefix, string world )
	{
		try
		{
			var stats = new InteractablesStats();
			var records = InteractablesExport.Build( index, worldPath, prefix, stats );
			Logger.Info( $"Interactables {world}: {records.Count} records from {stats.Layers} layers ({stats.LayerFailures} layers failed)" );
			return InteractablesExport.ToJson( records, false );
		}
		catch ( Exception e )
		{
			Logger.Warning( $"Interactables {world} failed, serving no records: {e.Message}" );
			return "[]";
		}
	}
}
