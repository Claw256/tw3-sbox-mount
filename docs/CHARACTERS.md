# Characters: entity template to character prefab

Written 2026-11-07, body/anim consistency fix 2026-11-08. Code: `Tw3.Core\Formats\CharacterAssembly.cs` (`CharacterAssembler`, engine-free), `Sandbox.Mounting.Witcher3\CharacterLoader.cs` (prefab loader), probe `Tw3.Tool\CharacterProbe.cs` (`char-show`, `char-sweep`).
Marks: **[V]** verified by running code offline on the install; **[E]** written but NOT run in the engine; **[A]** assumed.

## What the assembler resolves [V]
For a `.w2ent` (through `EntityLibrary`: includes, overrides, appearance templates):
- **Primary rig**: the skeleton named by the entity itself, in this order: a `CMovingPhysicalAgentComponent` / `CMovingAgentComponent` (property `skeleton`), else the unparented skeleton-naming component, else the first one. Not by bone coverage. Geralt: `characters\base_entities\man_base\man_base.w2rig` (94 bones), via the component `man_base`. Other skeletons (Geralt's `scabbards_skeleton`, 12 bones) are listed as secondary.
- **Parts**: mesh components of the entity and of the chosen appearance (first appearance that adds components; `@name` is not implemented, `Assemble( path, name )` takes one), minus the appearance's collapsed components, plus the meshes of the **default equipment**: `CEquipmentDefinitionEntry` (category, defaultItemName) -> item tables (`GameDefs`, `equip_template`) -> the item entity `items\...\<equip_template>.w2ent` (matched by file stem under `items/`; 33 stems exist twice, first wins) -> its mesh components. Each part records attachment kind (skinned / bone slot / free), parent component, `DF_IsVisible`.
- **Animation sets**: `CAnimAnimsetsParam.animationSets` of the template and everything it includes, per animated component, de-duplicated; then **filtered** (below). **Behaviors**: `CAnimBehaviorsParam` slot names (graphs are not decoded).
- **Set skeletons [V, 2026-11-08]**: the `.w2anims` file names no bones. The mount gives a set two skeletons, both picked by `RigLibrary.PickForAnimation` (the rig with the same bone count whose frame-0 bind positions agree best; the score is the fraction within 2 cm):
  - the **clip skeleton**: `ClipData.Build`'s pick over all decodable animations (grouped by bone count, most common first). The clip file `mount://witcher3/clips/<set>.clips` has the names of this rig, and the animator matches clips to the body by name.
  - the **body skeleton**: `AnimLoader`'s pick over the first 24 usable animations (frame 0 of the first decodable one). The body model has the names of this rig.

  `CharacterAssembler.PrimaryBoneNames` gives the entity's rig names in rig order. A set is **listed** only when its clip skeleton has exactly those names in that order; a body candidate also needs its body skeleton to match. Other sets are left out and named in `info|problem`.

Geralt (`characters/player_entities/geralt/geralt_player.w2ent`), `char-show` (after the fix): rig man_base 94 bones; 15 parts, all skinned (underwear 2, torso+pendant, gloves, boots, head 3 meshes, hair 5 meshes), 0 hidden, 0 missing; 6 equipment entries all resolved (pants Body underwear 01, armor Body torso medalion, gloves Body palms 01, boots Body feet 01, head head_2, hair Preview Hair); 44 animation sets listed, all 94 bones (= rig); the scabbards set (12 bones, own rig) is no longer listed (problem line); 9 behavior slots. Body-type parts have 81 of 81 mesh bones in the rig; head/hair meshes only 1-9 because they skin onto their own head/hair skeletons (see open items).
Villager child (`prolog_child_boy`, `characters/npc_entities/crowd_npc/prolog_villager/prolog_child_boy.w2ent`): child_base 94 bones, 10 parts, 12 sets listed (all match). Nekker (`nekker_lvl1`): nekker_base 61 bones, 3 parts, 1 set (61 bones). Horse (`characters/npc_entities/animals/horse/player_horse.w2ent`): horse_base 89 bones, 4 parts (+3 equipment entries). Its only set, `horse_draft.w2anims` (87 bones by count), has clips built on `drowner_base` (87 bones, +68 names not on the horse rig), so it is now **not listed**: the horse has no animations in the prefab (it had no body before either). Earlier analysis (2026-11-07) found the horse set's first 87 bones agree with the rig's bind; the mismatch is in names, not only in the count.

## Body and animation mismatch: woman_work (2026-11-08) [V unless marked]
Symptom (live, 2026-11-07): a `temerian_woman` NPC rolled about 90 degrees with the pelvis at root height. Log: `Tw3Animator: 93 clip bones on a model with 94 bones, 6 not in the model`.
- **Observed**: the prefab body is `woman_movement` (94 bones, clip and body skeleton both `woman_base.w2rig`, names equal). `temerian_woman` lists `animations/woman/community/woman_work.w2anims` first among its woman_base sets; that set has 93 bones and idle clips (`woman_work_waitress_idle`, `woman_work_broom_idleEDd`, `woman_work_mug_idleEDd`). `Tw3Npcs.AnimateAsync` uses the first listed set with an idle clip, so the animator loaded the woman_work clip file.
- **Verified offline**: the clip file of `woman_work` (`clip-write`) names `hinge_triss.w2rig` (93 bones, `characters/models/main_npc/triss/model/hinge_triss.w2rig`). Its pick score is 0.22, so no rig fits that set well: the 93-bone sets (`woman_work`, `woman_dialog`) have **no good skeleton in the install** and the clip names are the best guess. The 6 names not in the body are exactly the animator's count: `l_boob`, `r_boob`, `hinge_medalion`, `hinge_l_collar`, `hinge_r_collar`, `Hips_AUX`.
- **93 vs 94 is not an extra root or a dummy bone**: `hinge_triss` has 87 names of `woman_base`, plus 6 hinge/dangle bones (breasts, medallion, collars, hip aux) that `woman_base` lacks; it lacks 7 of `woman_base`'s bones (`Reference`, `IK_r_foot`, `IK_l_foot`, `IK_pelvis`, `IK_r_hand`, `IK_l_hand`, `IK_torso3`). Net -1. So the clips drive 87 bones of the body, and the IK bones get no clip data.
- **Inferred, not seen in the engine**: the rolled pose comes from the IK/Reference bones staying at bind while the clip drives the rest (the root and pelvis then pose against the wrong targets). The chain up to "the animator loaded woman_work" is verified; the rolled pose itself is not.
- **Also found**: the same 93-bone clip rig is picked for `woman_dialog` (also 93 bones, `hinge_triss`). Before the fix, body choice used the bone count only: 29 entities picked a body whose AnimLoader skeleton had other names (`sparrow_base` 28, `q703` 1).

**Fix (Tw3.Core `CharacterAssembly.cs`, `CharacterLoader.cs`, one call in `NpcExport.cs`):**
- `AnimSets` lists only sets whose clip skeleton names equal the primary rig's (same names, same order). Dropped sets go to `info|problem` (`... not listed, its clips are built on <rig> (N bones, +names, -names)`). Missing sets stay listed, as before.
- `BodySetCandidates( a )` (was `( a, rigBones )`) keeps only sets whose body skeleton names equal the rig's, then ranks by locomotion as before.
- The loader's `info|rig` count comes from `PrimaryBoneNames`.
- A set's skeletons are computed once per assembler and cached (`SetInfo`). The first character of a given set now decodes that set's animations (see cost below).

**Sweep counts (`char-check`, a probe in `%TEMP%`, not in the repo; same 24,097 entities; 6,480 with a readable primary rig)**:

| | before | after |
|---|---|---|
| listed anim sets | 177,726 | 175,525 |
| listed sets whose clip count differs from the rig | 2,142 | 0 |
| listed sets with the same count but different names | 59 | 0 |
| entities listing a mismatched set | 872 | 0 |
| entities with a body chosen | 5,290 | 5,261 |
| bodies whose skeleton count differs from the rig | 0 | 0 |
| bodies whose skeleton names differ from the rig | 29 | 0 |
| entities with a rig but no body | 1,190 (152 with listed sets) | 1,219 (37 with listed sets) |

`char-sweep` after the fix (repo `Tw3.Tool`, built from a private copy): 24,097 entities in 275 s (54 s before the fix: the clip skeleton decodes each set's animations once), **0 assembly exceptions**, template does not load 0, unreadable 31 (chunk 0 not a CEntityTemplate; this run had no OOM). 6,480 resolve to a primary rig that parses (the older note of 6,416 was from a run with OOMs).

**Cost [V, measured once]**: the first assembly of `temerian_woman` takes 3.3 s (`RigLibrary` parses 417 rigs, and the clip picks decode every animation of its sets). The assembler is cached per bundle index, so later characters reuse it. This runs on the main thread inside the prefab load, so the first NPC of each set is a stall. Not fixed; a cheaper clip pick (decode only what the pick reads) is an open item.

## Sweep over all .w2ent [V] (`char-sweep`, 24,097 entities)
Current run (after the fix): see above. **0 exceptions**; template does not load: 0. 6,480 entities resolve to a primary rig that parses (CMovingPhysicalAgentComponent 5,327, CAnimatedComponent 992, CAnimDangleBufferComponent 143, CMovingAgentComponent 17, hinge 1; 377 distinct rigs, top: man_base 3,197, woman_base 619, trajectories_24 197, child_base 142, wild_hunt_base 118, ghoul_base 116, dwarf_base 108, drowner 82, gravehag_base 79, horse_base 75, wolf_base 71). 17,586 name no skeleton at all (item, body-part and prop templates; they have meshes but no rig, so they are not characters). 31 are reported "unreadable include chain". 21,449 have mesh parts, none with a missing mesh file; 5,298 have listed animation sets (175,525 refs, 0 missing files); 18 have default equipment (58 items, 53 resolve to an item entity; misses: 'Bread' has no equip_template, 'character 1', 'blue_hair' not in the tables).
Re-run: `Tw3.Tool char-sweep [path prefix]`. The body/anim counts above need the private `char-check` probe (not in the repo).

## The prefab [E]
Path: `mount://witcher3/characters/<entity path without .w2ent>.prefab`, e.g. `mount://witcher3/characters/characters/player_entities/geralt/geralt_player.prefab` (the doubled `characters` is the prefix plus the depot path). Registered for every `.w2ent` (lazy, `DeveloperOnly`); debug switch `nochars` in `%TEMP%\tw3_groups.txt` leaves them out. Load with `PrefabFile.Load( path )` and `GameObject.Clone` at the origin (like the placement prefabs).
Root `tw3_character`, children:
- `body`: `SkinnedModelRenderer` on the animation model `mount://witcher3/<animset>.vmdl` (first listed set of the primary component whose body skeleton has the rig's bone names in order; `AnimLoader` builds the rig skeleton and up to 24 animations). Absent when no set fits (horses).
- one child per visible, non-bone-slot part: `SkinnedModelRenderer` with `Model` = the part's `.vmdl`, `BoneMergeTarget` = `body`.
- `anim|<component>|<set path>` children: every listed animation set (clip skeleton equal to the rig's; see above). To play: `Model.Load( "mount://witcher3/<set path>.vmdl" )`, assign it to the body renderer, `Sequence.Name = <animation name>`. Only the first 24 animations of a set exist (AnimLoader limit).
- `info|rig|<path>|<bones>`, `info|appearance|..`, `info|bodyset|..`, `info|parts|..`, `info|problem|..` (includes the sets left out by the name check).
**[A/E] The `BoneMergeTarget` reference may not survive prefab serialization.** If a cloned character's parts do not follow the body, set it in game code: for each child except `body`, `renderer.BoneMergeTarget = body renderer`.

Game side ([A], not changed): `Tw3NpcSpawner` and `Tw3Npcs.cs` take the first `anim|` child with an idle clip, so with the fix they receive only sets that fit the body. No game-side change is needed for this fix. A stricter option would be for the game to skip `anim|` children whose name it cannot match, but the prefab already does that.

## Not done / open
- The 93-bone sets (`woman_work`, `woman_dialog`, and their hinge_triss clips) have no matching skeleton in the install (best pick score 0.22). Their animations are not played on woman_base. Which rig they were authored for is open (`ves_collar` and `hinge_ciri_young` also have 93 bones; the picker preferred `hinge_triss`).
- Head and hair meshes skin to the head/hair skeletons (mimic and dyng rigs), not man_base: only the bones that exist in the body skeleton follow; the rest stay at bind. Facial animation, cloth (dyng) are not in.
- Horse: its only set is now left out (its clips are on `drowner_base`); the horse animations need the right set or a per-prefix rig (its 87 names vs 89).
- Behavior graphs are not interpreted: the game picks animations by name.
- Appearance choice in the prefab path (only the default appearance is built); coloring entries not applied; entities with no skeleton component (most item and body-part templates, 17.6k) give a static-or-empty character.
- The first assembly of a set decodes its animations on the main thread (3.3 s for the first `temerian_woman`); a cheaper pick is open.
- Nothing here was run in the engine. The rolled-pose cause is inferred (see above).

## Deploy and test (user steps)
1. Close nothing else; in the editor-locked folder rename `D:\Games\Steam\steamapps\common\sbox\mount\witcher3\witcher3.dll` to `witcher3.dll.old` (see `ENGINE_NOTES.md`), build `dotnet build Sandbox.Mounting.Witcher3 -c Release` (DeployToSbox default true), restart the editor, `open_scene scenes/minimal.scene`.
2. In play mode: `PrefabFile.Load( "mount://witcher3/characters/characters/player_entities/geralt/geralt_player.prefab" )`, clone at the origin; expect the log line `character ...: rig ...man_base.w2rig, body <set>, 15 parts, 0 failed`.
3. Check the body is posed (not T-pose), parts follow it, and play `locomotion_walk_cycle_fast_forward` from `animations/man/movement/man_geralt_movement`.
4. For the woman: spawn `temerian_woman` from its prefab. Expect `info|problem|...woman_work.w2anims: not listed` and no `93 clip bones` warning from `Tw3Animator`; the body should now be upright under the idle from `woman_movement`. Not yet seen in the engine.
