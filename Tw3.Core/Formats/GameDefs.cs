using Tw3.Archive;

namespace Tw3.Formats;

/// <summary>How an ability attribute combines: <c>base</c>, <c>add</c> or <c>mult</c> (None when the element has no <c>type</c> attribute).</summary>
public enum AttrKind { None, Base, Add, Mult }

/// <summary>One attribute line of an ability, e.g. <c>&lt;SlashingDamage type="base" min="24" max="24"/&gt;</c>. <c>Max</c> equals <c>Min</c> when the file gives none.</summary>
public readonly record struct AbilityAttr( string Name, AttrKind Kind, double Min, double Max, bool HasMax, bool? AlwaysRandom )
{
	public double Mid => ( Min + Max ) * 0.5;
}

/// <summary>Sum of the base, add and mult lines of one attribute over a set of abilities.</summary>
public readonly record struct AttrTriple( double Base, double Add, double Mult )
{
	/// <summary>The script formula <c>base * mult + add</c> (types.ws CalculateAttributeValue, read from the scripts, not run). The caller supplies the multiplier baseline in <paramref name="mult"/> when the global ability should contribute.</summary>
	public double Value( double multBaseline = 0 ) => Base * ( Mult + multBaseline ) + Add;
}

/// <summary>An <c>&lt;ability name=...&gt;</c> node: tag list, attribute lines, and the abilities it nests (<c>is_ability="true"</c> children).</summary>
public sealed class AbilityDef
{
	public string Name { get; init; } = "";
	public string Source { get; init; } = "";
	public string[] Tags { get; init; } = Array.Empty<string>();
	public List<AbilityAttr> Attrs { get; } = new();
	public List<string> Nested { get; } = new();
	/// <summary>Script hooks named by the <c>on_added</c> / <c>on_ended</c> attributes, when present.</summary>
	public string? OnAdded { get; init; }
	public string? OnEnded { get; init; }
}

/// <summary>An <c>&lt;item&gt;</c> of a definitions file. <see cref="Attrs"/> keeps every XML attribute as written; the common ones have typed accessors.</summary>
public sealed class ItemDef
{
	public string Name { get; init; } = "";
	public string Category { get; init; } = "";
	public string Source { get; init; } = "";
	public Dictionary<string, string> Attrs { get; } = new( StringComparer.Ordinal );
	public string[] Tags { get; init; } = Array.Empty<string>();
	/// <summary>Names inside <c>&lt;base_abilities&gt;&lt;a&gt;</c>.</summary>
	public List<string> BaseAbilities { get; } = new();
	/// <summary><c>&lt;recycling_parts&gt;&lt;parts count="n"&gt;Item name&lt;/parts&gt;</c>.</summary>
	public List<(string Item, int Count)> RecyclingParts { get; } = new();

	public double? Num( string key ) => Attrs.TryGetValue( key, out var v ) ? DefsNum.Parse( v ) : null;
	public double? Price => Num( "price" );
	public double? Weight => Num( "weight" );
	public double? InitialDurability => Num( "initial_durability" );
	public double? MaxDurability => Num( "max_durability" );
	public int? Stackable => Num( "stackable" ) is { } d ? (int)d : null;
	public string? LocalisationKeyName => Attrs.GetValueOrDefault( "localisation_key_name" );
	public string? LocalisationKeyDescription => Attrs.GetValueOrDefault( "localisation_key_description" );
	public string? IconPath => Attrs.GetValueOrDefault( "icon_path" );
	public string? EquipTemplate => Attrs.GetValueOrDefault( "equip_template" );
	public bool HasTag( string tag ) => Array.Exists( Tags, t => string.Equals( t, tag, StringComparison.OrdinalIgnoreCase ) );
}

/// <summary>A row of a loot table: an item name (or a nested loot name) with its level window, quantity range and chance in percent (-1 = always).</summary>
public readonly record struct LootEntry( string Name, int? LevelMin, int? LevelMax, int? QuantityMin, int? QuantityMax, double? Chance, double? RespawnTime );

