# Gameplay data as text resources (`mount://witcher3/data/...`)

The mount serves the decoded gameplay data (item, ability, loot, recipe tables, localized strings, quest, scene and journal graphs) as JSON **Text** resources, so a separate whitelisted game project can read it with the engine's Text loading (the game project can only load `mount://witcher3/...` resources). Nothing is stored: every file is generated from the install when it is first loaded.

Code: `Sandbox.Mounting.Witcher3\DataLoader.cs` (registration, `DataJsonLoader`), `DataSource.cs` (shared decoded state, string buckets, `GameDataLayout` constants), `DataSerializers.cs` (all JSON shapes). Decoders used: `GameDefs`, `W3Strings`, `W2Quest`, `W2Scene`, `W2Journal` (see `GAMEDEFS.md`, `QUESTS.md`, `FORMATS.md` "Strings"). Offline check: `Tw3.Tool data-check <witcher3.dll> [outDir] [--all]`.

Tags: **[V]** verified by running code offline (the built mount DLL against the install, build of 2026-11-07), **[A]** assumed, not run (engine side).

## Laziness

- Mount time (`GameData.Register`, one call at the end of `Mount`): reads the bundle table of contents (already open) and lists the file names of `content\content0\*.w3strings`. No file is decoded. It registers about 27.6k string buckets (18 languages x 1,536) and 8.7k graph summaries plus 6 tables, 4 index files, all as lazy loaders (`ResourceType.Text`). The per-file and bucket resources carry `ResourceFlags.DeveloperOnly` (they load by path; they do not clutter the asset lists). Skipped when a `%TEMP%\tw3_groups.txt` debug switch exists and lacks `data`.
- First load of any table: `GameDefs.Load` (613 xml/csv without the New Game+ trees, **348 ms** [V]), kept for the other tables. First load in a language: the `.w3strings` file is parsed (tens of ms) and its ids bucketed (text not decoded); the file stays in memory (about the file size). The `.json` text of each resource is cached by the engine's loader.
- No engine object is created, so no main-thread requirement beyond the mount's normal `ResourceLoader.Load`. [A] that Text resources returned as `string` are readable by the game project exactly like the existing `xml.bundle` text resources (`BundleTextLoader` returns a `string` the same way); not tested in the engine.

## Paths

| Path | Content | Size [V] |
|---|---|---|
| `data/index.json` | `{ languages[], bucketShift, maxBucket, referenceLanguage }` | tiny |
| `data/items.json` | object keyed by item name | 2.7 MB, 4,930 items |
| `data/abilities.json` | object keyed by ability name | 1.2 MB, 3,010 |
| `data/levels.json` | array | 2 KB, 51 rows |
| `data/loot.json` | object keyed by loot table name | 1.7 MB, 1,963 |
| `data/recipes.json` | array | 201 KB, 674 |
| `data/rewards.json` | array | 67 KB, 898 |
| `data/strings/<lang>/<bucket>.json` | `{ lang, bucket, shift, strings: { "<real id>": "text" } }` | up to 314 KB (ru/ua/ar largest), mean about 14 KB over the non-empty buckets |
| `data/quests/index.json`, `data/scenes/index.json`, `data/journals/index.json` | `{ kind, count, paths[] }`: bundle paths (sorted) of every file that has a summary | 1,041 / 6,222 / 1,442 paths |
| `data/quests/<bundle path>.json` | summary of a `.w2quest` / `.w2phase`; the bundle path is lower-case with forward slashes and **keeps** its extension, e.g. `data/quests/quests/prologue/quest_files/q001_beggining/q001_after_nightmare.w2quest.json` | 31.6 MB over 1,041 files, mean 31 KB, largest 713 KB |
| `data/scenes/<bundle path>.json` | dialogue graph of a `.w2scene` | 21 MB over 6,222, mean 3.5 KB, largest 79 KB |
| `data/journals/<bundle path>.json` | `.journal` tree | 2.4 MB over 1,442, mean 1.7 KB |
| `data/env/index.json` | `{ worlds: [ { name, path, source } ] }`: one entry per world, keyed by the `.w2w`'s folder name (not its file stem), e.g. `prolog_village` and `prolog_village_winter` | 10 worlds |
| `data/env/<world>.json` | environment (sun, sky, fog, exposure by time of day) of one world, see `ENVIRONMENT.md` | about 62 KB each |
| `data/npcs/index.json` | `{ worlds: [ { name, path, source } ] }`: one entry per `.w2w` folder, same keys as `data/env/index.json`; `source` is the `.w2w` path | one entry per world |
| `data/npcs/<world>.json` | the NPC spawn candidates of one world (a JSON array, camel-cased, compact), schema in `NPCS.md` section 3; decoded on first load, `DeveloperOnly`; a world that fails to decode serves `[]` | prolog_village: 2,419 records, about 2.2 MB |

