# Prompt for the next Claude Code session

Paste everything below the line into a fresh Claude Code session started in `C:\Users\Rexami\Documents\s&box projects\tw3_mount`.
Before starting, make sure the s&box editor is **restarted** (so it loads the current `witcher3.dll`) with `tw3_editor_test` open and the sbox MCP connected (`claude mcp add --transport http sbox http://127.0.0.1:7269/mcp` once, then `/mcp` in the session).

---

We are building a local-only s&box game mount for *The Witcher 3: Wild Hunt — Remastered* that converts the player's own game assets at runtime in pure C#. Phases 1-3 (bundles, textures, sound) are finished and verified live. **Phase 4 (static meshes, materials) is finished offline but has never been loaded in the engine.** You are starting by closing that, then doing **phase 5: skinned meshes, rigs and animations**.

**Read first, in this order** (short and current):
1. `CLAUDE.md` (rules and workflow) and `README.md` (status and layout) in this folder.
2. The plan: `C:\Users\Rexami\.claude\plans\i-want-to-create-crispy-reef.md` (phase 5 outline).
3. `docs\FORMATS.md` (the CR2W value rules, `.w2mesh` layout and the list of what is still unverified), `docs\ENGINE_NOTES.md`, `docs\TESTING.md`, `docs\TOOLS.md`.
Skim `Tw3.Core\CR2W\Cr2wValue.cs`, `Tw3.Core\Formats\W2Mesh.cs`, `Sandbox.Mounting.Witcher3\MeshLoader.cs` and `Tw3.Tool\Sweeps.cs` to match the style and see the tools you will extend.

