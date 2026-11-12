using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tw3.CR2W;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// JSON shapes of the gameplay data resources (docs\GAMEDATA.md). Everything is built from the decoders of Tw3.Core (GameDefs, W3Strings, W2Quest, W2Scene, W2Journal) at the moment a resource is loaded.
/// Null members are omitted, names are camelCase, non-ASCII text is written as UTF-8 (not \u escapes).
/// </summary>
static class DataSerializers
{
	public static readonly JsonSerializerOptions Options = new()
	{
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		WriteIndented = false,
	};

	public static string Json( object value ) => JsonSerializer.Serialize( value, value.GetType(), Options );

	static string[]? NonEmpty( string[] a ) => a.Length == 0 ? null : a;
	static string? NonEmpty( string? s ) => string.IsNullOrEmpty( s ) ? null : s;

	// ---- definition tables ----

	public sealed record ItemJson( string Category, string Source, string[]? Tags, Dictionary<string, string> Attrs, string[]? Abilities, string[][]? Recycle, double? Weight, Dictionary<string, double[]>? Stats );

	/// <summary>Items keyed by name (a name defined twice keeps the later definition, as <see cref="GameDefs.Item"/> does). Attrs are the item's XML attributes except name and category; Stats are its base abilities resolved to [base, add, mult] per attribute.</summary>
	public static string Items( GameDefs defs )
	{
		var map = new Dictionary<string, ItemJson>( StringComparer.Ordinal );
		foreach ( var it in defs.Items )
		{
			if ( defs.Item( it.Name ) != it ) continue; // an earlier duplicate
			var attrs = new Dictionary<string, string>( it.Attrs.Where( kv => kv.Key != "name" && kv.Key != "category" ), StringComparer.Ordinal );
			Dictionary<string, double[]>? stats = null;
			if ( it.BaseAbilities.Count > 0 )
			{
				var resolved = defs.Resolve( it.BaseAbilities );
				if ( resolved.Count > 0 ) stats = resolved.ToDictionary( kv => kv.Key, kv => new[] { kv.Value.Base, kv.Value.Add, kv.Value.Mult }, StringComparer.Ordinal );
			}

			map[it.Name] = new ItemJson( it.Category, it.Source, NonEmpty( it.Tags ), attrs, it.BaseAbilities.Count == 0 ? null : it.BaseAbilities.ToArray(),
				it.RecyclingParts.Count == 0 ? null : it.RecyclingParts.Select( p => new[] { p.Item, p.Count.ToString() } ).ToArray(), defs.ItemWeight( it.Name ), stats );
		}

		return Json( map );
	}

	public sealed record AttrJson( string N, string? K, double Min, double? Max, bool? Random );
	public sealed record AbilityJson( string Source, string[]? Tags, AttrJson[] Attrs, string[]? Nested, string? OnAdded, string? OnEnded );

	/// <summary>Abilities keyed by name. Attr kinds K are "base", "add", "mult" (omitted when the line has no type); Max is omitted when equal to the file's min only.</summary>
	public static string Abilities( GameDefs defs )
	{
		var map = new Dictionary<string, AbilityJson>( StringComparer.Ordinal );
		foreach ( var a in defs.Abilities )
		{
			if ( defs.Ability( a.Name ) != a ) continue;
			var attrs = a.Attrs.Select( x => new AttrJson( x.Name, x.Kind switch { AttrKind.Base => "base", AttrKind.Add => "add", AttrKind.Mult => "mult", _ => null }, x.Min, x.HasMax ? x.Max : null, x.AlwaysRandom ) ).ToArray();
			map[a.Name] = new AbilityJson( a.Source, NonEmpty( a.Tags ), attrs, a.Nested.Count == 0 ? null : a.Nested.ToArray(), NonEmpty( a.OnAdded ), NonEmpty( a.OnEnded ) );
		}

		return Json( map );
	}

	public sealed record LevelJson( int Number, double? TotalExp, double? Exp, double? SkillPoints );

