# The Witcher 3 mount for s&box

A local-only game mount that lets s&box load the player's own *The Witcher 3: Wild Hunt — Remastered* assets (Steam app 292030) by converting them at runtime in pure C#.
It reads the install in place and stores nothing (other than a local `.shader_c` compile cache). Goal: textures, models, sounds, voice-over, runtime-compiled shaders, the world, NPCs, and a playable Geralt.

## Status (2026-11-29)
One-table feature view with how each item was verified: [docs/STATUS.md](docs/STATUS.md). Roadmap to a playable game: [docs/GAME_ROADMAP.md](docs/GAME_ROADMAP.md).

| Phase | State |
|---|---|
| 1. Archives (bundles) | **Done, verified.** All 365,866 entries across 31 bundles decompress and match their CRC32. |
| 2. Textures | **Done, verified live.** 26,358 textures: 2D, cube maps, texture arrays (mip 0, plus per-slice 2D textures with mips), and 872 `.xbm` with inline pixels. |
| 3. Sound, Audio Events & Voice-over | **Done, verified.** 26,933 sounds from loose `.wem` files and Wwise soundbanks (Vorbis, Opus, PTADPCM), lazy Wwise `HIRC`/`STID` bank & event-to-`.wem` resolution (`AudioEventLoader` at `data/audio/banks.json` and `data/audio/events.json`), plus lazy voice-over from `enpc.w3speech` via `W3Speech` / `SpeechLoader` (`ResolveChild` at `mount://witcher3/speech/en/<stringId>.vsnd`). |
| 4. CR2W meshes, models, runtime shaders | **Done; 100% real TW3 DXIL shader coverage.** Typed CR2W reader (0 failures over 52,302 files); static and skinned `.w2mesh` decoders (26,496 meshes, including stream-3 `COLOR0` + `UV1`). Shaders are disassembled in-process from the game's DXIL cache via `DxcDisassembler` (`dxcompiler.dll`), translated by `ShaderGenerator` (`RuntimeShaderBridge`, `tw3gen-v4`, no 250-line cap or `*_det_dissolve*` redirect; `SV_Target2` F0 -> `m.Metalness` + metallic `m.Albedo`, `SV_Target0.w` -> `m.Transmission`, real `SV_IsFrontFace` via `i.face`, forward `alphaFallback`, unused `StaticCombo` pruning), and compiled at runtime via `RuntimeShaderCache` (`Shader.CompileAsync` + `EnsureCacheLoadedAsync()` + local `.shader_c` cache: `56/56` `.shader_c`, `0` `.failed`; offline `dxc` `30/30` core + `120/120` sweep pass). Async prewarm manifests served by `ShaderPrewarmLoader` (`data/prewarm/<world>.json`, `witcher3_shader_progress`, `witcher3_prewarm_status`). |
| 5. Skinned meshes, rigs, native animations, facial/lipsync, mounts, weapons | **In the engine.** Skinned meshes + `.w2ent` character/creature/mount prefabs (`CharacterLoader`) with `PartAttach.Bone` rigid socket parenting, `@appearance` variants, and Roach/boats; native s&box animation mounting via `NativeAnimLoader` (`.w2rig` -> `ResourceType.AnimationSkeleton` `.skel`, `.w2anims` -> `ResourceType.AnimationClip` `.anim` via `ResolveChild` with no clip cap), binary clip data (`ClipDataLoader`), `.w2animev`/`CExtAnimEvent` tracks (320,357 events via `AnimEventsLoader`), `.w3fac` facial rigs (301) + `.w3speech` lipsync (64,709 via `FacialLoader`), and native s&box mount weapons (`~557` weapons + `~57` combat items via `WeaponLoader` using `BaseCombatWeapon` / `BaseInventoryItem` / `PrefabBuilder`). |
| 6. World (terrain, nav, placement, foliage, grass, water, sky, lights, particles, collision) | **In the engine (all 10 worlds supported).** Terrain tiles (`TerrainLoader`) with automatic >15-slot quadrant splitting across all 10 worlds, `.navtile` + native s&box `NavMesh` bridge (`NavData` at `data/nav/<world>/<tile>.json`), object placement + instancing (`WorldPlacementLoader`, `PlacementInstancing`), SpeedTree trees (`SrtLoader`, `FoliageLoader` — `SrtCardMode.Cross` default, `g_fl_VarianceOffset = 1f`, `SrtVertexProperty.AmbientOcclusion` + `g_fl_VertexAoStrength` across all 4,044 draw calls), `.flyr` grass (`GrassExport`/`GrassLoader`), water planes & local water shapes (`WaterExport`/`WaterLoader`), runtime-compiled water/sky/cloud materials (`SkyMaterialLoader`), placed lights (`LightLoader`), `.w2p` particles (3,797 via `ParticleLoader`), NPC spawns (`NpcLoader`), and `collision.cache` physics shapes (`CacheCollision`) + collision surface tags (57 materials / 10,372 meshes via `SurfaceLoader`). |
| 7. Gameplay data & `thewitcher3` game project | **In progress.** Mount serves lazy JSON under `mount://witcher3/data/...` (items, abilities, levels, loot, recipes, rewards, `.w3strings` buckets, `.w2quest`/`.w2phase`, `.w2scene`, `.journal`, interactive world entities via `InteractablesLoader`, community schedules via `CommunityLoader`, audio events, nav tiles, particles, facial/lipsync, anim events, collision surfaces, env, lights, NPCs, foliage, grass, water). Separate gameplay project `D:\Documents_Moved\s&box projects\thewitcher3` wires world streaming, Geralt movement/combat/inventory/saves, dialogue, and White Orchard quests. |

