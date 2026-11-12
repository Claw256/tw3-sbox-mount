# NPCs, monsters and animals of a world: where they come from, and a served JSON schema

Research for populating White Orchard (`levels\prolog_village`) with characters in the engine. Code: the census and the record builder are `Tw3.Core\Formats\NpcExport.cs` (`NpcExport.Build`, `NpcExport.ToJson`, no engine dependency); `Tw3.Tool\NpcProbe.cs` (`npc-survey`, `npc-chunktypes`, `npc-chunks`, `npc-export`) calls it; the mount serves it lazily as `mount://witcher3/data/npcs/<world>.json` (`Sandbox.Mounting.Witcher3\NpcLoader.cs`, section 3); the game spawner is `thewitcher3\Code\Tw3Npcs.cs` (section 6). The probe and the reader reuse `W2Layer`, `W2World`, `W2Community`, `CharacterAssembler`, `W2Rig`, `W2Terrain` and the generic CR2W reader from `Tw3.Core`.

Tags: **[V]** verified by running the probe over the install (build of 2026-11-07, `D:\Games\Steam\steamapps\common\The Witcher 3`); **[A]** assumed, not checked against the game; **[O]** open.

## 1. Where the characters come from (White Orchard) [V]

| Source | Count (verified) | Notes |
|---|---|---|
| Layers under `levels\prolog_village\` | 1,534 layers, 0 parse failures | the `.w2w` lists all 1,534 |
| Layer entities | 10,146; 3,295 with a template (453 distinct) | same as `PLACEMENT.md` |
| Template entities with a **moving-agent character** (CMovingPhysicalAgentComponent / CMovingAgentComponent, readable rig) | **0** | the only humanoid rigs placed directly are props on `CAnimatedComponent` |
| Template entities with any readable skeleton | 118 (36 distinct templates), all `CAnimatedComponent` | hanging meat, pots, shutters, chests, corpses, flowers; 2 boatmen (`living_world\scenes\entities\boat_man_prologue*.w2ent`, `W3NPCBackground`, `man_base`) are among them |
| Encounter entities `CEncounter` | 90 entities in 87 layers (`community\exterior.w2l`, `interior.w2l`, `living_world\...`) | tags such as `enc_com_plg_village` |
| `CEncounterCreatureDefinition` | 321 chunks in 85 layers | `definitionName` -> `entityTemplate` |
| Spawn tree nodes in layers | `CSpawnTreeQuestNode` 89, `CSpawnTreeQuestPhase` 92, `CSpawnTreeParallelNode` 54, `CSpawnTreeConditionNode` 26, `CSpawnTreeTimetableEntry` 122, `CCreatureEntry` 260 (69 layers), `CWorkEntryGenerator` 19, `CSpawnTreeIncludeTreeNode` 33 | all embedded in layers |
| External `.spawntree` files reached from White Orchard | **26 of 471** in the bundles | e.g. `gameplay\community\community_templates\prologue\plg_village.spawntree`, `living_world\event_templates\encounters\...\geese.spawntree` |
| Creature entries (`CCreatureEntry`) reached from the encounters | 520 (a shared external tree counts once per encounter that includes it); unresolved definitions 0 | 104 distinct templates |

**How a creature gets placed.** An encounter's `spawnTree` handle points at a `CSpawnTreeQuestNode` (a quest-phase gate), which leads through a quest phase, a parallel node, condition and timetable nodes, and `CSpawnTreeIncludeTreeNode`s to external trees. Each `CCreatureEntry` names a creature definition (`creatureDefinition`, a CName resolved by the encounter's own `CEncounterCreatureDefinition` array; the external tree's root array is preferred when present) and a `baseSpawner` with `tags`. The tags name **spawn points**: `CSpawnPointComponent` (634 chunks in 47 layers), `CWanderPointComponent` (420), `CWayPointComponent` (162), `CActionPointComponent` (34), and entity tags on `CActionPoint` (1,472) and other entities. Against the 1,369 distinct tags and 7,847 points of this world [V]:

- 219 of the 520 creature entries have at least one matching point; 301 have none (27 tag occurrences, 15 distinct, e.g. `plg_village_sheep`, `plg_village_pigs_1`, which have no point in this world).
- Raw pairs (creature entry x point): 8,180; after merging the same template at the same point from another tree entry: **2,419 distinct (template, point) records**, 48 templates, 84 layers. By point kind: `CSpawnPointComponent` 1,828, `CWanderPointComponent` 304, `CActionPointComponent`-tagged action points 208, `CWayPointComponent` 23, entity tags on `CEntity` 56. (Components are indexed before entity tags, so a point on a tagged entity keeps the component's kind.)
- **Every** record is under a quest or timetable node (`conditional: true`): nothing spawns unconditionally. The 2,419 records are *candidates*; which ones are alive depends on quest phase, time of day and quantities (not decoded).
- Positions: all records sit on the terrain within 1 m (medians 0.02 to 0.04 m; 99 to 100 % within 1 m) [V, by the same heightmap used in `PLACEMENT.md`]. Control: sector type-1 rows are 61 % within 1 m with the same method (PLACEMENT.md), so the point positions are at least as ground-true as the static meshes.

**Communities (`.w2comm`).** Of the 2,514 community files, **26** have a story phase whose `spawnPointTags` name a spawn tag of this world (61 phase entries, 39 distinct templates); almost all are `quests\epilogues\...\q505_ciri_free`, `quests\prologue\...\q001`/`q002`, `secondary_npcs\community_files\dwarf_*` [V for the tag match; A that the tag match is how the game picks them]. The world's `community\` folder holds 212 of the 1,534 layers.

**Work and idle.** 19 `CWorkEntryGenerator` chunks give work categories (`work_man` 42, `resting_man` 38, `guarding` 32, `sleeping_man` 29, `household_man` 26, ..., `horse` 2, `rude` 1) and an `apTag`. Action points carry a job tree `CActionPointComponent.jobTreeRes` (`.w2job`): this world uses 234 distinct job files with 1,179 distinct `CJobAction.animName` (`man_work_spyglass_01`, `work_stand_sword_arm_02`, ...); each `CJobTree` lists its `validCategories` (e.g. `guarding`). The NPC work/idle behaviour is `CAINpcWorkIdle.tree` (105 chunks, mostly `gameplay\trees\idle\npc_work_idle.w2behtree`).

## 2. The ten most common character templates in White Orchard [V]

Counts are spawn candidates (distinct points, see above). Rig, parts and sets are `CharacterAssembler` output (default appearance). "Body set" is the first set whose bone count equals the rig's (the prefab rule in `CHARACTERS.md`).

| # | Template | Candidates | Rig | Parts | Anim sets | Body set | Behaviour trees (file level) |
|---|---|---|---|---|---|---|---|
| 1 | `characters\npc_entities\animals\hare.w2ent` | 425 | hare_base | 1 | 1 | `animations\animals\hare\hare_animation.w2anims` | none |
| 2 | `characters\npc_entities\animals\deer_roe.w2ent` | 425 | deer_base | 1 | 1 | `animations\animals\deer\deer_animation.w2anims` | none |
| 3 | `characters\npc_entities\animals\deer.w2ent` | 425 | deer_base | 1 | 1 | `animations\animals\deer\deer_animation.w2anims` | none |
| 4 | `gameplay\templates\monsters\wolf_lvl4_nerf.w2ent` | 209 | wolf_base | 2 | 1 | `animations\animals\wolf\wolf_animation.w2anims` | npc_work_idle |
| 5 | `characters\npc_entities\monsters\wolf_lvl1__alpha.w2ent` | 203 | wolf_base | 2 | 1 | wolf_animation | none |
| 6 | `gameplay\community\community_npcs\prologue\regular\temerian_peasant.w2ent` | 97 | man_base | 10 | 50 | `animations\man\combat\man_geralt_sword_locomotion.w2anims` | npc_work_idle, npc_wander_history, formation_lead, follow_leader |
| 7 | `living_world\dialogue\generic_merchants\...\shop_generic_merchant_nomansland_merchant_wandering.w2ent` | 94 | man_base | 13 | 51 | man_geralt_sword_locomotion | npc_wander_history, npc_work_idle |
| 8 | `gameplay\community\community_npcs\prologue\regular\temerian_woman.w2ent` | 80 | woman_base | 13 | 24 | `animations\woman\movement\woman_movement.w2anims` | npc_work_idle, npc_wander_history, formation_lead, follow_leader |
| 9 | `gameplay\community\community_npcs\prologue\regular\prologue_nilfgaardian_soldier.w2ent` | 74 | man_base | 14 | 53 | man_geralt_sword_locomotion | npc_work_idle, npc_wander_history, formation_lead, follow_leader |
| 10 | `characters\npc_entities\monsters\drowner_lvl1.w2ent` | 49 | drowner_base | 2 | 1 | `animations\monsters\monster_drowner.w2anims` | none |

Also placed: bear_lvl1__black (32, bear_berserker_base), prologue_bandit_sword (31, man_base, npc_work_idle), czart_lvl1 (not prefab-ready: `bies_base` has no body set), horse_background and horse_vehicle (not prefab-ready: 87 of 89 bones, `CHARACTERS.md`).

- All 48 placed templates resolve to a rig that parses; **45 are prefab-ready** (a body set exists). Across all 104 creature templates in the spawn trees: all have a rig, all are moving-agent characters, 101 are prefab-ready.
- Idle hints per record are **not resolved** in this export (`idleJob` and `idleAnims` are empty for all 2,419 records): the matched points are almost never action points with a job. The behaviour trees are file-level (the `.w2behtree` imports of the spawning file), not per creature. Work categories and job animation names are counted above but not joined to creatures yet.

## 3. Schema: `mount://witcher3/data/npcs/<world folder>.json`

