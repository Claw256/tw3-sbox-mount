# Prompt for the next Claude Code session

Paste everything below the line into a fresh Claude Code session started in `C:\Users\Rexami\Documents\s&box projects\tw3_mount`.
Before starting, make sure the s&box editor is open with `tw3_editor_test` and the sbox MCP is connected (`claude mcp add --transport http sbox http://127.0.0.1:7269/mcp` once, then `/mcp` in the session).

---

We are building a local-only s&box game mount for *The Witcher 3: Wild Hunt — Remastered* that converts the player's own game assets at runtime in pure C#. Phases 1-3 (bundles, textures, sound) are finished and verified; you are starting **phase 4: CR2W meshes, models and materials**.

**Read first, in this order** (they are short and current):
1. `CLAUDE.md` (rules and workflow) and `README.md` (status and layout) in this folder.
2. The plan: `C:\Users\Rexami\.claude\plans\i-want-to-create-crispy-reef.md` (phase 4 section is your starting brief).
3. `docs\ENGINE_NOTES.md` (installed s&box quirks and the DLL-deploy rename trick), `docs\FORMATS.md` (everything verified so far, and the unverified leads for meshes), `docs\TESTING.md` and `docs\TOOLS.md`.
Skim `Tw3.Core\CR2W\Cr2wFile.cs`, `Tw3.Core\Formats\Xbm.cs` and `Sandbox.Mounting.Witcher3\Witcher3Mount.cs` to match the code style and structure.

**Environment:** installed s&box `D:\Games\Steam\steamapps\common\sbox\` (build 26.09.29, the build we compile against and test in); s&box public source `C:\Users\Rexami\Documents\s&box projects\sbox-public\` is an API reference only and is *newer* than the install; Witcher 3 at `D:\Games\Steam\steamapps\common\The Witcher 3\` (data in `content\content0\`). The mount builds to `...\sbox\mount\witcher3\witcher3.dll`. The editor locks that DLL, so deploy by renaming the loaded DLL to `witcher3.dll.old` and rebuilding, then ask me to restart the editor. ffmpeg is at `C:\ProgramData\chocolatey\bin\ffmpeg.exe`.

**Rules (from CLAUDE.md, restated because they matter most):**
- Verify before you build on anything. Earlier research summaries were wrong several times. Hex-dump real files, sweep *all* files of a type for consistency, then test in the live engine. State plainly what you verified by running code and what you assumed.
- Clean-room: write new C# from layouts you verified. GPL projects (WolvenKit-7, dingdio's Blender tools) are reading material only; never copy code from them. Keep notices for permissively licensed code (`THIRD_PARTY.md`).
- `Tw3.Core` is compiled into the mount as linked source: warning-free under `TreatWarningsAsErrors`, nullable on, no NuGet packages. Engine objects (Model, Material, Texture) are created on the main thread inside `ResourceLoader.Load()`; decode lazily; mount time reads only tables of contents.
- Never save the test scene, never kill my editor, never edit `.claude\settings.local.json`. Report failures with their output.
- Subagents are fine for self-contained work; give each exact file ownership, tell it not to deploy or touch git, and build `Tw3.Tool` from a private copy if an agent may be running it.

**Your tasks, in order:**
1. **Shader question first.** Find out whether a `.shader` file dropped into `...\sbox\mount\witcher3\Assets\shaders\` compiles in my retail install (the other mounts ship a `.shader_c` beside each `.shader`). Test it live. If it does not, determine how those `.shader_c` files are produced, or choose stock engine shaders and map Witcher 3 material inputs onto them. Write the answer into `docs\ENGINE_NOTES.md`.
2. **Generic CR2W property reader.** Extend `Cr2wFile` into a typed tree. Sweep all `.w2mesh` (26,496), `.w2mi` (1,230), `.w2mg` (678) and `.w2ent` (24,098) in the bundles; report parse failures and unknown types before you write consumers.
3. **`.w2mesh` geometry.** Work out the real vertex/index layout (the leads in `docs\FORMATS.md` are unverified), including deferred buffers in `buffers.bundle`. Validate by exporting a few meshes (OBJ) and looking at them.
4. **`Model.Builder` integration and materials** (`.w2mi`/`.w2mg` referencing `.xbm`): register `.w2mesh` lazily as `ResourceType.Model` and show real props and a building in a play-mode scene via the sbox MCP (`play_start`, a probe console command like the existing `tw3_show`, `camera_screenshot`).
5. Add a live sweep (`tw3_modelsweep`) that loads a large sample of meshes with 0 exceptions, record results in `docs\TESTING.md`, and update `docs\FORMATS.md`, the plan file, `README.md` status and `CLAUDE.md` open items as you learn things.

**Also address, if time allows, these carried-over items:** run a probe sweep that specifically loads the 778 R16F probe cubes (get hashes from `Tw3.Tool tex-list .w2l`, rows starting `10 `); ask me to check the Asset Browser's Mounts section by eye and listen to a few sounds (`sounds/combat/...`, `sounds/loose/...`); re-test texture arrays with `tw3_layout array` in case the engine has been updated.

**How to work with me:** keep me posted with short status lines during long runs; ask only when a decision is genuinely mine (for example a design choice with real trade-offs). When you finish a step, say what is verified, what is not, and what you need me to do (restart the editor, check something by eye).