/// <summary>A <c>&lt;loot name=...&gt;</c> table.</summary>
public sealed class LootDef
{
	public string Name { get; init; } = "";
	public string Source { get; init; } = "";
	public int? LevelMin { get; init; }
	public int? LevelMax { get; init; }
	public int? QuantityMin { get; init; }
	public int? QuantityMax { get; init; }
	public double? Chance { get; init; }
	public double? RespawnTime { get; init; }
	public List<LootEntry> Entries { get; } = new();
}

public enum RecipeKind { Crafting, Alchemy, Cooking }

public readonly record struct Ingredient( string Item, int Quantity );

/// <summary>A crafting schematic, an alchemy recipe or a cooking recipe (the three <c>&lt;custom&gt;</c> recipe containers share one shape).</summary>
public sealed class RecipeDef
{
	public RecipeKind Kind { get; init; }
	/// <summary>The schematic / recipe item that teaches it (<c>name_name</c>).</summary>
	public string Name { get; init; } = "";
	public string Source { get; init; } = "";
	public string CookedItem { get; init; } = "";
	public int? Quantity { get; init; }
	/// <summary>Crafting: <c>craftsmanType_name</c> (e.g. Smith). Alchemy: <c>type_name</c> (the effect class).</summary>
	public string? Type { get; init; }
	/// <summary>Crafting: <c>craftsmanLevel_name</c>. Alchemy: the numeric <c>level</c> as text.</summary>
	public string? Level { get; init; }
	public double? Price { get; init; }
	/// <summary>Alchemy: <c>cookedItemType</c> (potion, oil, ...).</summary>
	public string? CookedType { get; init; }
	public List<Ingredient> Ingredients { get; } = new();
}

/// <summary>A <c>&lt;reward&gt;</c> row of rewards.xml.</summary>
public sealed class RewardDef
{
	public string Name { get; init; } = "";
	public int? Level { get; init; }
	public double? Experience { get; init; }
	public double? Gold { get; init; }
	public bool Achievement { get; init; }
	public string Script { get; init; } = "";
	public List<(string Item, int Amount)> Items { get; } = new();
}

/// <summary>A <c>&lt;level&gt;</c> of the leveling table (<c>number</c> -1 is the "infinite levels" row).</summary>
public readonly record struct LevelDef( int Number, double? RequiredTotalExp, double? RequiredExp, double? AddedSkillPoints );

/// <summary>Any other record of a definitions file, kept as its XML node and grouped by <see cref="GameDefs.Records"/> family (container path).</summary>
public sealed record DefRecord( string Family, string Name, string Source, DefNode Node );

/// <summary>Per-file load outcome, for the sweep.</summary>
public sealed record DefsFileInfo( string Path, string Kind, bool Ok, string? Error, int DuplicateAttrs, int Repairs, int Rows );

/// <summary>Options of <see cref="GameDefs.Load"/>.</summary>
public sealed class DefsLoadOptions
{
	/// <summary>Also read the <c>items_plus</c> / <c>abilities_plus</c> trees (the New Game+ copies; assumed to be what the game switches to in NG+).</summary>
	public bool IncludeNewGamePlus { get; set; }
	/// <summary>Also read <c>dlc\...</c> paths.</summary>
	public bool IncludeDlc { get; set; } = true;
}

