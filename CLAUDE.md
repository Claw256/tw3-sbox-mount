# CLAUDE.md — The Witcher 3 mount for s&box

A local-only s&box game mount that converts the user's own Witcher 3 (Remastered, Steam app 292030) assets at runtime in pure C#. Read `README.md` first, then the doc you need under `docs\`.
The plan with phases and status is at `C:\Users\Rexami\.claude\plans\i-want-to-create-crispy-reef.md`. Phases 1-4 (archives, textures, sound, meshes and materials) are done apart from material polish; phase 5 (skinned meshes, rigs, animations) is decoded offline and not yet in the engine. **End goal: import the entire game map (terrain, placed objects, vegetation, water, sky, collision) from the install, starting with White Orchard** (phase 6; see the plan's "Remaining work", section E).

## Paths
- Mount source: this folder. Deploys to `D:\Games\Steam\steamapps\common\sbox\mount\witcher3\` on build (`DeployToSbox`).
- Installed s&box (the build we compile against and test in): `D:\Games\Steam\steamapps\common\sbox\` (build 26.10.02 as of 2026-10-03; it was 26.09.29 until then, and the mount, the `tw3_standard` shader_c built on 26.09.29 and the texture/model sweeps all still worked after the update).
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
Texture arrays have mip 0 only; Asset Browser Mounts section unchecked by eye; nothing listened to; PTADPCM unverifiable against a reference; a targeted sweep of all 778 R16F probe cubes was never run (5 sampled ones loaded on 26.10.02). Phase 4 (meshes): static and skinned (bind pose, no skeleton) meshes draw live through the mount's `tw3_standard` shader with textures, normal maps, per-mesh bounds, LOD switching (engine chooses by screen size), alpha test, two-sided and alpha/additive blending (`docs\TESTING.md`). Open: the opacity of blended materials is only a guess (the real expression is compiled DXIL in the game's shader caches, not in the data files; decompiling it is being investigated), the normal-map green channel direction is only judged by eye, extra material parameters (tint masks, detail normals, specular) and sRGB are not done.
Phase 5 (2026-10-02): skinned `.w2mesh` geometry, bone names and inverse bind matrices decode for all 6,730 (`skin-sweep`), all 417 `.w2rig` parse (`rig-sweep`, `rig-match`), `.w2anims` keyframes decode for 25,303 of 25,305 animations (`anim-verify`; 395 orientation tracks decode wrongly and 228 tracks have no data, see `docs\FORMATS.md`). Engine skeleton integration is not started (the builder has `AddBone` and `AnimationBuilder`, to be confirmed live); `SAppearanceAttachment` is still raw.
Dev note: the editor cannot unload a mount (the DLL is loaded once with `Assembly.LoadFile`), so every mount code change needs a deploy plus an editor restart; shader changes compile live in the test project. Custom shaders work only when the editor compiles them in a project and they ship as `.shader_c` with their `.shader` (`docs\ENGINE_NOTES.md`). Undecoded: `SAppearanceAttachment` arrays; the opacity and colour of most blended graphs (exact formulas are known for the 120 graphs meshes use, reproduced for about 20% of those meshes).
