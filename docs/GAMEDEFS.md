# Gameplay definition tables (xml / csv)

Code: `Tw3.Core\Formats\DefsXml.cs` (tolerant XML reader `DefDoc`, `CsvTable`, text decoding) and `Tw3.Core\Formats\GameDefs.cs` (typed model and loader). Probe: `Tw3.Tool\DefsProbe.cs`, commands `defs-*` (see `docs\TOOLS.md`).
Everything below was checked by running `defs-sweep` against the install (build of 2026-11-07, 613 xml/csv paths); counts are exact for that install. Nothing is copied from the game data except names and numbers needed to describe a schema.

Tags used: **[V]** verified by running code on the real files, **[I]** inferred from the data (consistent, not confirmed by the game's own code), **[A]** assumed.

## Files and loading

- The bundles hold **460 `.xml` and 153 `.csv`** paths [V]. 217 of the xml paths live in `items_plus\` / `abilities_plus\` folders: full copies of the item and ability trees (same files, slightly different content) used for New Game+ [I]. `GameDefs.Load` skips those by default (`DefsLoadOptions.IncludeNewGamePlus`), leaving 243 xml (396 files with the 153 csv). With the NG+ trees all 613 load.
- Encoding: UTF-8 with BOM for xml; csv files are mostly UTF-8, but `gameplay\globals\gameworlds.csv` is UTF-16 LE with BOM. `DefsText.Decode` handles both [V].
- **Strict XML fails on 5 files** [V]: `geralt_skills.xml` repeats the attribute `requiredPointsSpent` on one `<skill>` (same value twice), `def_loot_quests.xml` repeats `player_level_min` / `player_level_max` on 1,550 elements (the two copies **differ**, e.g. `player_level_max="100"` then `"0"`), the dlc10 copy of that file does the same 6 times, and `dlc10_shop.xml` has a comment containing `--`. `DefDoc` is a small tolerant reader: first value wins on a repeated attribute (**[A]**: the game's reader may keep the last; matters only for those loot level windows), comments / CDATA / entities handled, mismatched end tags repaired and counted. After the fix 0 files fail, 0 tag repairs were needed.
- Same-name collisions: 16 abilities, 16 items, 14 loot tables in the base set (most are a dlc file redefining a base `Default ... _Stats` ability or a duplicate inside one dlc file). Lookups keep the **later** file (base, then `dlc\` in path order) [A]; the lists keep every definition. `defs-sweep` prints the first 12 collisions with both files.
- Six xml files are legitimately empty (everything commented out): `def_item_masks`, `def_loot_actors`, `w3r_item_extensions`, `def_gwint_king_cards`, the dlc bob `def_item_crafting_recipes_bolts`, and `speed_config.xml` is read as one `custom/speedConfig` record per `<speedConfig>` element (values as attributes).

## Common structure

All xml files are `<redxml>` with up to two top-level blocks:

- `<definitions>` holds `<abilities>`, `<items>`, `<loot_definitions>`, `<usable_item_types>`, `<items_extensions>`, gwint cards and decks.
- `<custom>` holds the recipe and progression tables (`alchemy_recipes`, `crafting_schematics`, `cooking_recipes`, `leveling`, `skills`, `effects`, `mutations`, `achievements`, `speedConfig`, `boidSpeciesDef`, ...).
- `rewards.xml` is the exception: `<redxml>` directly contains `<reward>` rows.
- A name attribute suffix `_name` (e.g. `craftedItem_name`, `item_name`) marks a reference to another definition by name [I]. Names are case-sensitive and contain spaces.
- A single file can mix kinds: item files carry their `<abilities>` (stat blocks), `<items>` and the recipes `<custom>` block together.

## Abilities (`AbilityDef`)

`<ability name="X">` children, in file order [V, 3,026 abilities, 16,524 attribute lines, 810 nesting lines]:

| Child | Meaning |
|---|---|
| `<AttrName type="base\|add\|mult" min="n" max="n" [always_random="true\|false"] />` | an attribute line. `type` counts: base 8,536, add 5,577, mult 2,013, missing 398. `max` is optional (then equals `min`); 18 lines have `min > max`. Attribute names are free text (`SlashingDamage`, `vitality`, `armor_reduction`, `weight`, `quality`, `stamina_cost`, ...). |
| `<Other is_ability="true" />` | nests another ability by element name (e.g. a skill ability listing its sub abilities); 21 of the 810 nested names have no ability definition |
| `<tags>a, b</tags>` | comma list of tags |
| attributes `on_added`, `on_ended` on `<ability>` | script hook names (162 abilities of the effects files) |

`GameDefs.Resolve( names )` sums, per attribute name, the `base`, `add` and `mult` lines over the given abilities and what they nest, using the midpoint of min/max (`AttrTriple`). `AttrTriple.Value()` is the script formula `base * mult + add` (`types.ws`, read from the scripts) [R in `GAME_SYSTEMS.md`]. Whether the engine aggregates exactly by plain per-kind addition is **[I]**. Spot checks against numbers already in `GAME_SYSTEMS.md` [V]: `ConGeralt` has vitality base 3500, stamina 100, air 100, focus 3, toxicity 100, encumbrance 60; the item `Long Steel Sword` resolves to SlashingDamage base 24, armor_reduction 25, SilverDamage 1, weight 3.45, quality add 1.

Ability files: `gameplay\abilities\` (18 files base, 5 bob, 6 ep1): `geralt_stats`, `geralt_skills`, `basic_attacks`, `common_abilities`, `effects*`, `monster_base_abl*`, `opp_base_abl`, `shop_base_abl`, `weather_abl`, `misc`, `speed_config`, `achievements`, `boid_species`, `geralt_knowledge`, `geralt_mutation`, `geralt_levelups`. Item stat blocks (`Long Steel Sword _Stats`) live in the item files.

## Items (`ItemDef`)

`<item>` under `definitions/items` [V]: 4,946 items in 58 categories (largest: misc 1,025, crafting_schematic 471, book 301, steelsword 270, gwint 197, alchemy_recipe 184, alchemy_ingredient 183, junk 180, armor 175, monster_weapon 143, work 141, crafting_ingredient 139, silversword 117, boots 116, edibles 114, pants 106, gloves 100, key 92, potion 78, oil 36, petard 32, crossbow 28, bolt 16; `defs-sweep` prints all).

Attributes (counts are over all 4,944 items of the 180 files of the base `items` trees plus dlc): always `name`, `category`; common: `price` (4,317 items, always numeric), `weight` (1,525; many items, notably weapons, instead carry a `weight` line in their `_Stats` ability, so use `GameDefs.ItemWeight`), `initial_durability` / `max_durability` (970), `stackable` (4,217), `enhancement_slots`, `grid_size`, `equip_template` (1,813), `equip_slot`, `hold_slot`, `hold_template`, `weapon`, `lethal`, `hand`, `ability_mode`, `ability_slots`, `sound_identification`, `draw_*` / `holster_*` event, act, deact, `localisation_key_name` / `localisation_key_description` (string-table keys, see strings in `FORMATS.md`), `icon_path`, `template`, `upgrade_list_name`, `attachment_type`. All attributes are kept in `ItemDef.Attrs`.

Children: `<tags>` comma list; `<base_abilities><a>Ability name</a>...` (4,723 references, 4,721 resolve to an ability: the two misses are `StaminaDrowner_Stats` and `mon_toad_tongue _Stats`); `<recycling_parts><parts count="n">Item name</parts>` (4,490 refs, 0 unresolved); `<anim_actions><action name event act deact/>`, `<anim_switches>`, `<variants><variant equip_template category/>`, `<collapse>`, `<bound_items>`, `<player_override>` (not typed; present in the file nodes, not loaded). `<items_extensions><item_extension name>` (632) adds variants/collapse rules to an existing item and is kept as generic records.

Quality: `def_item_quality.xml` defines abilities `Master/Relic/Magic/SetItem _Stats` that add `quality` 2 / 4 / 3 / 5 [V]; common is 1 from the item's own stat block. Schematic items (category `crafting_schematic`, `alchemy_recipe`, `cooking_recipe`) are ordinary items whose name equals the recipe `name_name`.

## Recipes (`RecipeDef`, three kinds)

All under `<custom>`, each with `<ingredients><ingredient item_name quantity/>` [V]:

| Kind | Container / element | Attributes | Count |
|---|---|---|---|
| Crafting | `crafting_schematics/schematic` | `name_name` (the schematic item), `craftedItem_name`, `craftedItemQuantity` (8 only), `craftsmanType_name`, `craftsmanLevel_name`, `price`, rarely `level`, `stackable`, localisation keys | 486 (1,819 ingredient lines) |
| Alchemy | `alchemy_recipes/recipe` | `name_name`, `type_name` (effect class, absent on 2), `level`, `cookedItem_name`, `cookedItemType` (potion, oil, ...), `cookedItemQuantity`, `countsTowardsAchievement`, `localisation_key_name` | 185 (860) |
| Cooking | `cooking_recipes/recipe` | `name_name`, `cookedItem_name`, `cookedItemQuantity` | 3 (6) |

Reference integrity [V, base set without NG+]: 674 recipe names, 28 are not items (all `Glyphword N`), 45 product refs / 20 ingredient refs name `NGP Netflix ...` items that only exist in the `items_plus` trees (so the base files point into the NG+ set), 1 empty product. With NG+ included the Netflix ones resolve and a few quest items (`mq7023_*`, `sq703_*`) show as unresolved instead (defined elsewhere, e.g. in a dlc not under `gameplay\items`).

## Loot (`LootDef`)

`definitions/loot_definitions/loot` [V, 1,977 tables, 14,585 entries over the base set]: attributes `name`, `quantity_min`, `quantity_max`, `player_level_min`, `player_level_max`, optional `chance`, `respawn_time`. Children `<loot_entry name quantity_min quantity_max player_level_min player_level_max chance [respawn_time]/>`. `chance` is a percent; `-1` means always (7,628 entries have it; every entry has a chance). Entry names resolve to an item or another loot table except 12 `gwint_card_*` names. Loot files: `def_loot_containers` (570 KB), `def_loot_shops`, `def_loot_monsters`, `def_loot_animals`, `def_loot_herbs`, `def_loot_quests`, `def_loot_livingworld`, `def_loot_unique`, `def_loot_treasurehunt`, `def_loot_test`, `def_loot_actors` (empty). Monster tables are keyed `_monster__<Name>`. `custom/loot_manager/area` (`def_loot_manager.xml`) lists per-area guaranteed currency/food items with `maxCount` (generic records).

The meaning of the quantity pair on the table versus on the entry, and how `chance` combines with the table's `quantity_min..max` rolls, is **[A]** (read from the data shape only; the roll happens natively).

## Progression and other typed rows

- **Levels** (`geralt_levelups.xml`): `custom/leveling/level number requiredTotalExp addedSkillPoints` for 1..50 (51 rows incl. `number="-1"`, the "infinite levels" row which uses `requiredExp`) [V]; the table matches the numbers in `GAME_SYSTEMS.md` (level 2 at 1000 total exp).
- **Rewards** (`rewards.xml`): 898 `<reward name level experience gold achievement script comment>`, optional `<items><item name amount/>` [V]; 6 reward item names have no item definition.
- **Generic records** (`GameDefs.Records( family )`), family = container path, e.g. `custom/effects/effect` 150, `custom/effect_icons/effect` 63, `custom/skills/definitions` + `custom/skill_slots/slot` 16, `custom/mutations/mutation` 13, `custom/mutagen_slots/mutagen` 4, `custom/achievements/achievement` 20, `custom/speedConfig` 6 (attributes `key_name`, walk/slowRun/fastRun/sprint speed Abs and Rel), `custom/boidSpeciesDef`, `definitions/usable_item_types/usable_item` 36, `definitions/items_extensions/item_extension` 632, gwint: `gwint_card_definitions_final/card` 206, `gwint_battle_king_card_definitions/card` 22, `gwint_decks/deck_collection` 56; plus non-gameplay xml (Attitudes 910 attitudes and 194 parent groups, resources/res 1,904 in `gameplay\globals\resources\gameplay.xml`, texturegroups 43, fonts, flex-config, SpeedTreeRaw, ApexClothMaterialPresets). Each `DefRecord` keeps its `DefNode` (attributes, children, text). `defs-sweep` prints the full list with record and file counts.

## CSV tables

153 files, 26,304 data rows [V]. Delimiter `;` in all (detected per file), first row is a header, no quoting seen in the samples (the reader still handles quotes). 216 rows are "ragged" (cell count differs from the header): the triangular `collision_matrix.csv` (30 of 30 rows, trailing cells omitted), `credits*.csv` (blank spacer rows), `controls.csv`, `carryable_items.csv`. Layouts of the gameplay ones (header text; `defs-csv <substring>` prints any):

- `economy_damagecurves.csv`: `CategoryName;Term1;Term2;Term3`, 9 rows (gloves, boots, pants, armor, steelsword, silversword, secondary, bolt, petard).
- `economy_tagmodifiers.csv`: `tag;type_<shopkind>...;area_<region>...`, 24 columns, 36 rows (price modifiers per shop type and area, keyed by item tag such as `mod_nosale`, `mod_default`).
- `exp_mods.csv` `Kills;Quests` (1 row); `quest_levels.csv` `Quest Name;Level` (plus per dlc copies); `fast_travel.csv` `tag;posX;posY;type;comment`; `physical_materials.csv` (14 columns: friction, restitution, density, sound/particle names); `terrain_textures_physical_materials.csv`; `gameworlds.csv` (UTF-16, one world path per row); `rewardsmap.csv` `MapIndex;RequestID;ProductID;TitleKey;ReasonKey;GameItemName;DirectlyGranted;Inherent;Version`; `action_categories.csv`, `attitude_groups.csv` one-column name lists (866 attitude groups); `animations.csv` `friendlyName;animsetDepotPath`; `scene_*` dialog tables; `card_sources.csv` `CardName;OriginArea;...`; `controls.csv` `Action name;Friendly name`.
- Outside `gameplay\globals`: weather templates (`engine\environments\weather_*.csv`, 36 columns), `levels\<world>\*_lg.csv` (one-column lists), `game\dlctable.csv`, `game\photomode_*.csv`, `engine\misc\*_languages.csv`, `sounds\gameplay\sfx_enum.csv`.

## Commands

| Command | Does |
|---|---|
| `defs-sweep [--ngplus]` | loads everything, lists failures, tolerant-parse repairs, counts per table type and category, record families, every csv with rows x columns, cross-reference checks and value checks |
| `defs-shape <substring>` | element path tree with counts and attribute names over matching xml files |
| `defs-item <name>`, `defs-ability <name>`, `defs-loot <name>`, `defs-recipe <text>`, `defs-find <text>` | single lookups (item prints resolved attributes, recycling, recipes that make it, loot that drops it) |
| `defs-csv <substring> [n]` | header, row count and first rows of matching csv files |

## What is not done

- Item `variants`, `collapse`, `anim_actions`, `player_override`, `bound_items` are in the XML but not typed.
- Skill definitions (`custom/skills/definitions/skill` with grid position, costs, links) are only reachable through generic records; the file `geralt_skills.xml` mixes ability blocks and skill grid rows.
- How the engine merges a name that is defined twice, whether NG+ trees replace or extend the base ones, the effective meaning of a repeated attribute, and the native item-level / damage-curve generator are unverified.
- No localisation is applied: `localisation_key_*` strings are kept as keys.
