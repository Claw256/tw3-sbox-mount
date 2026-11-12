# Feature status (2026-11-07)

One table of what exists, how far it got and how that was established. Wording follows the audit in [GAME_ROADMAP.md](GAME_ROADMAP.md) and the per-area docs; nothing here was re-run for this page. "Verified" means a doc records that running code (a sweep, a numeric comparison or the live engine) confirmed it; "assumed" means a reading of data that nothing has checked.

## Projects and tooling
- **This repo** (`tw3_mount`): the mount (`witcher3.dll`), `Tw3.Core` (format code, linked into the mount), `Tw3.Tool` (offline CLI, [TOOLS.md](TOOLS.md)) and `tw3_editor_test` (live probes).
- **Second project, gameplay:** `C:\Users\Rexami\Documents\S&box Projects\thewitcher3` (whitelisted code, separate folder). It loads `mount://witcher3/...` and has a skeleton (`Tw3Units`, `Tw3WorldLoader`, `Tw3Player`, `Tw3Bootstrap`, `Tw3BootstrapSystem`) that compiles with `dotnet build`; per GAME_ROADMAP it **has not been run in the engine**.
- **Live testing bridge:** `C:\Users\Rexami\.claude\sbox-cli\sbox-cli.exe`, registered as the `sbox` MCP server with `--connect`. The old HTTP URL (`http://127.0.0.1:7269/mcp`, still named in CLAUDE.md and NEXT_SESSION_PROMPT.md) no longer works: the installed editor (engine 26.11.03a) exposes a named pipe. The tool names the bridge offers were not checked for this page; the editor must be open with `tw3_editor_test`.
- Mount code cannot be reloaded in the editor: rename the loaded `witcher3.dll` to `.old`, rebuild, restart the editor ([ENGINE_NOTES.md](ENGINE_NOTES.md)).