All 1,041 + 6,222 + 1,442 summaries serialize and parse back as JSON with 0 failures; generating all of them takes about 8 s. [V]

Conventions: names are camelCase; null/absent members are omitted; text is UTF-8 (no `\u` escapes). Duplicated names (a dlc redefining a base item/ability/loot table) keep the **later** definition, as `GameDefs` lookups do (`GAMEDEFS.md`); the New Game+ copies (`items_plus`, `abilities_plus`) are not included. Numbers kept as XML attribute text (`attrs`) stay strings.

## Strings

Real ids (the ids the scenes, journals and scripts store) are bucketed by `realId >> 10`: **string `id` is in `data/strings/<lang>/<id >> 10>.json`** under the key `"<id>"`. Real id = stored id XOR the file's id key; for the encrypted languages the key is inferred from the plain `br` file's key table (`W3Strings.InferIdKey`, `FORMATS.md`). A bucket with no strings loads as `"strings":{}`. Languages: `ar br cn cz de en es esmx fr hu it jp kr pl ru tr ua zh` (every `<lang>.w3strings` of content0). Check [V] over all 18 files: the buckets together hold exactly the file's entries (96,915 for `en`, 97,015 for `br`), every id sits in the bucket its `id >> 10` names, and the highest real id in the install (1,486,817, bucket 1451) is below the registered maximum bucket 1535. English is about 7.1 MiB of text, all languages about 149 MiB; documented sample `en` 1198919 = "So, what now, what will you do?" is found in bucket 1170 [V]. In the scene and journal summaries 82,040 of 83,199 non-zero string refs (98.6 %) resolve in `en` [V] (the rest are developer comment ids and ids in no table, `QUESTS.md`).

Not provided: lookup by script key name. Items carry `localisation_key_name` / `localisation_key_description` as key *names* in `attrs`; the table maps key *hashes* to ids and the hash function is still unidentified (`FORMATS.md`), so item names cannot be localized through this data yet.

## Schemas

**items.json**: `{ "<name>": { category, source, tags?[], attrs{...all xml attributes except name/category, as text}, abilities?[] (base ability names), recycle?[[item, count]], weight? (effective, see GameDefs.ItemWeight), stats?{ "<attr>": [base, add, mult] } } }`. `stats` is the item's `abilities` resolved with `GameDefs.Resolve` (sums of base / add / mult lines, midpoint of min/max); effective value = `base * mult + add` (the script formula, as in `GAMEDEFS.md`, partly inferred). Sample: `Long Steel Sword`: category `steelsword`, source `gameplay/items/def_item_weapons.xml` [V].

**abilities.json**: `{ "<name>": { source, tags?[], attrs[{ n, k?("base"|"add"|"mult"), min, max?, random? }], nested?[] (abilities it includes), onAdded?, onEnded? } }`. `max` is present only when the file gives one.

**levels.json**: `[{ number, totalExp?, exp?, skillPoints? }]`; `number` -1 is the "infinite levels" row (`exp`).

**loot.json**: `{ "<table>": { source, levelMin?, levelMax?, quantityMin?, quantityMax?, chance?, respawn?, entries[{ name, levelMin?, levelMax?, quantityMin?, quantityMax?, chance?, respawn? }] } }`. `chance` is a percent, -1 always; an entry name is an item or another table. How table and entry quantities combine is unknown (`GAMEDEFS.md`).

**recipes.json**: `[{ kind("crafting"|"alchemy"|"cooking"), name (the schematic item), source, product, quantity?, type?, level?, price?, productType?, ingredients[[item, quantity]] }]`.

