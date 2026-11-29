using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Per-world grass instances from <c>.flyr</c> cells as lazily generated JSON text resources:
/// <c>mount://witcher3/data/grass/&lt;world&gt;.json</c> (via <see cref="GrassExport"/>) plus <c>data/grass/index.json</c>.
/// Matches the <see cref="FoliageExport"/> schema so instanced renderers consume it directly.
/// </summary>
static class GrassData
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	public static void Register( MountContext context, BundleIndex index )
	{
		var folders = FoliageExport.WorldFolders( index );
		var owners = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in index.Files.Keys )
			if ( path.EndsWith( ".flyr", StringComparison.OrdinalIgnoreCase ) && FoliagePaths.OwnerWorld( path, folders ) is { } owner )
				owners.Add( owner );

		var worlds = new List<(string Name, string Path, string Source)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var folder in owners.OrderBy( f => f, StringComparer.Ordinal ) )
		{
			var name = FoliageExport.WorldKey( folder );
			if ( !seen.Add( name ) )
				continue;

			var world = folder;
			context.Add( ResourceType.Text, $"data/grass/{name}.json", new DataJsonLoader( () => Build( index, world, name ) ) { Flags = ResourceFlags.DeveloperOnly } );
			worlds.Add( (name, $"data/grass/{name}.json", folder) );
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/grass/index.json", new DataJsonLoader( () => GrassExport.IndexJson( worlds ) ) { Flags = ResourceFlags.DeveloperOnly } );
		Log.Info( $"Registered grass instance data for {worlds.Count} worlds (decoded on first load)" );
	}

	static string Build( BundleIndex index, string folder, string name )
	{
		try
		{
			var options = new FoliageExportOptions
			{
				FlipYaw = Witcher3Mount.Switch( "foliageyawflip" ),
				Cards = Witcher3Mount.Switch( "nosrtcards" ) ? SrtCardMode.Collapsed : Witcher3Mount.Switch( "srtcrosscards" ) ? SrtCardMode.Cross : SrtCardMode.Plane,
				MaxLods = Witcher3Mount.Switch( "onelod" ) ? 1 : null,
				NoCollision = true,
				Convert = v =>
				{
					var e = MeshLoader.Convert( v );
					return new System.Numerics.Vector3( e.x, e.y, e.z );
				},
			};

			var stats = new GrassExportStats();
			var json = GrassExport.Build( index, folder, options, stats );
			Log.Info( $"Grass {name}: {stats.Instances} grass instances of {stats.Models} models in {stats.Cells} cells ({stats.CellFailures} cells and {stats.ModelFailures} models failed), {json.Length / 1024} KB" );
			return json;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Grass {name} failed, serving no instances: {ex.Message}" );
			return "{\"version\":1,\"models\":[],\"cells\":[]}";
		}
	}
}