## Two projects
This repo is the mount only (assets, runtime shader compilation, and decoded gameplay data). Gameplay lives in a second s&box project, `D:\Documents_Moved\s&box projects\thewitcher3`, which loads `mount://witcher3/...`.
Live testing goes through the `sbox-cli` MCP bridge (`--connect`) against the installed s&box `26.11.24a` named pipe. See [docs/STATUS.md](docs/STATUS.md).

## Layout
```
tw3_mount\
  Sandbox.Mounting.Witcher3\   the mount (package.local.witcher3.dll, AssemblyMetadata "Ident"="local.witcher3"); deploys to ...\sbox\mounts\Witcher3\
    RuntimeShaderCache.cs      Shader.CompileAsync, EnsureCacheLoadedAsync(), local .shader_c cache, witcher3_shader_progress
    RuntimeShaderBridge.cs     in-process DXIL -> HLSL/s&box shader bridge (tw3gen-v4, 100% coverage)
    ShaderPrewarmLoader.cs     async prewarm manifests (data/prewarm/<world>.json + core.json, witcher3_prewarm_status)
    SkyMaterialLoader.cs       runtime-compiled water, sky, and cloud materials
    WaterLoader.cs             data/water/<world>.json
    GrassLoader.cs             data/grass/<world>.json
    NativeAnimLoader.cs        native .skel skeletons and ResolveChild .anim clips
    SpeechLoader.cs            lazy enpc.w3speech ResolveChild voice-over loader
    AudioEventLoader.cs        lazy Wwise HIRC/STID bank & event-to-.wem index (data/audio/*.json)
    InteractablesLoader.cs     interactive world entities per world (data/interactables/<world>.json)
    CommunityLoader.cs         community spawn tables & NPC schedules (data/communities/<world>.json)
    NavLoader.cs               lazy .navtile geometry + native s&box NavMesh bridge (data/nav/<world>/*)
    ParticleLoader.cs          lazy .w2p particle definitions (3,797 systems at data/particles/*)
    FacialLoader.cs            lazy .w3fac facial rigs (301) & .w3speech lipsync (64,709) at data/facial/* & data/lipsync/*
    AnimEventsLoader.cs        lazy .w2animev / CExtAnimEvent tracks (320,357 events at data/animevents/*)
    SurfaceLoader.cs           lazy collision.cache surface tags (57 materials / 10,372 meshes at data/collision/surfaces.json)
    WeaponLoader.cs            native s&box mount weapons (~557) & combat items (~57) via BaseCombatWeapon / BaseInventoryItem / PrefabBuilder
    MeshLoader.cs, TerrainLoader.cs, SrtLoader.cs, FoliageLoader.cs, WorldPlacementLoader.cs, CharacterLoader.cs, DataLoader.cs, ...
  Tw3.Core\                    pure format code, no s&box dependency; compiled into the mount as LINKED SOURCE
    Archive\                   bundles, texture.cache, soundspc.cache, collision.cache, W3Speech (enpc.w3speech), DDS, banks
    Audio\                     Wwise Vorbis -> Ogg, Wwise Opus, PTADPCM, downmix, codebook library
    CR2W\  Formats\            CR2W container and typed property reader; .xbm, .w2mesh, .w2rig, .w2anims, terrain, world/layers, .w2ent, foliage/.srt, GrassExport, WaterExport, .env, .w3strings, .w2quest, .w2scene, .journal
    ShaderGen\                 in-process DxcDisassembler (dxcompiler.dll P/Invoke)
    ThirdParty\Concentus\      vendored C# Opus decoder (BSD-3-style licence in that folder)
  Tw3.Tool\                    offline dev CLI (scans, sweeps, validators, ShaderGen emitter)
  tw3_editor_test\             s&box project used for live testing; Code\Tw3Probe.cs has the console probe commands
  docs\                        FORMATS, ENGINE_NOTES, TOOLS, TESTING, STATUS, ...
  THIRD_PARTY.md               licences and what was referenced
```

