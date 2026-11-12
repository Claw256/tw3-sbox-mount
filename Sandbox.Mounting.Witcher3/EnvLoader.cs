using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Environment (sun, sky, fog, exposure by time of day) as lazily generated JSON text resources, <c>mount://witcher3/data/env/&lt;world&gt;.json</c> per .w2w plus <c>data/env/index.json</c>
/// (docs\ENVIRONMENT.md). The world key is the name of the .w2w's folder (levels/prolog_village/prolog_village.w2w and levels/prolog_village_winter/prolog_village.w2w
/// share the file stem but are two worlds). Registration reads only the bundle table of contents; the world and its .env are decoded on first load.
/// </summary>
static class EnvData
{
	public static void Register( MountContext context, BundleIndex index )
	{
		var worlds = new List<(string Name, string Path, string Source)>();
		// A key can still occur twice (the same folder name under two parents, e.g. a DLC copy): the first in index order is kept.
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files )
		{
			if ( !path.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ) continue;
			var name = WorldKey( path );
			if ( !seen.Add( name ) ) continue;
			var e = entry;
			context.Add( ResourceType.Text, $"data/env/{name}.json", new DataJsonLoader( () => DataSerializers.Json( EnvExport.Build( name, e.Bundle.Read( e ), p => index.TryGet( p, out var f ) ? f.Bundle.Read( f ) : null ) ) ) );
			worlds.Add( (name, $"data/env/{name}.json", path) );
		}

		worlds.Sort( ( a, b ) => StringComparer.Ordinal.Compare( a.Name, b.Name ) );
		context.Add( ResourceType.Text, "data/env/index.json", new DataJsonLoader( () => DataSerializers.Json( new { worlds = worlds.Select( w => new { name = w.Name, path = w.Path, source = w.Source } ).ToList() } ) ) );
	}

	/// <summary>The world key: the .w2w's parent folder name (prolog_village, prolog_village_winter); the file stem when the file has no folder.</summary>
	static string WorldKey( string path )
	{
		var parts = path.Replace( '\\', '/' ).Split( '/', StringSplitOptions.RemoveEmptyEntries );
		return parts.Length >= 2 ? parts[^2] : System.IO.Path.GetFileNameWithoutExtension( path );
	}
}