	public static string Levels( GameDefs defs ) => Json( defs.Levels.Select( l => new LevelJson( l.Number, l.RequiredTotalExp, l.RequiredExp, l.AddedSkillPoints ) ).ToArray() );

	public sealed record LootEntryJson( string Name, int? LevelMin, int? LevelMax, int? QuantityMin, int? QuantityMax, double? Chance, double? Respawn );
	public sealed record LootJson( string Source, int? LevelMin, int? LevelMax, int? QuantityMin, int? QuantityMax, double? Chance, double? Respawn, LootEntryJson[] Entries );

	/// <summary>Loot tables keyed by name (later definition wins). Chance is a percent, -1 means always.</summary>
	public static string Loot( GameDefs defs )
	{
		var map = new Dictionary<string, LootJson>( StringComparer.Ordinal );
		foreach ( var l in defs.Loot )
		{
			if ( defs.LootTable( l.Name ) != l ) continue;
			map[l.Name] = new LootJson( l.Source, l.LevelMin, l.LevelMax, l.QuantityMin, l.QuantityMax, l.Chance, l.RespawnTime,
				l.Entries.Select( e => new LootEntryJson( e.Name, e.LevelMin, e.LevelMax, e.QuantityMin, e.QuantityMax, e.Chance, e.RespawnTime ) ).ToArray() );
		}

		return Json( map );
	}

	public sealed record RecipeJson( string Kind, string Name, string Source, string Product, int? Quantity, string? Type, string? Level, double? Price, string? ProductType, string[][] Ingredients );

	public static string Recipes( GameDefs defs ) => Json( defs.Recipes.Select( r => new RecipeJson( r.Kind.ToString().ToLowerInvariant(), r.Name, r.Source, r.CookedItem, r.Quantity, r.Type, r.Level, r.Price, r.CookedType,
		r.Ingredients.Select( i => new[] { i.Item, i.Quantity.ToString() } ).ToArray() ) ).ToArray() );

	public sealed record RewardJson( string Name, int? Level, double? Experience, double? Gold, bool? Achievement, string? Script, string[][]? Items );

	public static string Rewards( GameDefs defs ) => Json( defs.Rewards.Select( r => new RewardJson( r.Name, r.Level, r.Experience, r.Gold, r.Achievement ? true : null, NonEmpty( r.Script ),
		r.Items.Count == 0 ? null : r.Items.Select( i => new[] { i.Item, i.Amount.ToString() } ).ToArray() ) ).ToArray() );

	// ---- strings ----

	public sealed record StringBucketJson( string Lang, int Bucket, int Shift, Dictionary<string, string> Strings );

	// ---- quests ----

	public sealed record CondJson( string Type, string? Fact, string? Compare, long? Value );
	public sealed record LinkJson( string Out, int To, string In );
	public sealed record BlockJson( int Id, string Type, int Graph, string? Name, LinkJson[]? Links, string? Phase, int? Embedded, string? Scene, string? Fn, Dictionary<string, string>? Params, CondJson[]? Conds );
	public sealed record GraphJson( int Id, int? Owner, int[] Blocks );
	public sealed record FactJson( string Fact, string Kind, string? Compare, long Value, int? Block );
	public sealed record QuestJson( string Path, string Kind, int Root, GraphJson[] Graphs, BlockJson[] Blocks, FactJson[] Facts );

	static CondJson Cond( QuestObject o )
	{
		var p = o.Properties;
		var fact = p.Has( "factId" ) ? p.Str( "factId" ) : p.Has( "factId1" ) ? p.Str( "factId1" ) + "|" + p.Str( "factId2" ) : null;
		return new CondJson( o.TypeName, NonEmpty( fact ), p.Has( "compareFunc" ) ? p.Str( "compareFunc" ) : null, p.Has( "value" ) ? p.Int( "value" ) : null );
	}

	static Dictionary<string, string>? ParamMap( List<ScriptParam> ps )
	{
		if ( ps.Count == 0 ) return null;
		var d = new Dictionary<string, string>( StringComparer.Ordinal );
		foreach ( var p in ps ) d[p.Name] = p.Value.ToString();
		return d;
	}

