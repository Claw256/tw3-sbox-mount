# The Witcher 3 mount for s&box

A local-only game mount that lets s&box load the player's own *The Witcher 3: Wild Hunt — Remastered* assets (Steam app 292030) by converting them at runtime in pure C#.
It reads the install in place and stores nothing. Goal: textures, models, sounds, the world, NPCs and a playable Geralt, in stages.

## Status (2026-10-05)
| Phase | State |
|---|---|
| 1. Archives (bundles) | **Done, verified.** All 365,866 entries across 31 bundles decompress and match their CRC32. |
| 2. Textures | **Done, verified live.** 26,358 textures: 2D, cube maps, texture arrays (mip 0, plus per-slice 2D textures with mips), and 872 `.xbm` with inline pixels. |
| 3. Sound | **Done, verified live** (never listened to). 26,933 sounds from loose `.wem` files and Wwise soundbanks: Vorbis, Opus and PTADPCM. |
| 4. CR2W meshes, models, materials | **Done except material polish.** Typed CR2W reader (0 failures over 52,302 files); static and skinned `.w2mesh` decoders; the mount registers 26,496 meshes (live sweep: 509 of 510 sampled load, the failure has no geometry) and draws them with the mount shader `tw3_standard` (textures, normal maps, alpha test, two-sided, alpha and additive blending, per-mesh bounds, LODs). Blended opacity is exact for only a few graphs (water, rivers, glow planes); extra material parameters (tint masks, detail normals, specular) are not done. |
| 5. Skinned meshes, rigs, animations | **In the engine, partly verified live.** Skinned parts spawn with real skeletons (rig chosen by bone coverage, hierarchy of missing bones from further rigs, bind from the mesh's inverse binds); a `.w2anims` set becomes a skeleton-plus-animations model and one walk cycle plays on it with parts bone-merged (engine bone positions match the offline pose to 4 digits). Open: face and cloth animation, entities (`.w2ent`) for proper rigs and part lists, the animation decode gaps, interpolation. |
| 6. World (terrain, layers, foliage, collision) | **Terrain is in the engine; the rest is decoded offline only. END GOAL: import the entire game map.** White Orchard's 256 terrain tiles (2 x 2 km) load as world-space models in 1.5 s and are splatted with the world's real ground textures through the game's own control-map layout (decoded from its pixel shader; looks plausible, brightness, normals and exact blending unverified). Decoded offline: world definitions, layer tree, `.w2l` entities and packed static objects (1.49 M), `.flyr` foliage cells (21 M instances), terrain tiles. Not done: placing objects, vegetation (`.srt`), water, sky, collision, streaming, the other worlds. |
| 7. Geralt gameplay | Not started. |

Details and the plan: `C:\Users\Rexami\.claude\plans\i-want-to-create-crispy-reef.md`.

## Layout
```
tw3_mount\
  Sandbox.Mounting.Witcher3\   the mount (assembly "witcher3"); deploys to the s&box install on build
  Tw3.Core\                    pure format code, no s&box dependency; compiled into the mount as LINKED SOURCE
    Archive\                   bundles, texture.cache, soundspc.cache, DDS, texture layout, banks
    Audio\                     Wwise Vorbis -> Ogg, Wwise Opus, PTADPCM, downmix, codebook library
    CR2W\  Formats\            CR2W container and typed property reader; .xbm, BC1-BC5 decoders, .w2mesh (static and skinned), .w2rig, .w2anims
    ThirdParty\Concentus\      vendored C# Opus decoder (BSD-3-style licence in that folder)
  Tw3.Tool\                    offline dev CLI (scans, sweeps, validators)
  tw3_editor_test\             s&box project used for live testing; Code\Tw3Probe.cs has the console probe commands
  docs\                        FORMATS, ENGINE_NOTES, TOOLS, TESTING
  THIRD_PARTY.md               licences and what was referenced
```

## Build and install
Requires .NET 10 SDK and the installed s&box at `D:\Games\Steam\steamapps\common\sbox\` (override with `-p:SboxDir=...`). The Witcher 3 must be installed at `D:\Games\Steam\steamapps\common\The Witcher 3\` (found through Steam by app id at runtime).
```
dotnet build Sandbox.Mounting.Witcher3 -c Release                      # builds and deploys to ...\sbox\mount\witcher3\
dotnet build Sandbox.Mounting.Witcher3 -c Release -p:DeployToSbox=false  # build only
```
The mount appears in s&box under Mounts as "The Witcher 3". Assets are addressed as `mount://witcher3/<original path><engine extension>`, for example
`mount://witcher3/environment/terrain_surroundings/common/textures/cave_single_rocks.xbm.vtex` or `mount://witcher3/sounds/combat/<id>.wem.vsnd`.
Sounds are grouped by bank (`sounds/<bank>/<id>.wem`) or `sounds/loose/<id>.wem`, because the game ships no name table for audio.
If the editor is running it locks the DLL; see the rename trick in [docs/ENGINE_NOTES.md](docs/ENGINE_NOTES.md).

## Where to read next
- [docs/FORMATS.md](docs/FORMATS.md): every file format, with how it was verified.
- [docs/ENGINE_NOTES.md](docs/ENGINE_NOTES.md): how mounts load, deploy tricks, and the engine quirks found.
- [docs/TESTING.md](docs/TESTING.md): the live test battery and the offline validation recipes.
- [docs/TOOLS.md](docs/TOOLS.md): every `Tw3.Tool` command and probe command.
- [THIRD_PARTY.md](THIRD_PARTY.md): licences. **Rule: clean-room from verified layouts; GPL tools are reading only.**

## Known limits
Texture arrays upload without mips (installed engine quirk); the mount also serves every array slice as its own 2D texture with mips (`<array>.slice<n>`). 4/6-channel Opus is downmixed to stereo. BC7/BC6H cube maps would not load (none exist). Audio was verified by decoders and ffmpeg, not by ear; PTADPCM has no independent reference.
The editor Asset Browser's Mounts section has not been checked by eye. The mount's code cannot be reloaded in the editor (deploy, then restart it). Blended materials (water, glass, effects) only partly match the game: the exact opacity formulas are recovered from the game's compiled shaders (see docs/FORMATS.md) but reproduced for about 20% of the meshes that use them. Faces and cloth do not animate.
