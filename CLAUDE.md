# CLAUDE.md — The Witcher 3 mount for s&box

A local-only s&box game mount that converts the user's own Witcher 3 (Remastered, Steam app 292030) assets at runtime in pure C#. Read `README.md` first, then the doc you need under `docs\`.
The plan with phases and status is at `C:\Users\Rexami\.claude\plans\i-want-to-create-crispy-reef.md`. Phases 1-4 (archives, textures, sound, meshes and materials) are done apart from material polish; phase 5 (skinned meshes, rigs, animations) is decoded offline and not yet in the engine. **End goal: import the entire game map (terrain, placed objects, vegetation, water, sky, collision) from the install, starting with White Orchard** (phase 6; see the plan's "Remaining work", section E).

## Paths
- Mount source: this folder. Deploys to `D:\Games\Steam\steamapps\common\sbox\mount\witcher3\` on build (`DeployToSbox`).
- Installed s&box (the build we compile against and test in): `D:\Games\Steam\steamapps\common\sbox\` (build 26.11.10a as of 2026-11-13; it was 26.10.02 from 2026-10-03 and 26.09.29 before that, and the mount, the `tw3_standard` shader_c built on 26.09.29 and the texture/model sweeps all still worked after the 26.10.02 update).
- s&box public source (API reference only, **newer than the install**): `C:\Users\Rexami\Documents\s&box projects\sbox-public\`.
- Witcher 3 install: `D:\Games\Steam\steamapps\common\The Witcher 3\` (data in `content\content0\`).

## Rules that matter
1. **Verify before you build on it.** Every format layout so far was checked against the real files, and research summaries were wrong more than once (bundle header offsets, texture.cache section order, `.xbm` mip fields, texture format `0x10`, cube layout).
   Hex-dump a few files, sweep *all* files for consistency, and test in the live engine. Say plainly what was verified by running code and what was assumed.
2. **Clean-room.** Write new C# from verified layouts. GPL projects (WolvenKit-7, dingdio/Witcher3-Blender-Tools) are reading material only; never copy their code. Ported permissive code keeps its notice (`THIRD_PARTY.md`).
3. **No game assets in the repo or in the mount's output.** The mount reads the install in place. That includes extracted shader blobs and their disassembly: keep those in the scratchpad and record only findings (layouts, short formulas in prose) in the docs.
4. `Tw3.Core` is compiled into the mount as **linked source** (the mount loader resolves only `witcher3.dll`). It must build with `TreatWarningsAsErrors`, nullable enabled, no NuGet packages. Mount code runs trusted; probe code in `tw3_editor_test\Code\` runs under the s&box whitelist.
5. All engine object creation (Model, Texture, Material, SoundFile) happens on the main thread inside a `ResourceLoader.Load()`; decode lazily, never at mount time. Mount time reads only table of contents.
6. Style: tabs, spaces inside parentheses (`Foo( x )`), matching the existing files.
7. The editor locks `witcher3.dll`. Rename the loaded DLL to `.old` and rebuild to deploy, then ask the user to restart the editor (see `docs\ENGINE_NOTES.md`). Never kill the user's editor.
8. **Never save the test scene** (`tw3_editor_test`), and delete test objects you create. Don't edit `.claude\settings.local.json` or other config.
9. Report outcomes faithfully: if a test failed or a step was skipped, say so with the output. Don't claim audio was heard or UI was checked when it was not.

## Git
Local repo on `main`, no remote yet. The repo-local identity is the user's GitHub one (`Claw256 <31168189+Claw256@users.noreply.github.com>`); do not change it and do not use any other email.
Commit only when asked. Keep commits logical and in dependency order so each one builds (we check by building each commit in a temporary `git worktree`). End commit messages with the
`Co-Authored-By: Claude Sonnet 5.5 <noreply@anthropic.com>` trailer. `.gitignore` blocks game data (bundles, caches, wem, xbm and so on): never force-add any.

## Workflow
Offline first (`Tw3.Tool`, see `docs\TOOLS.md`), then deploy and test live through the sbox MCP (`docs\TESTING.md`). The sbox MCP server must be connected (`claude mcp add --transport http sbox http://127.0.0.1:7269/mcp`, then `/mcp`)
and the editor open with `tw3_editor_test`. Build `Tw3.Tool` from a private copy if a background agent may be running it.
Subagents are allowed and worked well for self-contained decoders (Opus, PTADPCM): give them exact file ownership and tell them not to deploy or touch git.

## Current open items
State at 2026-10-19 (details in `docs\TESTING.md`, `docs\ENGINE_NOTES.md`, the plan's progress notes, `NEXT_SESSION_PROMPT.md`):
- **Phase 5 in the engine:** skinned parts with rig skeletons, `.w2anims` as animation models, bone-merge, one walk cycle verified numerically and by eye (`AnimLoader`, `SkeletonBuild.cs`). Open: facial/cloth animation (mimic sets, physics bones), entities for the proper rig and part list, animation decode gaps (395 bad orientation tracks, 228 empty tracks, 24-bit positions), interpolation, root-motion handling is a rule inferred from numbers (root track held at bind, Trajectory subtracted).
- **Shader generator:** 148 generated shaders compile in the engine (0 errors), deployed with a 155-line registry (ship one made WITHOUT `all`, from the dir of gate-passing shaders); the mount reads it lazily on first material creation with a 15 s retry, so deploy order no longer matters (a changed DLL still needs an editor restart). White Orchard village spawns with 14,009 slots on generated shaders. Open: lighting emulation (P4), vertex/other probes, readback harness, DLSS blur question. `shader-gen-verify-all <dir>` needs the `.expr.json` directory.
- **Terrain (phase 6):** tiles as world-space models (`TerrainLoader.cs`), orientation and height formula measured against 14,935 placed meshes, splat shader `tw3_terrain.shader` with the control-map layout read from the game's pixel shader (base, overlay, slope threshold index, scale index) and per-tile ground slots (at most 15 per tile, ids remapped by texel-count closeness; the engine's per-draw slot table has a 64-bit mask, so 64 inputs crashed it; the 15-slot tiles drew without a crash on 2026-10-19, remap correctness unchecked). The last deployed build (per-texture slope softness) was never run; colour space, brightness, normal arrays, other `val`/`val2` parameters, collision, streaming and the other worlds are open. Offline decoders exist for world, layers, sector objects, foliage cells.
- **Still open from before:** texture arrays upload mip-less (the mount now also serves slices as 2D textures); Asset Browser Mounts section unchecked by eye; nothing listened to; PTADPCM unverifiable; the 778 R16F cubes sweep; blended-material opacity only exact for a few graphs; normal-map green channel by eye; extra material parameters and sRGB not done; `SAppearanceAttachment` raw.
- **Dev notes:** the editor cannot unload a mount (deploy = rename the DLL to `.old`, build, restart the editor; after a restart `open_scene scenes/minimal.scene` before `play_start`); shaders compile live in the test project and ship as `.shader_c` with their `.shader`; shader texture inputs must be material inputs (`CreateInputTexture2D`), `Attribute()` inputs are not settable from a mount; camera `ZFar` must be raised to see a whole world; `editor_camera_screenshot` shows the editor viewport, `camera_screenshot` the scene's main camera (object `Camera`); `run_csharp` (MCP) is the fastest way to move it or count materials.