## Table
| Category | State | Verified how | Key file |
|---|---|---|---|
| Archives (31 bundles, 365,866 entries) | Done | Every entry decompressed and matched CRC32 (`verify`). | `Tw3.Core\Archive\` |
| Textures (26,358: 2D, cube, array, inline `.xbm`) | In engine | Decoders compared with ffmpeg (BC1/BC3 max difference 1); live sweep and cube/array readback. sRGB is assumed; arrays upload mip-less (mount also serves slices as 2D); 778 R16F cubes sweep open. | `Tw3.Core\Archive\`, `Witcher3Mount.cs` |
| Sound (26,933: Vorbis, Opus, PTADPCM) | Loads, never listened to | Decoded and checked with ffmpeg; live load sweep. PTADPCM has no independent reference. | `Tw3.Core\Audio\` |
| CR2W reader | Done | 0 failures over 52,302 files (`cr2w-sweep`). | `Tw3.Core\CR2W\` |
| Static meshes and materials | In engine, polish open | Mesh sweep offline, live sample 509 of 510 load. Blended opacity exact for only a few graphs; extra material parameters and sRGB not done. | `MeshLoader.cs` |
| Generated shaders (from the game's pixel shaders) | In engine | 148 compile with 0 errors; the village spawn uses them for 14,009 slots (TESTING.md). Lighting emulation, vertex and other probes, readback harness, DLSS blur question open. | `Tw3.Tool\ShaderGen\`, [SHADERGEN.md](SHADERGEN.md) |
| Skinned meshes, rigs, animation | In engine, one walk cycle | Engine bone positions match the offline pose to 4 digits; the cycle was also looked at. No facial or cloth animation, no entity-to-character assembly; decode gaps documented in [ANIM_GAPS.md](ANIM_GAPS.md). | `AnimLoader.cs`, `Tw3.Core\Formats\SkeletonBuild.cs` |
| Terrain (256 tiles, White Orchard) | In engine, renders dark | Orientation and height formula measured against 14,935 placed meshes (offline). Splat looked plausible by eye; brightness, colour space, normals, exact blending unverified. No collision, no streaming. | `TerrainLoader.cs`, `tw3_terrain.shader`, [TERRAIN_SLOTS.md](TERRAIN_SLOTS.md) |
| Object placement (White Orchard) | Spawns | Village spawn: 9,481 objects, 12 prefabs, 0 failed models, 22.5 s, 5,189 draw calls, no instancing (live). Entity override and appearance semantics are assumed; template and layer duplication rule open. Terrain cross-check offline. | `WorldPlacementLoader.cs`, `Tw3.Core\Formats\W2Entity.cs`, [PLACEMENT.md](PLACEMENT.md) |
| Entities (`.w2ent`) | Decoded offline | 24,098 templates parse, 0 failures. Resolution rules assumed. Bone-attached parts need a pose; not turned into characters. | `W2Entity.cs` |
| Vegetation: foliage cells, SpeedTree | Offline only | `.flyr`: 16,616 files, 21,054,060 instances, 0 failures. `.srt`: header and bounds only; geometry not decoded, so no trees. Yaw sign assumed. No grass scatter. | `W2Layer.cs`, `W2Vegetation.cs`, [S4_WORLD.md](S4_WORLD.md) |
| Sky, weather, environments (`.env`) | Offline only | Swept, per [S4_WORLD.md](S4_WORLD.md); not in the engine. Curve interpolation semantics open. | `W2Env.cs` |
| Water | Offline definitions; material profile on meshes | River/fountain materials tried live (translucent path works, not compared with the game). No water planes or standing-water height in the engine. | `W2Water.cs`, `MeshLoader.cs` |
| Lights | Missing | Not started per GAME_ROADMAP. | none |
| Collision | Missing | Visual-mesh triangles only; `collision.cache` (`CC3W` v11) undecoded. A hull-decomposition probe exists offline. Whether mount models carry physics for `ModelCollider` is unchecked. | `Tw3.Core\Formats\ConvexDecomposition.cs`, `Tw3.Tool\HullProbe.cs` |
| Streaming, other worlds | Not done | Only `prolog_village` placed; the other 9 worlds, winter twin and per-tile streaming untouched. | none |
| Localized text (`.w3strings`) | Decoded offline | All 18 files, 1,748,572 strings, 0 failures (`strings-sweep`). How the game gets the id key, the hash behind `keyHash` and that ids match script and entity data are not verified. | `Tw3.Core\Formats\W3Strings.cs`, FORMATS.md |
| WitcherScript sources | Surveyed (names and counts) | `script-survey`: 1,524 `.ws` files, 4,779 types, 17,898 functions (regex counts). Used as a behavioural reference only. | [SCRIPTS.md](SCRIPTS.md), `Tw3.Tool\ScriptSurvey.cs` |
| Gameplay specs (player, combat, signs, stats ...) | Written, not run | Read from scripts and data files; marks [R] read, [I] inferred, [N] native, [D] data. Nothing run in the engine. | [GAME_SYSTEMS.md](GAME_SYSTEMS.md) |
| Quests, scenes, definitions (`.w2quest`, XML/CSV) | Survey probes only | `quest-survey` and `defs-shape` exist; see TOOLS.md. No runtime. | `Tw3.Tool\QuestProbe.cs`, `DefsProbe.cs` |
| Voice-over, cutscenes, movies (`.usm`) | Not started | `enpc.w3speech` undecoded; `.w2cutscene` and `.usm` untouched. | none |
| Gameplay (player, combat, AI, UI, saves) | Not started in the mount | Game project skeleton exists, never run. | `thewitcher3` project |

## Stale pointers worth knowing
- CLAUDE.md and NEXT_SESSION_PROMPT.md still say the sbox MCP is the HTTP server on port 7269 and the build is 26.10.02; the editor is now 26.11.03a with a named pipe.
- The plan files named in CLAUDE.md under `C:\Users\Rexami\.claude\plans\` may be missing (GAME_ROADMAP W0 lists repointing them); copies of newer plans are in `plans\` in this repo.
- NEXT_SESSION_PROMPT.md describes the state at 2026-10-05 (terrain without placement).
