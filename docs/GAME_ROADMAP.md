# Game roadmap: from asset mount to a playable Witcher 3

Written 2026-11-07 from three read-only audits (mount code, the install, the engine source). Facts below are from file listings, docs and source reading; nothing here was run in the engine this session (the sbox MCP was not connected).

## Architecture
- **Mount** (`witcher3.dll`, trusted, this repo): assets and decoded data only.
- **Game project** `thewitcher3` (`C:\Users\Rexami\Documents\S&box Projects\thewitcher3\`, whitelisted code, separate folder): all gameplay. It loads `mount://witcher3/...` resources; the mount is enabled through `Mounts` in its `.sbproj`.
- **Tw3.Tool**: offline decoders first, then deploy and test live.
- Game logic is re-implemented in C# from the data and from the shipped `.ws` sources as a behavioural reference (clean-room: read, do not transliterate).

## Status of the mount
| Area | State |
|---|---|
| Archives, textures | In engine, verified. sRGB assumed. |
| Audio | Loads, never listened to. PTADPCM unverifiable. |
| Static meshes, materials | In engine. 148 generated shaders compile. Lighting emulation, blended opacity open. |
| Skinned meshes, rigs, animation | In engine, one walk cycle verified. No facial/cloth animation, no entity-to-character assembly. |
| Terrain | In engine (256 tiles, splatting), renders dark, no collision, no streaming. |
| Placement | 9,481-object village spawn works; 22.5 s and 5,189 draw calls, no instancing. |
| Vegetation, sky, weather, water, lights | Offline only or missing; no SpeedTree geometry. |
| Collision | Visual-mesh triangles only; `collision.cache` undecoded. |
| Gameplay | None. |

## What the install contains
59 GB in `content\content0`, 31 bundles; Hearts of Stone and Blood and Wine are merged in (`ep1`, `bob`, `blob`). 1,524 loose `.ws` sources (see `SCRIPTS.md`). 168 `.w2quest`, 873 `.w2phase`, 6,222 `.w2scene`, 2,514 `.w2comm`, 372 `.w2cutscene` (1.6 GB), 1,442 `.journal`, 24,097 `.w2ent`, 417 `.w2rig`, 448 `.w2anims`, 213 `.w2beh`, 389 `.w2behtree`, 551 `.redcloth`, 460 XML and 153 CSV definition files, 10 worlds, 5,705 terrain tiles, 5,705 `.navtile`. English NPC voice is one 4.2 GB `enpc.w3speech` (other languages absent); 21 `.w3strings` files (XOR-keyed, undecoded). Movies are 20 `.usm` files. Input config in `bin\config\r4game\user_config_matrix\pc\`.

## Engine facts that shape the design
- A game can `Model.Load( "mount://..." )` and clone mount prefabs. A mount can only serve Model, Texture, Material, Sound, Scene, Prefab, Text/Binary, GameResource: no AnimationGraph, no Terrain.
- `PlayerController`, `NavMeshAgent` (tiled, on-demand), `SkinnedModelRenderer` with `UseAnimGraph = false` plus `SetBoneTransform`, `ModelCollider`, Razor UI exist. No world streaming exists; engine objects are created on the main thread.
- Unverified and to check first: whether runtime models from the mount carry physics geometry for `ModelCollider`; whether `VideoPlayer` takes `.usm`.

## Workstreams (dependency order)
- **W0 Debt:** commit the uncommitted work in buildable commits, refresh README, repoint the missing plan file, regression battery of probe commands, run the never-run terrain build, listen-test audio.
- **W1 World runtime:** async streamed cells, instancing, terrain and mesh colliders, `collision.cache`, sRGB and lighting, sky/time/weather from `.env`, SpeedTree, grass, water, lights.
- **W2 Characters:** `.w2ent` to rigged character, custom animation player (sampling, blending, root motion), mimic and cloth, `ANIM_GAPS.md`.
- **W3 Player:** Geralt controller (walk, run, dodge, roll, swim, climb, horse), camera, input from the config matrix, animation state machine from `.w2beh`.
- **W4 Logic from `.ws`:** combat, signs, stats, AI and behaviour trees, inventory, items and abilities, alchemy, skills, journal, fast travel, saves.
- **W5 Narrative:** `.w3strings`, voice-over, `.w2scene` and `.w2cutscene` playback, quest runtime from `.w2quest`, `.usm` movies.
- **W6 UI:** HUD, inventory, map, journal, dialog choices in Razor.
- **W7 Breadth:** Velen, Novigrad, Skellige, Kaer Morhen, the expansions, the full quest chain, polish, performance.

Milestone 1 is a White Orchard (`levels/prolog_village`) vertical slice: walk it as Geralt, NPCs, sword combat, one quest.

## Done 2026-11-07
- `Tw3.Tool script-survey` and `SCRIPTS.md` (names and counts only).
- Game project skeleton: `Tw3Units`, `Tw3WorldLoader` (budgeted streaming of terrain and placement prefabs), `Tw3Player` (PlayerController, third person), `Tw3Bootstrap` and `Tw3BootstrapSystem`. It compiles with `dotnet build`; **it has not been run in the engine**.
