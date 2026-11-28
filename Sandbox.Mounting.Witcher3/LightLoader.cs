using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Placed light sources per world as lazily generated JSON text: <c>mount://witcher3/data/lights/&lt;world&gt;.json</c> (the records of <see cref="LightExport"/>, schema in docs\LIGHTS.md) and
/// <c>data/lights/index.json</c> listing the worlds. The world key is the .w2w's folder name, as for <see cref="EnvData"/> and <see cref="NpcData"/>. Registration reads only the bundle table of contents;
/// a world is decoded on its first load (its layers and the templates they place) and the engine keeps the text. A world that fails to decode serves an empty array and one warning.
/// </summary>
static class LightData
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
			context.Add( ResourceType.Text, $"data/lights/{name}.json", new DataJsonLoader( () => Build( index, worldPath, prefix, world ) ) { Flags = ResourceFlags.DeveloperOnly } );
			worlds.Add( (name, $"data/lights/{name}.json", worldPath) );
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/lights/index.json", new DataJsonLoader( () => DataSerializers.Json( new { worlds = worlds.Select( w => new { name = w.Name, path = w.Path, source = w.Source } ).ToList() } ) ) );
		Logger.Info( $"Registered placed lights for {worlds.Count} worlds (decoded on first load)" );
	}

	static string Build( BundleIndex index, string worldPath, string prefix, string world )
	{
		try
		{
			var stats = new LightStats();
			var records = LightExport.Build( index, worldPath, prefix, stats );
			Logger.Info( $"Placed lights {world}: {records.Count} records from {stats.Layers} layers ({stats.LayerFailures} layers failed)" );
			return LightExport.ToJson( records, false );
		}
		catch ( Exception e )
		{
			Logger.Warning( $"Placed lights {world} failed, serving no records: {e.Message}" );
			return "[]";
		}
	}

	static readonly Sandbox.Diagnostics.Logger Logger = new( "witcher3" );
}
