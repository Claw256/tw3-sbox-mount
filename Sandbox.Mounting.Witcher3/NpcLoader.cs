using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// NPC spawn candidates per world as lazily generated JSON text: <c>mount://witcher3/data/npcs/&lt;world&gt;.json</c> (the census of <see cref="NpcExport"/>, schema in docs\NPCS.md) and
/// <c>data/npcs/index.json</c> listing the worlds. The world key is the .w2w's folder name, as for <see cref="EnvData"/>. Registration reads only the bundle table of contents;
/// a world is decoded on its first load (seconds) and the engine keeps the text. A world that fails to decode serves an empty array and one warning.
/// </summary>
static class NpcData
{
	public static void Register( MountContext context, BundleIndex index )
	{
		var worlds = new List<(string Name, string Path, string Source)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, _) in index.Files )
		{
			if ( !path.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ) continue;
			var parts = path.Replace( '\\', '/' ).Split( '/', StringSplitOptions.RemoveEmptyEntries );
			if ( parts.Length < 2 ) continue;
			var name = parts[^2];
			if ( !seen.Add( name ) ) continue;

			// Layers are listed under the .w2w's own folder (levels/<world>/...).
			var worldPath = BundleIndex.NormalizePath( path );
			var prefix = string.Join( '/', parts[..^1] ) + "/";
			var world = name;
			context.Add( ResourceType.Text, $"data/npcs/{name}.json", new DataJsonLoader( () => Build( index, worldPath, prefix, world ) ) { Flags = ResourceFlags.DeveloperOnly } );
			worlds.Add( (name, $"data/npcs/{name}.json", worldPath) );
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/npcs/index.json", new DataJsonLoader( () => DataSerializers.Json( new { worlds = worlds.Select( w => new { name = w.Name, path = w.Path, source = w.Source } ).ToList() } ) ) );
		Logger.Info( $"Registered NPC spawn candidates for {worlds.Count} worlds (decoded on first load)" );
	}

	static string Build( BundleIndex index, string worldPath, string prefix, string world )
	{
		try
		{
			var records = NpcExport.Build( index, worldPath, prefix, TextWriter.Null );
			Logger.Info( $"NPC spawn candidates {world}: {records.Count} records" );
			return NpcExport.ToJson( records, false );
		}
		catch ( Exception e )
		{
			Logger.Warning( $"NPC spawn candidates {world} failed, serving no records: {e.Message}" );
			return "[]";
		}
	}

	static readonly Sandbox.Diagnostics.Logger Logger = new( "witcher3" );
}
