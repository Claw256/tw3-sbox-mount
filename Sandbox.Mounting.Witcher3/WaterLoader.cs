using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Per-world water geometry metadata as lazily generated JSON text resources:
/// <c>mount://witcher3/data/water/&lt;world&gt;.json</c> (via <see cref="WaterExport"/>) plus <c>data/water/index.json</c>.
/// </summary>
static class WaterData
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	public static void Register( MountContext context, BundleIndex index )
	{
		var worlds = new List<(string Name, string Path, string Source)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files )
		{
			if ( !path.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var name = WorldKey( path );
			if ( !seen.Add( name ) )
				continue;

			var worldEntry = entry;
			var worldName = name;
			context.Add( ResourceType.Text, $"data/water/{worldName}.json", new DataJsonLoader( () => Build( index, worldEntry, worldName ) ) { Flags = ResourceFlags.DeveloperOnly } );
			worlds.Add( (worldName, $"data/water/{worldName}.json", path) );
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/water/index.json", new DataJsonLoader( () => DataSerializers.Json( new { worlds = worlds.Select( w => new { name = w.Name, path = w.Path, source = w.Source } ).ToList() } ) ) { Flags = ResourceFlags.DeveloperOnly } );
		Log.Info( $"Registered water data for {worlds.Count} worlds (decoded on first load)" );
	}

	static string Build( BundleIndex index, BundleEntry w2wEntry, string name )
	{
		try
		{
			var doc = WaterExport.Build( name, w2wEntry.Bundle.Read( w2wEntry ), p => index.TryGet( p, out var f ) ? f.Bundle.Read( f ) : null );
			var json = WaterExport.ToJson( doc );
			Log.Info( $"Water {name}: enabled={doc.Enabled}, globalTiles={doc.GlobalTiles.Length}, localShapes={doc.LocalShapes.Length}, {json.Length / 1024} KB" );
			return json;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Water {name} failed, serving empty water doc: {ex.Message}" );
			return "{\"version\":1,\"world\":\"\",\"enabled\":false,\"globalLevel\":0,\"globalTiles\":[],\"localShapes\":[]}";
		}
	}

	static string WorldKey( string path )
	{
		var parts = path.Replace( '\\', '/' ).Split( '/', StringSplitOptions.RemoveEmptyEntries );
		return parts.Length >= 2 ? parts[^2] : System.IO.Path.GetFileNameWithoutExtension( path );
	}
}