Served as `mount://witcher3/data/npcs/<world>.json` (`ResourceType.Text`, `DeveloperOnly`, decoded on its first load; `data/npcs/index.json` lists the worlds with the same keys as `data/env/index.json`, i.e. the folder of each `.w2w`, and points to each file; a world that fails to decode serves `[]` and logs one warning). The JSON is compact (no indentation), camel-cased, with the same fields as the probe's output. Produced by `Tw3.Tool npc-export <world folder> [out.json]`; the probe writes `%TEMP%\tw3_npc_scratch\<folder>_npcs.json` by default. For White Orchard: 2,419 records, 2.2 MB, about 10 s to generate. [V, 2026-11-07] The probe's output after the move into `NpcExport` is byte-identical to the output before it. The served text is the same records, not indented. A JSON array; one real record (a wolf, `prolog_village`):

```json
{
  "template": "characters/npc_entities/monsters/wolf_lvl1__alpha.w2ent",
  "x": 5558.458, "y": -6911.204, "z": 111.29,
  "redX": 175.545, "redY": 141.185, "redZ": 2.827,
  "yawDegrees": 0, "engineYawDegrees": 0,
  "source": "spawn:CSpawnPointComponent",
  "layer": "levels/prolog_village/living_world/place_of_power_field/actionpoints.w2l",
  "encounterLayer": "levels/prolog_village/living_world/place_of_power_field/encounter.w2l",
  "community": "lw_prologue_place_of_power_field_encounter",
  "spawnTree": "levels/prolog_village/living_world/place_of_power_field/encounter.w2l",
  "definition": "wolf_alpha",
  "spawnTags": ["lw_prologue_place_of_power_field_sp"],
  "quantityMin": 1, "quantityMax": 1, "conditional": true,
  "rig": "characters/base_entities/wolf_base/wolf_base.w2rig", "prefabReady": true,
  "idleJob": null, "idleAnims": [], "appearance": null
}
```