/// <summary>
/// The gameplay definition tables of the install (the 460 .xml and 153 .csv files of the bundles), loaded into typed, queryable
/// structures. Layouts and counts are in docs/GAMEDEFS.md. When a name occurs twice the later file wins in the lookups
/// (base game, then dlc paths in path order); <see cref="Duplicates"/> counts those collisions and the full lists keep both.
/// </summary>
public sealed class GameDefs
{
	public List<AbilityDef> Abilities { get; } = new();
	public List<ItemDef> Items { get; } = new();
	public List<LootDef> Loot { get; } = new();
	public List<RecipeDef> Recipes { get; } = new();
	public List<RewardDef> Rewards { get; } = new();
	public List<LevelDef> Levels { get; } = new();
	public List<DefsFileInfo> Files { get; } = new();
	public Dictionary<string, CsvTable> Csv { get; } = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>Count of names defined more than once, per kind ("ability", "item", "loot").</summary>
	public Dictionary<string, int> Duplicates { get; } = new();
	/// <summary>Each collision: kind, name, the file that defined it first and the later file that replaced it in the lookups.</summary>
	public List<(string Kind, string Name, string Earlier, string Later)> DuplicateNames { get; } = new();

	readonly Dictionary<string, List<DefRecord>> _records = new( StringComparer.Ordinal );
	readonly Dictionary<string, AbilityDef> _abilities = new( StringComparer.Ordinal );
	readonly Dictionary<string, ItemDef> _items = new( StringComparer.Ordinal );
	readonly Dictionary<string, LootDef> _loot = new( StringComparer.Ordinal );

	public IReadOnlyDictionary<string, List<DefRecord>> RecordFamilies => _records;
	public IReadOnlyList<DefRecord> Records( string family ) => _records.TryGetValue( family, out var l ) ? l : Array.Empty<DefRecord>();

	public AbilityDef? Ability( string name ) => _abilities.GetValueOrDefault( name );
	public ItemDef? Item( string name ) => _items.GetValueOrDefault( name );
	public LootDef? LootTable( string name ) => _loot.GetValueOrDefault( name );
	public IEnumerable<ItemDef> ItemsInCategory( string category ) => _items.Values.Where( i => string.Equals( i.Category, category, StringComparison.OrdinalIgnoreCase ) );
	public IEnumerable<string> Categories => _items.Values.Select( i => i.Category ).Distinct();
	/// <summary>Recipes that produce the given item (alchemy and cooking <c>cookedItem_name</c>, crafting <c>craftedItem_name</c>).</summary>
	public IEnumerable<RecipeDef> RecipesFor( string item ) => Recipes.Where( r => r.CookedItem == item );
	/// <summary>The recipe taught by a schematic / recipe item of the given name.</summary>
	public RecipeDef? RecipeByName( string name ) => Recipes.FirstOrDefault( r => r.Name == name );

