# Feature status (2026-11-29)

One table of what exists, how far it got, and how that was established. "Verified" means running code (a sweep, numeric comparison, or live engine run) confirmed it; "assumed" means a reading of data not yet checked live.

## Projects and tooling
- **This repo** (`tw3_mount`): the mount (`mounts\Witcher3\package.local.witcher3.dll`, `AssemblyMetadata("Ident", "local.witcher3")`), `Tw3.Core` (format code + in-process `DxcDisassembler`, linked into the mount), `Tw3.Tool` (offline CLI + `ShaderGen` emitter, [TOOLS.md](TOOLS.md)), and `tw3_editor_test` (live probes).
- **Gameplay project:** `D:\Documents_Moved\s&box projects\thewitcher3` (whitelisted game code consuming `mount://witcher3/...`). Implements world streaming, instanced foliage/grass/placement, water, sky/clouds, lights, NPCs, Geralt movement/combat/inventory/saves, voiced dialogue, and White Orchard quests.
- **Installed s&box & live bridge:** s&box `26.11.24a` at `D:\Games\Steam\steamapps\common\sbox\`. Mount uses `InitializeContext.GetFileSystem( 292030 )` (with `FileStream.Name` fallback for `ReadOnlyFileSystem`). Live testing uses the `sbox-cli` MCP server (`--connect` to the editor's named pipe).
- Mount code cannot be reloaded in the editor: rename `package.local.witcher3.dll` to `.old`, rebuild, and restart the editor ([ENGINE_NOTES.md](ENGINE_NOTES.md)).

## Table
| Category | State | Verified how | Key file |
|---|---|---|---|
| Archives (31 bundles, 365,866 entries) | Done | Every entry decompressed and matched CRC32 (`verify`). | `Tw3.Core\Archive\` |
| Textures (26,358: 2D, cube, array, inline `.xbm`) | In engine | Decoders compared with ffmpeg (BC1/BC3 max diff 1); live sweep and cube/array readback. Arrays upload mip-less (mount also serves per-slice 2D textures). | `Tw3.Core\Archive\`, `Witcher3Mount.cs` |
| Sound (26,933: Vorbis, Opus, PTADPCM) | In engine | Decoded and checked with ffmpeg; live load sweep. PTADPCM has no independent reference. | `Tw3.Core\Audio\` |
| Voice-over (`enpc.w3speech`) | In engine | Lazy `W3Speech` reader + `SpeechLoader` via `ResolveChild` (`mount://witcher3/speech/en/<stringId>.vsnd`), wired into `thewitcher3` dialogue. | `Tw3.Core\Archive\W3Speech.cs`, `SpeechLoader.cs` |
| CR2W reader | Done | 0 failures over 52,302 files (`cr2w-sweep`). | `Tw3.Core\CR2W\` |
| Runtime shader compilation (zero hand-written shaders) | In engine | In-process `DxcDisassembler` (`dxcompiler.dll`) + `RuntimeShaderBridge` (`ShaderGenerator`) + `RuntimeShaderCache` (`Shader.CompileAsync` + local `.shader_c` cache). Zero hand-written shaders shipped. | `Tw3.Core\ShaderGen\DxcDisassembler.cs`, `RuntimeShaderBridge.cs`, `RuntimeShaderCache.cs` |
| Static meshes and materials | In engine | Mesh sweep offline; live sample 509/510 load. Uses runtime-compiled DXIL graph shaders. | `MeshLoader.cs` |
| Skinned meshes, rigs, native animation | In engine | `NativeAnimLoader` mounts `.w2rig` as `ResourceType.AnimationSkeleton` (`.skel`) and `.w2anims` as `ResourceType.AnimationClip` (`animclips/<set>/<clip>.anim`) via `ResolveChild` (no clip cap); `ClipDataLoader` serves binary clip data; `CharacterLoader` builds `.w2ent` character prefabs. Facial/cloth animation open. | `NativeAnimLoader.cs`, `AnimLoader.cs`, `ClipDataLoader.cs`, `CharacterLoader.cs`, `Tw3.Core\Formats\SkeletonBuild.cs` |
| Terrain (256 tiles, White Orchard) | In engine | Orientation and height formula measured against 14,935 placed meshes. | `TerrainLoader.cs` |
| Object placement & instancing (White Orchard) | In engine | `WorldPlacementLoader` + `PlacementInstancing` (`data/placement/<world>.json`) + game `Tw3PlacementInstances`. | `WorldPlacementLoader.cs`, `PlacementInstancing.cs` |
| Vegetation: SpeedTree trees & `.flyr` grass | In engine | `.flyr` (16,616 files, 21M instances) and `.srt` (546/546) decoded. Trees via `SrtLoader` + `FoliageLoader` (`data/foliage/<world>.json`); grass via `GrassExport` + `GrassLoader` (`data/grass/<world>.json`) rendered instanced by `Tw3Foliage` / `Tw3Grass`. | `SrtLoader.cs`, `FoliageLoader.cs`, `GrassExport.cs`, `GrassLoader.cs` |
| Water | In engine | `WaterExport` + `WaterLoader` (`data/water/<world>.json` global tiles + local water shapes) + runtime-compiled `materials/water/transparent_reflective.vmat` and `water_flow.vmat` (`SkyMaterialLoader`), rendered by `Tw3Water`. | `WaterExport.cs`, `WaterLoader.cs`, `SkyMaterialLoader.cs` |
| Sky, clouds, environments (`.env`) | In engine | `EnvLoader` (`data/env/<world>.json`) + runtime-compiled `materials/sky/sky_layered.vmat`, `cloud_layer_thin.vmat`, `cloud_layer_storm.vmat` (`SkyMaterialLoader`), driven by `Tw3Environment` / `Tw3Sky`. | `EnvExport.cs`, `EnvSkyExport.cs`, `EnvLoader.cs`, `SkyMaterialLoader.cs` |
| Lights | In engine | `LightExport` + `LightLoader` (`data/lights/<world>.json`, 317 White Orchard records), spawned by `Tw3Lights`. | `LightExport.cs`, `LightLoader.cs` |
| Collision (`collision.cache`) | In engine | `ccache-sweep` passes on all 13,363 entries / 11,730 payloads; `CacheCollision` builds primitives, hulls, and static triangle meshes. | `CollisionCache.cs`, `CookedCollision.cs`, `CacheCollision.cs` |
| Localized text (`.w3strings`) | In engine | All 18 languages, 1,748,572 strings, 0 failures (`strings-sweep`), served in 1024-id buckets (`data/strings/<lang>/<bucket>.json`). | `W3Strings.cs`, `DataLoader.cs` |
| Gameplay data (defs, quests, scenes, journals) | In engine | Lazy JSON under `mount://witcher3/data/...`: items, abilities, levels, loot, recipes, rewards, `.w2quest`/`.w2phase`, `.w2scene`, `.journal` (0 parse failures across all files). | `DataLoader.cs`, `DataSerializers.cs`, `W2Quest.cs`, `W2Scene.cs`, `W2Journal.cs` |
| Gameplay (`thewitcher3` project) | In progress | World streaming, Geralt movement/combat/targeting/inventory/saves (`Tw3Save`/`Tw3Facts`), dialogue (`Tw3Dialogue`), White Orchard quests (`Tw3Quests`/`Tw3QuestSystem`), HUD. | `D:\Documents_Moved\s&box projects\thewitcher3\Code\` |
| Streaming beyond White Orchard | Open | `prolog_village` active; other worlds untouched. | — |