| Field | Meaning |
|---|---|
| `template` | depot path of the `.w2ent`, forward slashes; the prefab is `mount://witcher3/characters/<template without .w2ent>.prefab` |
| `x`, `y`, `z` | engine inches: `x = y_red * 39.3700787`, `y = -x_red * 39.3700787`, `z = z_red * 39.3700787` (the mount's `WorldPlacementLoader` axis change) |
| `redX`, `redY`, `redZ` | RED metres, for checks |
| `yawDegrees` | RED yaw `atan2(m[1], m[0])` of the placement matrix, degrees counter-clockwise from +X |
| `engineYawDegrees` | yaw about engine Z from the mount's `ToEngine` axis rule, `atan2(-m[3], m[4])`. For yaw-only placements it equals `yawDegrees` [A, derived by reading `WorldPlacementLoader.ToEngine`; 7 of 2,419 records differ by more than 0.05 degrees, not inspected] |
| `source` | `layerEntity` (direct, none in White Orchard) or `spawn:<point kind>`: `CSpawnPointComponent`, `CWanderPointComponent`, `CWayPointComponent`, `entityTag:CActionPoint`, `entityTag:CEntity` |
| `layer` | layer that holds the spawn point |
| `encounterLayer`, `community`, `spawnTree` | the encounter's layer, its entity tags, and the tree file that holds the creature entry (a layer path when embedded) |
| `definition`, `spawnTags`, `quantityMin`, `quantityMax` | creature definition name, the point tags it matched, the entry's quantity range (not applied) |
| `conditional` | the entry sits under a quest-phase, condition or timetable node (all 2,419 do) |
| `rig` | primary skeleton (`.w2rig`) |
| `prefabReady` | a body animation set exists for the rig |
| `idleJob`, `idleAnims` | action point job file and its `CJobAction.animName`s when the point is an action point with a job (empty in this export) |
| `appearance` | always null: the appearance a template spawns with is not decoded yet |

Consumers should treat each record as one candidate spawn at one point. A served resource needs the quest and time state to decide which are alive.

## 4. Verified versus assumed

- [V] Layer parse (1,534 layers, 0 failures), entity and template counts (match PLACEMENT.md), the direct-character count (0), rig resolution of all 104 creature templates, the spawn-tree walk over the 520 entries, the tag match counts, point kinds, heights of all positions, the community match (26 files), the job and animation name counts.
- [A] That a spawn point is a point whose tag matches a creature entry's `baseSpawner` tag, for every kind listed. The 2,155 records from components (`CSpawnPointComponent`, `CWanderPointComponent`, `CWayPointComponent`) are the stronger evidence; the 264 from entity tags (208 on action points, 56 on `CEntity`) rest on the tag match alone.
- [A] That the quest-phase and timetable gates are the only thing deciding whether a candidate appears; `spawnPhases`, quest facts and `CSpawnTreeTimetableEntry` times are not evaluated.
- [A] That `quantityMin`/`quantityMax` are per point and not per tree.
- [A] Yaw: `engineYawDegrees` follows the mount's conversion read from source, not run in the engine.
- Not decoded: the `CSpawnTreeWaypointSpawner` and `CSpawnTreeInitializer*` payloads beyond their names, `ISpawnCondition` classes, timetable times, the appearance property, the `CNewNPC` class (no NPC-class entity exists in these layers).

## 5. Open questions

- **Behaviours and AI:** which behaviour tree drives each creature (per entry, from the `CSpawnTreeInitializer*` and `CAINpcWorkIdle` nodes); `CAIIdleTree`, `CAIWanderWithHistory`, `CAIUseExplorationActionTree` are the other tree classes present.
- **Schedules:** `CSpawnTreeTimetableEntry` times and `CWorkEntryGenerator` categories against the time of day (the world's `m_seconds` game time).
- **Quest-driven spawns:** `CSpawnTreeQuestPhase.spawnPhases` and the `.w2comm` story phases need the quest state (facts DB) to be on or off; `QUESTS.md` covers the graphs, not the state.
- **Animals:** deer, hare, geese, pigs, sheep and goats come from the same creature system (`characters\npc_entities\animals\`); horses (`horse_background`, `horse_vehicle`) are not prefab-ready (87 of 89 bones, `CHARACTERS.md`).
- **Monsters:** wolves, drowners and bears are characters with `CMovingPhysicalAgentComponent`; their encounter nodes (`CMonsterNestEntity`, `CEncounter` with `lw_*` tags) are not separated from ambient spawns.
- **Entity-tag points:** 264 of the 2,419 records (11 %) come from entity tags alone (208 action points, 56 `CEntity`); whether those are spawn points in the game is an assumption to test in the engine.
- **Appearances:** which appearance a spawned NPC uses (`appearance` is null).

## 6. Mount and game side (written; the engine part is not run)

1. [V offline] The census and the record builder are in `Tw3.Core\Formats\NpcExport.cs` (`Build( index, worldPath, prefix, log )`, `ToJson`). The probe calls them; the mount calls them from `NpcData` (`Sandbox.Mounting.Witcher3\NpcLoader.cs`). The probe reads `RedTransform` through the same `Tw3.Core` type, so no local copy is needed any more.
2. [V offline, not served yet] `mount://witcher3/data/npcs/<world>.json` and `data/npcs/index.json` are registered at mount time from the table of contents only (one `.w2w` per world, as for the env data). Each world is decoded on its first load. The mount builds for `Sandbox.Mounting.Witcher3` with 0 warnings; the probe output is byte-identical to the one before the move.
3. [written, `thewitcher3\Code\Tw3Npcs.cs`, the game builds with 0 errors] `Tw3NpcSpawner` reads the world's JSON through `Tw3GameData`, spawns the candidates within 120 m of the player (nearest first, 2 per frame, at most 150 alive), destroys those beyond 160 m, and places each on the ground under its record (a downward trace, the census height when nothing is hit). Each is a clone of `mount://witcher3/characters/<template>.prefab` at the record's engine yaw, with a `Tw3Animator` on its body. The animator's clips are the first set (in the prefab's `anim|` child order) that has a clip with "idle" in its name; its walk and run clips are off, so the idle clip stands. Clip sets are cached per path. Records with `prefabReady: false` are skipped by default (`SkipNotPrefabReady`). Hostile names (wolf, drowner, bear, czart, nekker, ghoul, bandit, ...) are skipped unless `HostilesEnabled`. A clone that fails (null or an exception) is logged once per template and its records are dropped. `tw3_npcs on|off|stats` is the console command; `off` destroys the NPCs.
4. Culling uses the distance rule above. The quest and time state is still not applied (open question above), so the spawner shows every census candidate near the player, not the game's population.
5. Not verified in the engine: that a `BoneMergeTarget` set in the prefab survives cloning (the spawner re-sets it on the parts, as `Tw3Geralt` does), that the census text loads as a 2.2 MB Text resource, that the ground trace hits the terrain (the census height is the fallback), and that the engine yaw matches the placement preview. Also not seen: whether a prefab clone of a horse or czart is skipped cleanly (both are `prefabReady: false` and are skipped by default).