	/// <summary>Summary of a .w2quest or .w2phase: graphs, blocks with their output links (Out socket to block To's In socket), script calls, scenes, sub-phases, condition classes and fact uses. Block ids are chunk indices of the file.</summary>
	public static string Quest( string path, byte[] data )
	{
		var q = W2Quest.Parse( data );
		var owner = new Dictionary<int, int>();
		foreach ( var b in q.Blocks.Values )
			foreach ( var o in b.Objects ) owner.TryAdd( o, b.ChunkIndex );

		var blocks = q.Blocks.Values.OrderBy( b => b.ChunkIndex ).Select( b =>
		{
			var conds = b.Objects.Where( o => q.Objects.TryGetValue( o, out var obj ) && obj.TypeName.EndsWith( "Condition", StringComparison.Ordinal ) ).Select( o => Cond( q.Objects[o] ) ).ToArray();
			return new BlockJson( b.ChunkIndex, b.TypeName, b.Graph, NonEmpty( b.Label ), b.Connections.Count == 0 ? null : b.Connections.Select( c => new LinkJson( c.Socket, c.TargetBlock, c.InputName ) ).ToArray(),
				NonEmpty( b.PhasePath ), b.EmbeddedGraph >= 0 ? b.EmbeddedGraph : null, NonEmpty( b.ScenePath ), NonEmpty( b.FunctionName ), ParamMap( b.Parameters ), conds.Length == 0 ? null : conds );
		} ).ToArray();

		var graphs = q.Graphs.Select( g => new GraphJson( g.ChunkIndex, g.OwnerBlock >= 0 ? g.OwnerBlock : null, g.Blocks.ToArray() ) ).ToArray();
		var facts = q.Facts.Select( f => new FactJson( f.FactId, f.Kind, NonEmpty( f.Compare ), f.Value, q.Blocks.ContainsKey( f.Chunk ) ? f.Chunk : owner.TryGetValue( f.Chunk, out var blk ) ? blk : null ) ).ToArray();
		return Json( new QuestJson( path, q.Kind, q.RootGraph, graphs, blocks, facts ) );
	}

	// ---- scenes ----

	public sealed record SceneActorJson( string Id, string[] Tags, string? Template );
	public sealed record SceneElementJson( string Type, string Id, uint? Str, string? Voice, string? To, float? Dur, bool? Silent, string? Sound );
	public sealed record SceneMemoJson( string Fact, long Value );
	public sealed record SceneChoiceLineJson( uint Str, int Next, CondJson? Cond, string? Action, bool? SingleUse, bool? Emphasis, SceneMemoJson[]? Memos );
	public sealed record SceneChoiceJson( float? TimeLimit, bool? Quest, bool? Looped, SceneChoiceLineJson[] Lines );
	public sealed record SceneSectionJson( int Id, string Type, uint SectionId, string? Name, int Next, bool? Gameplay, bool? Skippable, string? Cutscene, string? Video, SceneElementJson[] Elements, SceneChoiceJson? Choice );
	public sealed record SceneNodeJson( int Id, string Type, string? Name, string? Fn, Dictionary<string, string>? Params, CondJson? Cond );
	public sealed record SceneEdgeJson( int From, int To, string Label );
	public sealed record SceneJson( string Path, uint SceneId, SceneActorJson[] Actors, string[] VoiceTags, SceneSectionJson[] Sections, SceneNodeJson[] Nodes, SceneEdgeJson[] Edges );

