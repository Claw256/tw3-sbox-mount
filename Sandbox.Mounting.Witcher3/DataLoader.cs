using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Gameplay data as lazily generated JSON text resources (<c>mount://witcher3/data/...</c>, see docs\GAMEDATA.md): item, ability, level, loot, recipe and reward tables from <see cref="GameDefs"/>,
/// localized strings in id buckets from <see cref="W3Strings"/>, and quest / phase / scene / journal summaries. Registration reads only the bundle table of contents and the file names of content0;
/// every resource is decoded when it is first loaded (the decoded <see cref="GameDefs"/> and each language's string table are kept after that, the JSON text is cached by the loader).
/// The json is plain text, so a whitelisted game project can load it as a Text resource.
/// </summary>
static class GameData
{
	/// <summary>Registers every data resource. <paramref name="content0"/> is the install's <c>content\content0</c> folder (for the <c>&lt;lang&gt;.w3strings</c> files).</summary>
	public static void Register( MountContext context, BundleIndex index, string content0 )
	{
		var source = new GameDataSource( index, content0 );

		Table( context, source, "items", DataSerializers.Items );
		Table( context, source, "abilities", DataSerializers.Abilities );
		Table( context, source, "levels", DataSerializers.Levels );
		Table( context, source, "loot", DataSerializers.Loot );
		Table( context, source, "recipes", DataSerializers.Recipes );
		Table( context, source, "rewards", DataSerializers.Rewards );

		var langs = source.Languages;
		context.Add( ResourceType.Text, "data/index.json", new DataJsonLoader( () => DataSerializers.Json( new { languages = langs, bucketShift = GameDataLayout.BucketShift, maxBucket = GameDataLayout.MaxBucket, referenceLanguage = "br" } ) ) );

		foreach ( var lang in langs )
			for ( var bucket = 0; bucket <= GameDataLayout.MaxBucket; bucket++ )
			{
				var l = lang;
				var b = bucket;
				context.Add( ResourceType.Text, $"data/strings/{l}/{b}.json", new DataJsonLoader( () => source.StringBucket( l, b ) ) { Flags = ResourceFlags.DeveloperOnly } );
			}

		var counts = new Dictionary<string, int>();
		var lists = new Dictionary<string, List<string>> { ["quests"] = [], ["scenes"] = [], ["journals"] = [] };
		foreach ( var (path, entry) in index.Files )
		{
			string kind;
			Func<byte[], string> build;
			if ( path.EndsWith( ".w2quest", StringComparison.OrdinalIgnoreCase ) || path.EndsWith( ".w2phase", StringComparison.OrdinalIgnoreCase ) ) { kind = "quests"; var p = path; build = data => DataSerializers.Quest( p, data ); }
			else if ( path.EndsWith( ".w2scene", StringComparison.OrdinalIgnoreCase ) ) { kind = "scenes"; var p = path; build = data => DataSerializers.Scene( p, data ); }
			else if ( path.EndsWith( ".journal", StringComparison.OrdinalIgnoreCase ) ) { kind = "journals"; build = DataSerializers.Journal; }
			else continue;

			var e = entry;
			context.Add( ResourceType.Text, $"data/{kind}/{path}.json", new DataJsonLoader( () => build( e.Bundle.Read( e ) ) ) { Flags = ResourceFlags.DeveloperOnly } );
			lists[kind].Add( path );
		}

		foreach ( var (kind, paths) in lists )
		{
			paths.Sort( StringComparer.Ordinal );
			var p = paths;
			context.Add( ResourceType.Text, $"data/{kind}/index.json", new DataJsonLoader( () => DataSerializers.Json( new { kind, count = p.Count, paths = p } ) ) );
			counts[kind] = paths.Count;
		}

		StaticLogger.Info( $"Registered gameplay data: 7 tables, {langs.Length} string languages x {GameDataLayout.MaxBucket + 1} buckets, {counts["quests"]} quest/phase, {counts["scenes"]} scene, {counts["journals"]} journal summaries" );
	}

	static void Table( MountContext context, GameDataSource source, string name, Func<GameDefs, string> build )
		=> context.Add( ResourceType.Text, $"data/{name}.json", new DataJsonLoader( () => build( source.Defs ) ) );

	static readonly Sandbox.Diagnostics.Logger StaticLogger = new( "witcher3" );
}

/// <summary>A Text resource whose string is produced by a delegate on first load (the engine's loader caches the result).</summary>
class DataJsonLoader( Func<string> build ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load() => build();
}