	/// <summary>
	/// Sums the attribute lines of an ability and the abilities it nests, per attribute name (Mid of Min/Max for ranges).
	/// Sums are plain additions per kind; whether the engine aggregates exactly this way is [I], see docs/GAMEDEFS.md.
	/// </summary>
	public Dictionary<string, AttrTriple> Resolve( IEnumerable<string> abilityNames )
	{
		var acc = new Dictionary<string, AttrTriple>( StringComparer.Ordinal );
		var seen = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var n in abilityNames ) Add( n, acc, seen, 0 );
		return acc;
	}

	public Dictionary<string, AttrTriple> Resolve( string abilityName ) => Resolve( new[] { abilityName } );

	/// <summary>The attributes an item carries through its base abilities (an item definition's <c>&lt;a&gt;</c> list).</summary>
	public Dictionary<string, AttrTriple> ResolveItem( string itemName ) => Item( itemName ) is { } it ? Resolve( it.BaseAbilities ) : new();

	/// <summary>Item weight: the <c>weight</c> attribute of the item when it has one (1525 of the base items do), else the <c>weight</c> line of its base abilities (e.g. weapons carry it in their <c>_Stats</c> ability).</summary>
	public double? ItemWeight( string itemName )
	{
		if ( Item( itemName ) is not { } it ) return null;
		if ( it.Weight is { } w ) return w;
		return ResolveItem( itemName ).TryGetValue( "weight", out var t ) ? t.Base + t.Add : null;
	}

	void Add( string name, Dictionary<string, AttrTriple> acc, HashSet<string> seen, int depth )
	{
		if ( depth > 16 || !_abilities.TryGetValue( name, out var a ) || !seen.Add( name ) ) return;
		foreach ( var at in a.Attrs )
		{
			acc.TryGetValue( at.Name, out var t );
			acc[at.Name] = at.Kind switch
			{
				AttrKind.Base => t with { Base = t.Base + at.Mid },
				AttrKind.Add => t with { Add = t.Add + at.Mid },
				AttrKind.Mult => t with { Mult = t.Mult + at.Mid },
				_ => t
			};
		}
		foreach ( var n in a.Nested ) Add( n, acc, seen, depth + 1 );
		seen.Remove( name );
	}

	/// <summary>Reads every .xml and .csv of the bundle index (table of contents plus the files themselves; nothing else is touched).</summary>
	public static GameDefs Load( BundleIndex index, DefsLoadOptions? options = null )
	{
		options ??= new();
		var defs = new GameDefs();
		var paths = index.Files.Keys
			.Where( p => p.EndsWith( ".xml", StringComparison.OrdinalIgnoreCase ) || p.EndsWith( ".csv", StringComparison.OrdinalIgnoreCase ) )
			.Where( p => options.IncludeNewGamePlus || !IsNewGamePlus( p ) )
			.Where( p => options.IncludeDlc || !p.StartsWith( "dlc/", StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( p => p.StartsWith( "dlc/", StringComparison.OrdinalIgnoreCase ) ? 1 : 0 ).ThenBy( p => p, StringComparer.Ordinal );
		foreach ( var p in paths )
			defs.LoadFile( p, index.Read( p ) );
		return defs;
	}

	/// <summary>True for the NG+ copies (<c>items_plus</c>, <c>abilities_plus</c> folders).</summary>
	public static bool IsNewGamePlus( string path ) => path.Contains( "items_plus/", StringComparison.OrdinalIgnoreCase ) || path.Contains( "abilities_plus/", StringComparison.OrdinalIgnoreCase );

	/// <summary>Loads one file; a parse problem is recorded in <see cref="Files"/> instead of thrown.</summary>
	public void LoadFile( string path, byte[] data )
	{
		try
		{
			if ( path.EndsWith( ".csv", StringComparison.OrdinalIgnoreCase ) )
			{
				var t = CsvTable.Parse( path, data );
				Csv[path] = t;
				Files.Add( new( path, "csv", true, null, 0, 0, t.Rows.Count ) );
			}
			else
			{
				var doc = DefDoc.Parse( data );
				var rows = LoadXml( path, doc.Root );
				Files.Add( new( path, "xml", doc.Root.Name.Length > 0, doc.Root.Name.Length > 0 ? null : "no root element", doc.DuplicateAttrs, doc.Repairs, rows ) );
			}
		}
		catch ( Exception e )
		{
			Files.Add( new( path, path.EndsWith( ".csv", StringComparison.OrdinalIgnoreCase ) ? "csv" : "xml", false, e.Message, 0, 0, 0 ) );
		}
	}

	int LoadXml( string path, DefNode root )
	{
		var n = 0;
		void Generic( string family, DefNode e )
		{
			if ( !_records.TryGetValue( family, out var l ) ) _records[family] = l = new();
			l.Add( new( family, RecordName( e ), path, e ) );
			n++;
		}
		foreach ( var c in root.Children )
		{
			switch ( c.Name )
			{
				case "definitions":
					foreach ( var d in c.Children )
					{
						switch ( d.Name )
						{
							case "abilities": foreach ( var a in d.Elements( "ability" ) ) { AddAbility( path, a ); n++; } break;
							case "items": foreach ( var i in d.Elements( "item" ) ) { AddItem( path, i ); n++; } break;
							case "loot_definitions": foreach ( var l in d.Elements( "loot" ) ) { AddLoot( path, l ); n++; } break;
							default:
								foreach ( var e in d.Children ) Generic( "definitions/" + d.Name + "/" + e.Name, e );
								break;
						}
					}
					break;
				case "custom":
					foreach ( var d in c.Children )
					{
						switch ( d.Name )
						{
							case "crafting_schematics": foreach ( var s in d.Elements( "schematic" ) ) { AddCrafting( path, s ); n++; } break;
							case "alchemy_recipes": foreach ( var r in d.Elements( "recipe" ) ) { AddAlchemy( path, r ); n++; } break;
							case "cooking_recipes": foreach ( var r in d.Elements( "recipe" ) ) { AddCooking( path, r ); n++; } break;
							case "leveling":
								foreach ( var l in d.Elements( "level" ) )
								{
									Levels.Add( new( l.Int( "number" ) ?? 0, l.Num( "requiredTotalExp" ), l.Num( "requiredExp" ), l.Num( "addedSkillPoints" ) ) );
									n++;
								}
								break;
							default:
								// A container without children is itself the record (speedConfig carries its values as attributes).
								if ( d.Children.Count == 0 && d.Attrs.Count > 0 ) Generic( "custom/" + d.Name, d );
								foreach ( var e in d.Children ) Generic( "custom/" + d.Name + "/" + e.Name, e );
								break;
						}
					}
					break;
				case "reward": AddReward( c ); n++; break;
				default: Generic( root.Name + "/" + c.Name, c ); break;
			}
		}
		return n;
	}

	static string RecordName( DefNode e )
	{
		foreach ( var kv in e.Attrs )
			if ( kv.Key == "name" || kv.Key.EndsWith( "_name", StringComparison.Ordinal ) || kv.Key == "tag" ) return kv.Value;
		return e.Attrs.Count > 0 ? e.Attrs[0].Value : "";
	}

	static int? I( DefNode n, string a ) => n.Int( a );

	void AddAbility( string path, DefNode a )
	{
		var def = new AbilityDef
		{
			Name = a.Attr( "name" ) ?? "",
			Source = path,
			Tags = DefsNum.List( a.First( "tags" )?.Text ),
			OnAdded = a.Attr( "on_added" ),
			OnEnded = a.Attr( "on_ended" )
		};
		foreach ( var c in a.Children )
		{
			if ( c.Name == "tags" ) continue;
			if ( c.Attr( "is_ability" ) is { } ia && ia.Equals( "true", StringComparison.OrdinalIgnoreCase ) ) { def.Nested.Add( c.Name ); continue; }
			var kind = c.Attr( "type" ) switch { "base" => AttrKind.Base, "add" => AttrKind.Add, "mult" => AttrKind.Mult, _ => AttrKind.None };
			var min = c.Num( "min" ) ?? 0;
			var max = c.Num( "max" );
			bool? random = c.Attr( "always_random" ) is { } r ? r.Equals( "true", StringComparison.OrdinalIgnoreCase ) : null;
			def.Attrs.Add( new( c.Name, kind, min, max ?? min, max.HasValue, random ) );
		}
		Abilities.Add( def );
		if ( _abilities.TryGetValue( def.Name, out var prev ) ) Dup( "ability", def.Name, prev.Source, path );
		_abilities[def.Name] = def;
	}

	void AddItem( string path, DefNode i )
	{
		var def = new ItemDef { Name = i.Attr( "name" ) ?? "", Category = i.Attr( "category" ) ?? "", Source = path, Tags = DefsNum.List( i.First( "tags" )?.Text ) };
		foreach ( var kv in i.Attrs ) def.Attrs[kv.Key] = kv.Value;
		if ( i.First( "base_abilities" ) is { } ba )
			foreach ( var a in ba.Elements( "a" ) ) if ( a.Text.Length > 0 ) def.BaseAbilities.Add( a.Text );
		if ( i.First( "recycling_parts" ) is { } rp )
			foreach ( var p in rp.Elements( "parts" ) ) def.RecyclingParts.Add( ( p.Text, p.Int( "count" ) ?? 1 ) );
		Items.Add( def );
		if ( _items.TryGetValue( def.Name, out var prev ) ) Dup( "item", def.Name, prev.Source, path );
		_items[def.Name] = def;
	}

	void AddLoot( string path, DefNode l )
	{
		var def = new LootDef
		{
			Name = l.Attr( "name" ) ?? "", Source = path,
			LevelMin = I( l, "player_level_min" ), LevelMax = I( l, "player_level_max" ),
			QuantityMin = I( l, "quantity_min" ), QuantityMax = I( l, "quantity_max" ),
			Chance = l.Num( "chance" ), RespawnTime = l.Num( "respawn_time" )
		};
		foreach ( var e in l.Elements( "loot_entry" ) )
			def.Entries.Add( new( e.Attr( "name" ) ?? "", I( e, "player_level_min" ), I( e, "player_level_max" ), I( e, "quantity_min" ), I( e, "quantity_max" ), e.Num( "chance" ), e.Num( "respawn_time" ) ) );
		Loot.Add( def );
		if ( _loot.TryGetValue( def.Name, out var prev ) ) Dup( "loot", def.Name, prev.Source, path );
		_loot[def.Name] = def;
	}

	static void Ingredients( DefNode r, List<Ingredient> into )
	{
		if ( r.First( "ingredients" ) is { } ing )
			foreach ( var x in ing.Elements( "ingredient" ) ) into.Add( new( x.Attr( "item_name" ) ?? "", x.Int( "quantity" ) ?? 1 ) );
	}

	void AddCrafting( string path, DefNode s )
	{
		var r = new RecipeDef
		{
			Kind = RecipeKind.Crafting, Name = s.Attr( "name_name" ) ?? "", Source = path, CookedItem = s.Attr( "craftedItem_name" ) ?? "",
			Quantity = s.Int( "craftedItemQuantity" ), Type = s.Attr( "craftsmanType_name" ), Level = s.Attr( "craftsmanLevel_name" ), Price = s.Num( "price" )
		};
		Ingredients( s, r.Ingredients );
		Recipes.Add( r );
	}

	void AddAlchemy( string path, DefNode s )
	{
		var r = new RecipeDef
		{
			Kind = RecipeKind.Alchemy, Name = s.Attr( "name_name" ) ?? "", Source = path, CookedItem = s.Attr( "cookedItem_name" ) ?? "",
			Quantity = s.Int( "cookedItemQuantity" ), Type = s.Attr( "type_name" ), Level = s.Attr( "level" ), CookedType = s.Attr( "cookedItemType" )
		};
		Ingredients( s, r.Ingredients );
		Recipes.Add( r );
	}

	void AddCooking( string path, DefNode s )
	{
		var r = new RecipeDef { Kind = RecipeKind.Cooking, Name = s.Attr( "name_name" ) ?? "", Source = path, CookedItem = s.Attr( "cookedItem_name" ) ?? "", Quantity = s.Int( "cookedItemQuantity" ) };
		Ingredients( s, r.Ingredients );
		Recipes.Add( r );
	}

	void AddReward( DefNode c )
	{
		var r = new RewardDef
		{
			Name = c.Attr( "name" ) ?? "", Level = c.Int( "level" ), Experience = c.Num( "experience" ), Gold = c.Num( "gold" ),
			Achievement = ( c.Num( "achievement" ) ?? 0 ) != 0, Script = c.Attr( "script" ) ?? ""
		};
		if ( c.First( "items" ) is { } its )
			foreach ( var it in its.Elements( "item" ) ) r.Items.Add( ( it.Attr( "name" ) ?? "", it.Int( "amount" ) ?? 1 ) );
		Rewards.Add( r );
	}

	void Dup( string kind, string name, string earlier, string later )
	{
		Duplicates[kind] = Duplicates.GetValueOrDefault( kind ) + 1;
		DuplicateNames.Add( ( kind, name, earlier, later ) );
	}
}