**Environment:** installed s&box `D:\Games\Steam\steamapps\common\sbox\` (build 26.09.29, the build we compile against and test in); the public source `C:\Users\Rexami\Documents\s&box projects\sbox-public\` is an API reference only and is *newer* than the install (always confirm behaviour live); Witcher 3 at `D:\Games\Steam\steamapps\common\The Witcher 3\` (data in `content\content0\`). The mount builds to `...\sbox\mount\witcher3\witcher3.dll`. The editor locks that DLL: rename the loaded DLL to `witcher3.dll.old`, rebuild with deployment, then ask me to restart the editor. ffmpeg is at `C:\ProgramData\chocolatey\bin\ffmpeg.exe`. Build `Tw3.Tool` to a private output folder (`dotnet build Tw3.Tool -c Release -o "$TEMP/tw3tool"`) if an agent may be running it. There is no Python on this machine; edit files with the Edit/Write tools (multi-line `sed c\` mangles tabs).

**Rules (from CLAUDE.md, restated because they matter most):**
- Verify before you build on anything; earlier research summaries were wrong several times. Hex-dump real files, sweep *all* files of a type, then test live. State plainly what was verified by running code and what was assumed.
- Clean-room: write new C# from layouts you verified. GPL projects (WolvenKit-7, dingdio's Blender tools) are reading material only; never copy code. Keep notices for permissively licensed code (`THIRD_PARTY.md`).
- `Tw3.Core` is linked source in the mount: warning-free under `TreatWarningsAsErrors`, nullable on, no NuGet packages. Engine objects are created on the main thread inside `ResourceLoader.Load()`; decode lazily; mount time reads tables of contents only. Style: tabs, spaces inside parentheses.
- Never save the test scene, never kill my editor, never edit `.claude\settings.local.json`; delete test objects you create. No game assets in the repo. Commit only when I ask (identity and trailer rules are in CLAUDE.md).
- Subagents are fine for self-contained work (give exact file ownership, tell them not to deploy or touch git).

**Where phase 4 stands (from the docs):**
- Typed CR2W reader: 0 failures over all `.w2mesh`, `.w2mi`, `.w2mg` and `.w2ent`. Only `SAppearanceAttachment` arrays (4,814) are left raw.
- Static `.w2mesh`: 19,674 meshes pass every offline consistency check; ~4,300 position-only proxies load as plain geometry; 92 have no geometry. Geometry of a building, a fountain and a corpse was rendered offline and looks right. Measured winding: clockwise in RED space.
- `MeshLoader` registers all 26,496 `.w2mesh` as lazy `ResourceType.Model` (skinned ones register and throw `NotSupportedException` when loaded). It converts RED (Z-up, X right, Y forward, metres) to the engine (X forward, Y left, inches), builds one engine `Mesh` per chunk and every LOD, and maps `Diffuse`/`Normal` onto `shaders/complex.shader`.
- A dropped-in `.shader` does **not** compile in the retail install (tested), so materials use stock shaders.

**Your tasks, in order:**
1. **Close phase 4 live** (ask me to confirm the editor was restarted; check `read_console` for the `Registered ... .w2mesh models` line). With `play_start`, `tw3_model <path> [x y z yaw]`, `camera_screenshot`: show a prop, the Skellige building (`environment/architecture/human/skellige/hindarsfjall/herbarium_buildings/hindarsfjall_main_building.w2mesh`), the fountain (`.../wyzima_castle/wyzima_castle_fountain_passiflora.w2mesh`) and a position-only mesh. Check, and fix in `MeshLoader` where wrong: axis conversion, winding (flip indices if faces are inside-out), UV orientation, `Texture.Load` from inside a loader, stock-shader input names (`Color`, `Normal`, `Roughness`), normal-map channel layout (TW3 normals are BC1/BC3 with X/Y in two channels), one `Mesh` reused across several LODs, sRGB handling. Run `tw3_modelsweep` on a large sample (expect failures only for skinned meshes; read `logs\sbox-dev.log` for the real exceptions). Record results in `docs\TESTING.md`, ENGINE_NOTES quirks in `docs\ENGINE_NOTES.md`. Delete test objects afterwards.
2. **Skinned mesh geometry** (6,730 meshes, e.g. `characters/models/common/man_average/body/model/ag_01_ma__body_bandage_left.w2mesh`). Their chunks carry `vertexType` (`EMeshVertexType`), `numBonesPerVertex`, and `cookedData.bonePositions`; the `renderChunks` entry layout differs from the static one (see `docs\FORMATS.md`; the static decoder deliberately throws for these). Work out the entry layout, the extra skinning stream (bone ids and weights), and how bone indices map to the rig; validate offline (sweep all of them, render with `mesh-png`) before the engine.
3. **Rigs (`.w2rig`, 417 files):** bone names, parents, bind pose (CR2W property tree; use `cr2w-dump`/`cr2w-sweep`). Sweep all, check parents precede children and counts match the meshes' bone data.
4. **Animations (`.w2anims`, 449 files; `.w2cutscene`, `.w2rig` related):** the hard part. Unverified leads: bitwise-compressed per-bone streams with 48-bit packed quaternions. Start with a map of the container (animation sets, per-animation header, compression type) from real files; decode one small animation fully, check it numerically (bone rotation magnitudes, continuity between frames, loops) before generalizing.
5. **Engine integration:** `Model.Builder` skeleton (bones) and animation support in the installed build (check what exists live; the public source is newer), a skinned model of a man (body parts) with a rest pose, then one animation playing. Material mapping for characters (skin, hair `.w2mg` graphs) can start with diffuse/normal only.
6. **Entities (`.w2ent`) as the way to assemble a character:** components, appearances, attachments. Decode the `SAppearanceAttachment` arrays when you get there. Aim: load Geralt's (or a generic NPC's) body from his entity template into a scene.
7. Keep docs current as you learn things: `docs\FORMATS.md`, `docs\TESTING.md`, `docs\TOOLS.md`, the plan file, `README.md`, and the `CLAUDE.md` open items.

**Carried-over items, if time allows:** a probe sweep loading the 778 R16F probe cubes (hashes from `Tw3.Tool tex-list .w2l`, rows starting `10 `); re-test texture arrays with `tw3_layout array` in case the engine was updated; ask me to check the Asset Browser's Mounts section by eye and listen to a few sounds (`sounds/combat/...`, `sounds/loose/...`).

**How to work with me:** keep me posted with short status lines during long runs; ask only when a decision is genuinely mine. When you finish a step, say what is verified, what is not, and what you need me to do (restart the editor, look at something, listen to something). Nothing is committed yet from phase 4: when a step is solid, offer to commit in logical, dependency-ordered commits (each must build; check in a temporary `git worktree`).