## Build and install
Requires .NET 10 SDK and installed s&box `26.11.24a` at `D:\Games\Steam\steamapps\common\sbox\` (override with `-p:SboxDir=...`). The Witcher 3 must be installed via Steam (app 292030, discovered through `InitializeContext.GetFileSystem( 292030 )`).
```
dotnet build Sandbox.Mounting.Witcher3 -c Release                      # builds and deploys to ...\sbox\mounts\Witcher3\package.local.witcher3.dll
dotnet build Sandbox.Mounting.Witcher3 -c Release -p:DeployToSbox=false  # build only
```
The mount appears in s&box under Mounts as "The Witcher 3". Assets are addressed as `mount://witcher3/<path><engine extension>`, for example:
- `mount://witcher3/environment/terrain_surroundings/common/textures/cave_single_rocks.xbm.vtex`
- `mount://witcher3/sounds/combat/<id>.wem.vsnd`
- `mount://witcher3/speech/en/<stringId>.vsnd`
- `mount://witcher3/materials/sky/sky_layered.vmat`
- `mount://witcher3/animclips/<set>/<clip>.anim`

If the editor is running it locks the DLL; rename `package.local.witcher3.dll` to `.old`, rebuild, and restart the editor (see [docs/ENGINE_NOTES.md](docs/ENGINE_NOTES.md)).

## Where to read next
- [docs/STATUS.md](docs/STATUS.md): feature status table (state, how verified, key file).
- [docs/FORMATS.md](docs/FORMATS.md): every file format, with how it was verified.
- [docs/ENGINE_NOTES.md](docs/ENGINE_NOTES.md): how mounts load, deploy tricks, and engine quirks.
- [docs/TESTING.md](docs/TESTING.md): the live test battery and offline validation recipes.
- [docs/TOOLS.md](docs/TOOLS.md): every `Tw3.Tool` command and probe command.
- [docs/GAME_ROADMAP.md](docs/GAME_ROADMAP.md): path to a playable game.
- [THIRD_PARTY.md](THIRD_PARTY.md): licences. **Rule: clean-room from verified layouts; GPL tools are reading only.**

## Known limits
Texture arrays upload without mips (installed engine quirk); the mount also serves every array slice as its own 2D texture with mips (`<array>.slice<n>`). 4/6-channel Opus is downmixed to stereo. Mount code cannot be reloaded in the editor without a restart. Faces and cloth do not animate yet; streaming of worlds beyond White Orchard (`prolog_village`) is still open.
