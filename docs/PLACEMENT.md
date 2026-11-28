# Placement: .w2ent templates and world object placement (workstream S1 findings)

Merged into the repo (originally produced in the workstream's private copy `C:\Users\Rexami\AppData\Local\Temp\s1_work`). Final status below (UPDATE 2).

## Files created / changed in the copy
- `Tw3.Core/Formats/W2Entity.cs` (new): `EntityTemplate.Parse`, records `EntitySlot`, `EntityOverride`, `EntityAppearance`, `EntityColoring`, `ColorShift`, `EntityAttachment`, `EntityComponent`, `ComponentResource`, `AppearanceAttachment`, `StreamedAttachment`.
- `Tw3.Tool/EntityProbe.cs` (new): `entity-sweep` plus scratch commands (`entity-missing`, `entity-other`, `entity-aa`; to be removed/merged at the end).
- `Tw3.Tool/Program.cs`: ONLY locally edited to add the dispatch line (not to be copied; lead adds it): `if ( command.StartsWith( "entity-" ) ) return EntityProbe.Run( args );` after the `world-` line.
- Not yet changed: `W2Layer.cs`, `W2World.cs`, `WorldProbe.cs`.

## Verified by running code (all numbers from `Tw3.Tool entity-sweep`, whole install)
Baseline (`cr2w-sweep .w2ent`): 24,098 files parse, 0 failures, 1,131,000 chunks; only undecoded property type = `array:SAppearanceAttachment` (4,814 chunk occurrences).
After: `EntityTemplate.Parse` 24,098 parsed, 0 failed (213 s). Two bugs found on the way: 86 `streamedAttachments` blobs are CR2W version 152, which `Cr2wFile.Parse` cannot read (ArgumentOutOfRange), now caught, class left empty and `EmbeddedVersion` kept; (stream buffers: 0 unreadable).

### Layout facts
- Chunk 0 `CEntityTemplate`; props: `includes` (handles to base .w2ent, 9,605 templates), `overrides` (SEntityTemplateOverride: componentName, className, overriddenProperties), `entityClass`, `entityObject` (ptr, chunk id+1 of the CEntity or subclass), `appearances` (CEntityAppearance: name, includedTemplates (handles to .w2ent part templates), collapsedComponents, voicetag, usesRobe, wasIncluded; 7,340 templates have some), `usedAppearances`, `slots` (EntitySlot: name, componentName, boneName, transform, wasIncluded, freeRotation...), `templateParams` (ptrs, class names only), `coloringEntries` (appearance, componentName, colorShift1/2 {hue,saturation,luminance}), `streamedAttachments` (parentName/Class, childName/Class, data = embedded CR2W holding the attachment object), `bodyParts`, `voicetagAppearances`, `cookedEffects`, `flatCompiledData`.
- All 24,098 include/appearance template paths exist in the bundles (0 missing).
- `flatCompiledData` is a CR2W copy of the entity subtree (13,333 + 1,443 files identical to the main chunk list after chunk 0; 1,053 + 8,269 are smaller, because AI/param chunks are dropped); it adds nothing, ignored. It never contains included templates' components.
- Components: chunks whose parent id = entity chunk id (18,476 CMeshComponent chunks, all under the entity), plus chunks of the entity's `streamingDataBuffer` (embedded CR2W with its own import table, parent ids 0; 9,882 templates; 65,039 streamed components: CStaticMeshComponent 31,504, CMeshComponent 23,508, CDecalComponent 2,994, CRigidMeshComponent 1,709, CInteractionComponent 1,331, CDimmerComponent 842, CSoundEmitterComponent 838, CFlareComponent 509, CMaterialInstance 502, CClothComponent 369, CDynamicFoliageComponent 282, CDestructionSystemComponent 198, ...). Total components 190,588; unreadable 0.
- Mesh components: `mesh` handle (import), optional `transform` (EngineTransform, same rule as layers; present on ~1,100 CMeshComponent, 172 static, 48 rigid), `transformParent` ptr to an attachment chunk, `drawableFlags`, `lightChannels`, `forceLODLevel` (33). CClothComponent: `resource` (apex). CMorphedMeshComponent: morphSource/morphTarget. No per-instance material override property exists on mesh components (materials come from the .w2mesh itself); CMaterialInstance chunks occur only under CNormalBlendComponent (139), CFlareComponent (6), CMaterialOverrideComponent (1).
- Attachments: 25,790 attachment chunks, all read (CMeshSkinningAttachment 12,073, CHardAttachment 13,303 (8,088 with a slot: CSkeletonBoneSlot 7,936, CIndirectSlot 148), CAnimatedAttachment 289, CNormalBlendAttachment 121, CPhantomAttachment 4). Props: `parent`, `child` (ptr to components), `parentSlotName`, `parentSlot` (ptr to a CSkeletonBoneSlot with `boneIndex`, or CIndirectSlot), `relativeTransform` (EngineTransform, only 152 CHardAttachments). Attachment chunk's parent id = the parent node's chunk id.
- **Consistency check (run):** for 25,669 attachments the child component's `transformParent` points back to that attachment (0 components with a transformParent that is not an attachment chunk, 0 whose attachment names another child). The 121 exceptions are all `CNormalBlendAttachment` (face normal blending, not a transform attachment).
- Entity chunk trailer: 8 zero bytes, compressed count n, n u32 component chunk ids, then 2 bytes (meaning unknown, `00 00` in samples). Component trailers: u32 count, ids of attachment chunks, u32 count (unverified meaning; not needed, attachments are resolved via the attachment chunks).
- **SAppearanceAttachment arrays** (CAppearanceComponent.appearanceAttachments, array of {appearance : CName, attachments : array}): every element is a struct (parentClass, parentName, childClass, childName, u16 0), then a custom block: `u32 size (counts itself)`, `u8 1`, `u16 class name (CMeshSkinningAttachment / CAnimatedAttachment / CHardAttachment)`, the attachment object as a struct (leading byte, props, u16 0). Decoded 121,198 attachments in 4,806 files, every array ends exactly at its property end and every attachment has an object (0 failures). Pairs: CMovingPhysicalAgentComponent <- CMeshComponent 82,926; <- CMimicComponent 21,031; <- CAnimDangleComponent 11,329; CAnimatedComponent <- CMeshComponent 3,994; etc. Classes: CMeshSkinningAttachment 88,093, CAnimatedAttachment 33,081, CHardAttachment 15.
- Streamed attachment classes (template-level): CMovingPhysicalAgentComponent->CMeshComponent skinning 1,391; CRigidMeshComponent->CRigidMeshComponent hard 255; CDoorComponent->CRigidMeshComponent via CDoorAttachment_* 170; ...

## World layers (verified before, re-run): White Orchard `world-layer-sweep levels/prolog_village/`
1,534 layers parsed, 10,146 entities (3,295 with a template, 453 distinct, all present), 9,701 layer components (1,715 with a mesh handle, 1,691 embedded in streamingDataBuffer), 28,831 sector objects (28,166 with transform), 5,229 resource records (1,402 distinct), all hashes resolve to bundle paths. Entities without template (6,851) have components in the layer itself (CStaticMeshComponent embedded 1,042, CMeshComponent embedded 499, CClothComponent 445, CMergedMeshComponent 148, CDecalComponent 143, ...). Example: cemetery entities with CExplorationComponent have a type 1+2 sector pair at the same position holding their mesh.

## Open / not yet done (see end of file for later updates)
- Include/override resolution (`EntityLibrary`), appearance resolution, world-space chain of component -> attachment -> entity.
- Placement table (sector objects + entity templates), counts, terrain cross-check, `entity-inspect`, `entity-placements`.

---
# UPDATE 2 (milestone: resolution + placement table done and run)

## New code
- `W2Entity.cs`: `EntityLibrary` (cache + `Get`, `AllAppearances`, `Resolve( path, appearance )`), `ResolvedPart` (component, defining template, mesh, matrix to entity space, `BoneAttached`, `BrokenChain`, appearance). Rules: includes first (recursive, base first), own components next; a same-name, same-class component only replaces `mesh` / `transform` of the inherited one when the template's `overrides` lists that property; new names are added; an appearance ("*" = first offered, or a name) adds the components of its `includedTemplates`; parts whose name is the child of a CMeshSkinningAttachment / CAnimatedAttachment in the base entity's appearanceAttachments are flagged `BoneAttached`. Component chain: local * relativeTransform * EntitySlot transform (non-bone slots) * parent component chain; skinning/animated/bone-slot attachments set `BoneAttached` (rig pose needed). **These resolution rules are my reading of the data, not verified against the game's behaviour** (the structure checks above are verified; the override semantics are assumed).
- `W2Layer.cs`: `PlacementRow`, `PlacementSource`, `PlacementStats`, `PlacementTable.Build( layerPath, layer, library, pathOfHash, stats, appearance )`. Row matrix = 12 floats (3x3 rows with scale, row-vector, then translation), RED metres Z-up world; mount converts with (y, -x, z) * 39.37. Sector rows: matrix from the 3x3 at data offset 0 and translation at 36 (as in W2Layer's `SectorObject`); entity rows: `Combine( part.Matrix, entity.Transform.ToMatrix() )`.
- `Tw3.Tool/EntityProbe.cs` + `EntityPlacementReport.cs` (new), `WorldProbe.PathHashes` made `internal` (one-word change).
- `W2World.cs`: unchanged (nothing needed).

## Results, White Orchard (`entity-placements levels/prolog_village/prolog_village.w2w levels/prolog_village/`, 1 s)
- 1,534 layers, 0 failures; 631 distinct templates loaded (includes and appearance parts), 0 missing.
- 32,501 placement rows: sector type 1 = 14,960, type 2 = 10,050, type 3 (decal, .xbm) = 2,329, type 7 = 579, type 10 (particle, .w2p) = 248; template mesh components 2,620; layer-own mesh components 1,715.
- **Resolved vs unresolved:** all 29,924 mesh-like rows (sector 1/2/7 + entity mesh components) resolve to a .w2mesh path that exists in the bundles (1,947 distinct; 0 unresolved hashes; 0 missing templates); all 1,947 parse with `W2Mesh.Parse` (0 failures; 5,906 drawable chunks, 3,459 material refs, 85 skinned). Materials are the mesh's own (mesh components carry no material override).
- Entities: 10,146; 3,295 with a template, of which 1,464 resolve to at least one mesh and 1,831 have no mesh component (gameplay entities: interaction, inventory, action points, triggers, sound, waypoint). Non-mesh components skipped (counts): CInteractionComponent 4,634, CInventoryComponent 2,149, CActionPointComponent 1,535, CDynamicFoliageComponent 1,423, CSwitchableFoliageComponent 1,301, CExplorationComponent 1,048, CSoundEmitterComponent 947, CWayPointComponent 903, CDecalComponent 902, CSpawnPointComponent 634, CFocusActionComponent 611, CTriggerAreaComponent 514, CClothComponent 451, ... (cloth, decal, foliage, particle components are resources, not meshes: not yet rows).
- Bone-attached template rows 18 (characters with an appearance), broken attachment chains 0.
- **Double placement:** 1,283 of the 1,715 layer-own mesh components have a sector type 1/7 row with the same mesh within 5 cm of the same world position (i.e. the sector data already holds them: do not instance both); 0 of the 2,620 template rows do. The other 432 layer components have no sector twin at that tolerance (not investigated further: the position may differ by more than 5 cm, or the mesh may exist only as an entity component).
- **Terrain cross-check (verified by running code, heights from the stitched level-0 maps, column = +X, row = +Y):** sector type 1 without `distant_mountains`: 14,935 rows, median |dz| 0.62 m, 61.0 % within 1 m (reproduces the earlier ground truth exactly); type 7: 579, 0.54 m, 67.9 %; template mesh rows (not bone-attached): 2,602, 0.41 m, 68.4 % within 1 m, 90.0 % within 3 m; layer mesh components: 1,715, 0.28 m, 72.4 %; layer components with no sector twin: 432, 1.44 m, 41.2 %. So the entity transform composition (EngineTransform matrix, row-vector) puts template and layer components at ground height as well as the sector objects.
- Sector type 3/10 resolve to .xbm / .w2p paths (all 2,329 and 248 resolved); not instanced through templates.
- A TSV of the table can be written (third argument).

## Final sweep numbers (entity-sweep, whole install, 253 s)
24,098 parsed, 0 failed; 190,588 components (65,039 streamed); 25,790 attachments (25,669 consistent with the children's transformParent, 121 CNormalBlendAttachment exceptions); 121,198 appearance attachments decoded in 4,806 files; 86 streamedAttachments blobs are CR2W v152 (not readable by `Cr2wFile.Parse`; class unknown, counted); only undecoded property type left in `Properties` is the SAppearanceAttachment array (decoded separately).

## How to re-run
```
dotnet build Tw3.Tool -c Release
dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll entity-sweep                    (~4 min)
dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll entity-inspect <w2ent path> [appearance|*]
dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll entity-placements levels/prolog_village/prolog_village.w2w levels/prolog_village/ [out.tsv]
dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll world-layer-sweep levels/prolog_village/       (older check, unchanged)
```
Program.cs dispatch line to add (after the `world-` line): `if ( command.StartsWith( "entity-" ) ) return EntityProbe.Run( args );`

## Open / assumed
- Override and appearance semantics (see above) are assumed; appearance choice "*" (first) is arbitrary.
- Skinned characters: rows only flag `BoneAttached`; no pose. Slots on bones, `CIndirectSlot` (148) targets and `CNormalBlendAttachment` not applied.
- Cloth (CClothComponent apex resource), decals in templates, CDynamicFoliage/Switchable foliage, particles components and CMergedMeshComponent (layer, 148) not turned into rows. `.flyr` foliage and `.srt` SpeedTree not decoded.
- Sector type 2 meaning (collision twin) still inferred; type 2 rows are in the table (SectorType = 2) and should not be instanced as visuals.
- 432 layer mesh components without a sector twin and the entity-with-template/layer-component duplication rule need a look before instancing.
- Entity/component trailers (2 trailing bytes of entity trailer, component trailer u32s) not decoded; not needed.
- Not run: other worlds, winter twin (`prolog_village_winter` w2w path not found under that name), mount integration.

## Editor and blockout helper meshes (White Orchard grey panels)
Probe: a private copy of `Tw3.Tool` with a throwaway `helper-probe` command (not in the repo). `Tw3.Tool helper-probe [world]` on `levels/prolog_village/prolog_village.w2w`; plus `cr2w-dump` on the meshes and `world-layer` on the layers. Verified by running on the install:

- Rows (type 1 = rendered sector object; type 2 = collision twin, already skipped): `engine/meshes/editor/box.w2mesh` 163 type-1 (layers `road_to_beach/old_village`, `intro_battle/decay/temerian_destroyed_tents`, `sketch/buildings`, `bandit_camps/camp_1|2`, `eastern_woodsmen/assets`); `environment/architecture/human/blockout_box.w2mesh` 128 type-1 (30 layers, e.g. `village/invisible_collision` 36, `griffon_castle/exploration_objects` 30, `village/camp_redanian/officers_tent` 60 in a group hidden at start); `interior_window_distance_block.w2mesh` 3 type-1 (`village/tavern/interior`, also as entity components, which the loader already skips as duplicates of the sector rows).
- Sector object `Flags` byte is 0 for all 25,010 type-1/2 objects of White Orchard; `Param` equals the mesh's `autoHideDistance` (box 60, blockout 40, window 100), i.e. a draw distance. Neither says "not rendered".
- `CLayer` of `village/invisible_collision.w2l` has only `sectorData` and a name count: no visibility field, no entities (36 sector objects, each with a type-2 twin). Its name is the only layer-level hint.
- CMesh flags are `0x2000` on the box, the blockout box, the window block and ordinary meshes. No per-mesh render-disable found.
- Materials: box uses `pbr_std` with `engine/textures/editor/grey.xbm` and variance colour; blockout box has material handle -1 (no material instance at all). Both are editor-style primitives (1 m unit cubes, `useForShadowmesh` set).
- Initially hidden groups (world list) include `village\camp_redanian` (officers tent, 60), `village\buildings\building_d_destroyed` (10) and a burning windmill layer (2). The `skiphidden` switch covers those.

Conclusion: the data gives no flag that says these meshes are hidden in game, and no layer that is shown as visible architecture uses them as set dressing in a way that could be told apart. The rule rests on the editor paths and the grey/no-material primitives, so it is an inference, not a verified render flag. Rule implemented in `WorldPlacement.IsEditorHelper` (`WorldPlacementLoader.cs`): skip sector type-1 rows whose mesh starts with `engine/meshes/editor/`, ends with `/blockout_box.w2mesh`, or contains `interior_window_distance_block`; counted as `skipped: editor/blockout helper mesh`; switch `keephelpers` keeps them.
Counts removed for prolog_village: 294 (163 + 128 + 3). Type-2 twins were already skipped and the layer-component window rows were already skipped as sector duplicates, so neither adds to the count.
If a rendered visual later turns out to be a blockout (for example a placeholder that should be seen), check it with `keephelpers` and narrow the rule to that layer.

---
# Instancing (2026-11-13): repeated static meshes drawn instanced by the game

Live baseline (2026-10-19, TESTING.md): `tw3_place_spawn levels/prolog_village 150` = 12 tile prefabs, 9,481 objects, one GameObject + ModelRenderer each, 22.5 s spawn, 5,189 draw calls.

## Measured offline (`Tw3.Tool place-instancing prolog_village 4`, 1 s, verified by running code)
The table is the mount's own (`WorldPlacementWorld`, moved to Tw3.Core so the tool, the prefabs and the instance data share it), default switches:
- 17,340 objects placed, 14 outside the terrain square, 17,326 in 64 non-empty tiles (grid 16 x 16, tile 125 m, corner (-1000, -1000)). Skipped: 10,050 type-2 twins, 2,329 decals, 248 particles, 1,283 layer components duplicating a sector row, 544 exact duplicates, 516 editor/blockout helpers, 111 helper volumes, 62 entity proxies, 18 bone-attached.
- Sources of the tile objects: sector type 1 13,969, type 7 575, template components 2,353, layer components 429. Shadow proxies 148 (all in meshes placed once or a few times).
- Sharing: 1,564 distinct meshes; 526 are placed once, 1,038 are shared (16,800 objects). Objects per mesh: 1 = 526 meshes; 2-3 = 289 meshes / 702 objects; 4-7 = 269 / 1,401; 8-15 = 234 / 2,470; 16-31 = 119 / 2,522; 32-63 = 75 / 3,432; 64-127 = 39 / 3,268; 128+ = 13 / 3,005 (largest 498, median 3).
- Transforms (`PlacementTransform.ToEngine`): 14,067 plain (position + rotation + one scale, the three axis lengths within 0.1 %), **3,220 non-uniform scale** (max/min axis ratio median 1.22), 0 mirrored, 39 sheared.
- The 12 tiles `tw3_place_spawn ... 150` clones: **8,763 objects** with today's rules (the 2026-10-19 live count was 9,481; the difference is not explained by a run, most likely filters added since then: helpers, proxies, duplicates), 1,024 meshes, 6,917 plain, 1,818 non-uniform, 28 sheared.
- 60 of the candidate meshes are skinned (kept as prefabs); 0 headers failed to parse.

Split by threshold N (instanced = tile object with a plain transform whose mesh has >= N such objects in the world, header parses, not skinned):

| N | instanced meshes | instanced objects (all tiles) | prefab objects left (all tiles) | 150 m tiles: instanced / meshes / prefab left |
|---|---|---|---|---|
| 1 | 1,400 | 13,878 | 3,448 | 6,791 / 888 / 1,972 |
| 2 | 912 | 13,390 | 3,936 | 6,566 / 663 / 2,197 |
| **4** | **653** | **12,753** | **4,573** | **6,248 / 499 / 2,515** |
| 8 | 426 | 11,569 | 5,757 | 5,636 / 336 / 3,127 |
| 16 | 210 | 9,317 | 8,009 | 4,503 / 172 / 4,260 |
| 64 | 32 | 3,905 | 13,421 | 1,584 / 30 / 7,179 |

**Split rule (default N = 4, mount switch `placeinstmin=N`):** a tile object goes instanced when its mesh has at least 4 plain-transform objects in the world's tiles, the mesh header parses and it is not skinned, and its own transform is plain. Everything else (outside objects, non-uniform/mirrored/sheared, rare meshes, skinned) stays a prefab child. In the 150 m village tiles this moves 6,248 of 8,763 objects (71 %) out of the prefabs and leaves 2,515 GameObjects; the instanced objects become at most one draw per (model, LOD, material) per visible run of 64 m cells. Below 4 the gain per mesh is small (a judgement, not measured: an instanced batch of 2 or 3 still costs a draw per material and loses per-object culling). Non-uniform scale is the largest exclusion (3,220): an engine `Transform` carries a per-axis scale, but what the instanced path does with it is not verified, so they stay prefabs until a live check; then the stride could carry three scales.
Export with N = 4: 12,753 instances of 653 models in 272 cells, 940 KB, 38 ms; 587 models (11,267 instances) have a collision.cache entry; LODs per model 1: 261, 2: 291, 3: 95, 4: 6. Round trip: the axes rebuilt from (quaternion, scale) match the RED matrix rows to 3.7e-4 of the scale, positions to 3.4e-5 m.

## Data: `mount://witcher3/data/placement/<world>.json` (and `data/placement/index.json`)
Text, `DeveloperOnly`, built on first load from the same `WorldPlacementSet` as the tile prefabs (so an object is in exactly one of them when the split is on). Schema (version 1): `world`, `source`, `units`, `stride` (9), `minInstances`, `cellSize` (64 m in inches), `prefabsExclude` (true only with the mount switch `placeinstanced`), `models[]` { `path` (`<mesh>.w2mesh.vmdl`), `min`/`max` (mesh box, engine inches), `radius`, `collision` (collision.cache has a mesh entry), `shadowOnly` (merged shadow proxy), `instances`, `lods` (start distance per engine LOD in inches: the mesh's renderLODs value for each RED LOD the mount builds, `MeshLods.Levels`, the values MeshLoader passes to `WithLodDistance`) }, `cells[]` { `name` (`tile_R_x_C_c<x>_<y>`), `row`, `col`, `count`, `min`/`max` (world box of the instances), `i` (flat [model, x, y, z, qx, qy, qz, qw, scale]) }. The transform is exactly `WorldPlacement.ToEngine` (now `PlacementTransform.ToEngine` in Tw3.Core).

## Mount switches (%TEMP%\tw3_groups.txt)
- `placeinstanced`: the tile prefabs leave the instanced objects out (root name gains "N instanced"; the stats prefab gets an "instancing: ..." line) and the data says `prefabsExclude: true`. **Default off: prefabs unchanged until verified live.**
- `placeinstmin=N`: threshold (default 4).

## Game (`thewitcher3\Code`)
- `Tw3InstanceField` (new, `Tw3Instancing.cs`): the runtime extracted from `Tw3Foliage` (cell streaming, budgeted model loads, (model, LOD) batches published as immutable arrays to a `SceneCustomObject` that calls `Graphics.DrawModelInstanced` on render threads, frustum culling per cell, shadow passes, pooled static `ModelCollider`s near the player). Shadow-only batches draw in shadow passes only; a collider is made when the data says collision and the loaded model has physics parts. `Tw3Foliage` now uses it (behaviour unchanged apart from that collider condition).
- `Tw3PlacementInstances` (new): draws `data/placement/<world>.json` (draw radius 800 m, objects with a scaled radius under 1.5 m to 250 m, LOD by camera distance against `lods`). Mode `auto` draws only when `prefabsExclude` is true, so nothing is drawn twice. Console `tw3_place_inst on|off|auto|stats|radius|lod|shadows|cull|collision`. Added to every playing scene by `Tw3PlacementInstancesSystem`.
- `Tw3WorldLoader` (design check by reading code against the mount): stats grid line, tile prefab names and terrain model paths match the mount's registration and the live probes. Fixed: `outside.prefab` was never loaded (14 objects in White Orchard), terrain colliders are now `Static`, a grid cell without a terrain tile is skipped quietly. It stays the owner of terrain and non-instanced prefabs.

## To verify live (nothing of this has run in the engine)
1. Deploy the mount with `placeinstanced` in the switch file; `tw3_place_spawn levels/prolog_village 150`: expect about 2,515 objects (prefab root names show "N instanced"), spawn time and draw calls against the baseline.
2. Play the game scene: `tw3_place_inst stats` (12,753 instances, 653 models), meshes sit where the prefab copies were (spawn once with and once without the switch, compare screenshots), LOD switching, shadows, colliders near the player (walk into a fence or cart), frame time.
3. Without the switch: `tw3_place_inst` must report "not drawing" (auto), `on` must show doubled geometry (z-fighting) only.
4. Whether `DrawModelInstanced` honours a non-uniform `Transform.Scale` (would add 3,220 objects) and whether the instanced path takes the model's LOD 0 when given `lodLevel` 0 for every mesh.