	/// <summary>
	/// Dialogue graph of a .w2scene. Str values are real string ids (look the text up in data/strings/&lt;lang&gt;). Elements keep lines, pauses and quest choice lines (developer comments are dropped);
	/// the flow is Edges between section / node ids (chunk indices) plus each section's Next and each choice line's Next. Event data (cameras, animation, mimics) is not included.
	/// </summary>
	public static string Scene( string path, byte[] data )
	{
		var s = W2Scene.Parse( data );
		CondJson? CondOf( int chunk ) => chunk >= 0 && s.Objects.TryGetValue( chunk, out var o ) ? Cond( o ) : null;

		var sections = s.Sections.Select( sec => new SceneSectionJson( sec.ChunkIndex, sec.TypeName, sec.SectionId, NonEmpty( sec.Name ), sec.Next, sec.IsGameplay ? true : null, sec.CanBeSkipped ? true : null, NonEmpty( sec.CutscenePath ), NonEmpty( sec.VideoFile ),
			sec.Elements.Where( e => e.TypeName != "CStorySceneComment" ).Select( e => new SceneElementJson( e.TypeName.Replace( "CStoryScene", "" ), e.ElementId, e.StringId != 0 ? e.StringId : null, NonEmpty( e.VoiceTag ), NonEmpty( e.SpeakingTo ),
				e.Duration != 0 ? e.Duration : null, e.IsSilent ? true : null, NonEmpty( e.SoundEvent ) ) ).ToArray(),
			sec.Choice is not { } c ? null : new SceneChoiceJson( c.TimeLimit != 0 ? c.TimeLimit : null, c.QuestChoice ? true : null, c.Looped ? true : null,
				c.Lines.Select( l => new SceneChoiceLineJson( l.StringId, l.Next, CondOf( l.Condition ), NonEmpty( l.Action ), l.SingleUse ? true : null, l.Emphasis ? true : null,
					l.Memos.Count == 0 ? null : l.Memos.Select( m => new SceneMemoJson( m.FactId, m.Value ) ).ToArray() ) ).ToArray() ) ) ).ToArray();

		var nodes = s.Nodes.Select( n => new SceneNodeJson( n.ChunkIndex, n.TypeName.Replace( "CStoryScene", "" ), NonEmpty( n.Name ), NonEmpty( n.FunctionName ), ParamMap( n.Parameters ), CondOf( n.Condition ) ) ).ToArray();
		return Json( new SceneJson( path, s.SceneId, s.Actors.Select( a => new SceneActorJson( a.Id, a.Tags.ToArray(), NonEmpty( a.TemplatePath ) ) ).ToArray(),
			s.VoicetagMappings.Select( v => v.VoiceTag ).ToArray(), sections, nodes, s.Edges.Select( e => new SceneEdgeJson( e.From, e.To, e.Label ) ).ToArray() ) );
	}

	// ---- journals ----

	public sealed record JournalTextJson( string Prop, uint Str );
	public sealed record JournalEntryJson( string Type, string Name, string Guid, uint Order, JournalTextJson[]? Texts, Dictionary<string, string>? Props, JournalEntryJson[]? Children );

	static readonly HashSet<string> JournalCommon = new( StringComparer.Ordinal ) { "baseName", "guid", "parentGuid", "order", "index", "uniqueScriptIdentifier", "children" };

	/// <summary>A .journal tree (quest, objectives, map pins, creatures, characters, tutorials). Str values are real string ids; Props are the entry's other scalar properties (type, world, count, mapPinID, radius, ...) as text.</summary>
	public static string Journal( byte[] data )
	{
		var j = W2Journal.Parse( data );
		Dictionary<string, string>? PropsOf( JournalEntry e )
		{
			var skip = e.Texts.Select( t => t.Property ).ToHashSet( StringComparer.Ordinal );
			var d = new Dictionary<string, string>( StringComparer.Ordinal );
			foreach ( var f in e.Properties.Fields )
				if ( f.Value is Cr2wScalar sc && !JournalCommon.Contains( f.Name ) && !skip.Contains( f.Name ) )
					d[f.Name] = ScriptValue.Summarize( sc );
			return d.Count == 0 ? null : d;
		}

		JournalEntryJson Walk( JournalEntry e ) => new( e.TypeName, e.BaseName, e.Guid, e.Order, e.Texts.Count == 0 ? null : e.Texts.Select( t => new JournalTextJson( t.Property, t.StringId ) ).ToArray(), PropsOf( e ), e.Children.Count == 0 ? null : e.Children.Select( Walk ).ToArray() );
		return Json( Walk( j.Root ) );
	}
}