**rewards.json**: `[{ name, level?, experience?, gold?, achievement?, script?, items?[[item, amount]] }]`.

**Quest / phase summary**: `{ path, kind("CQuest"|"CQuestPhase"), root (graph id), graphs[{ id, owner? (phase block that embeds it), blocks[ids] }], blocks[{ id, type, graph, name?, links?[{ out (socket), to (block id), in (input socket of the target) }], phase? (depot path of a referenced .w2phase), embedded? (graph id), scene? (.w2scene path), fn? (script function), params?{name: text}, conds?[{ type, fact?, compare?, value? }] }], facts[{ fact, kind("set"|"test"|"forbidden"|"compare"), compare?, value, block? }] }`. Ids are chunk indices of the file; the start is the `CQuestStartBlock` of the root graph, `phase` blocks are entered through the inner graph's `CQuestPhaseInputBlock`. `conds` are the condition classes reachable from a block (nested ones included); only the facts-database conditions expose fact / compare / value. Missing `compare` on a test means the default operator, assumed `CF_Equal` [A]. Script `params` are the decoded parameter values as one-line text (structs as `{a=b ...}`); what each function does is in `SCRIPTS.md`. The execution semantics (token flow, And/Xor, pause blocks) are assumed, not decoded (`QUESTS.md`).

**Scene summary**: `{ path, sceneId, actors[{ id, tags[], template? }], voiceTags[], sections[{ id, type, sectionId, name?, next (-1 none), gameplay?, skippable?, cutscene?, video?, elements[{ type("Line"|"QuestChoiceLine"|"PauseElement"|"CutscenePlayer"|"VideoElement"), id, str? (real string id), voice? (speaker voice tag), to? (speaking to), dur?, silent?, sound? }], choice?{ timeLimit?, quest?, looped?, lines[{ str, next, cond?, action?, singleUse?, emphasis?, memos?[{ fact, value }] }] } }], nodes[{ id, type("Input"|"Output"|"Randomizer"|"FlowCondition"|"FlowSwitch"|"LinkHub"|"Script"|"LinkElement"), name? (input/output name), fn?, params?, cond? }], edges[{ from, to, label }] }`. A section plays its elements in order, then follows `next` or the choice line chosen (`choice.lines[].next`); `edges` carry the rest (outputs, true/false, cases, links). Developer comments (`CStorySceneComment`) are dropped and no event data (cameras, animation, mimics) is included. Which actor a `voice` tag means is the scene's `actors`/`voiceTags` (the join is [A], `QUESTS.md`). `str` text: look it up in the strings buckets above.

**Journal**: recursive `{ type, name, guid, order, texts?[{ prop, str }], props?{ name: text } (the entry's other scalar properties: quest type, world, objective count, map pin id, radius, ...), children?[] }`, root = the `.journal` root entry; quest blocks refer to entries by `guid` (`QUESTS.md`).

## What the game project should load

`mount://witcher3/data/index.json`, `.../data/items.json`, `.../data/abilities.json`, `.../data/levels.json`, `.../data/loot.json`, `.../data/recipes.json`, `.../data/rewards.json`, `.../data/strings/en/<id >> 10>.json`, `.../data/quests/index.json` then `.../data/quests/<path>.json`, same for `scenes` and `journals`, `.../data/env/index.json` then `.../data/env/<name>.json` (world keys are folder names, e.g. `prolog_village_winter`). Parse with `System.Text.Json` (whitelisted) from the Text resource.

## Verified versus assumed

- [V] Every serializer runs against the install and produces valid JSON, counts above; strings buckets cover every entry of all 18 languages; the documented sample id resolves; all 8,705 graph summaries generate without error.
- [A] Engine side: registration of ~36k Text resources at mount time (cost not measured; the mount already registers over 100k resources), loading a Text resource from a whitelisted game project, and that a `string` result is accepted for `ResourceType.Text`. The new DLL has not been deployed or loaded; the editor must be restarted with it (`ENGINE_NOTES.md`).
- Data semantics are those of the decoders (`GAMEDEFS.md`, `QUESTS.md`): not re-verified here.
