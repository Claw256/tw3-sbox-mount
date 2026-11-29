# CLAUDE.md — The Witcher 3 mount for s&box

A local-only s&box game mount that converts the user's own Witcher 3 (Remastered, Steam app 292030) assets at runtime in pure C#. Read `README.md` first, then the doc you need under `docs\`.
**End goal:** full playable Witcher 3 world (terrain, placed objects, trees, grass, water, sky/clouds, lights, collision, NPCs, native animations, voice-over, quests, and zero hand-written shaders) starting with White Orchard (`prolog_village`).

## Paths
- Mount source: `D:\Documents_Moved\s&box projects\tw3_mount\`. Deploys to `D:\Games\Steam\steamapps\common\sbox\mounts\Witcher3\package.local.witcher3.dll` on build (`DeployToSbox`, with `AssemblyMetadata("Ident", "local.witcher3")`).
- Gameplay project: `D:\Documents_Moved\s&box projects\thewitcher3\` (whitelisted game code consuming `mount://witcher3/...`).
- Installed s&box (compiled against and tested in): `D:\Games\Steam\steamapps\common\sbox\` (build `26.11.24a`). Mount discovery uses `InitializeContext.GetFileSystem( 292030 )` (with `FileStream.Name` fallback when wrapped in `ReadOnlyFileSystem`).
- s&box public source (API reference only): `D:\Documents_Moved\s&box projects\sbox-public\`.
- Witcher 3 install: `D:\Games\Steam\steamapps\common\The Witcher 3\` (data in `content\content0\`).

## Rules that matter
1. **Verify before you build on it.** Check real files, sweep offline with `Tw3.Tool`, and test in the live engine. Say plainly what was verified by running code and what was assumed.
2. **Clean-room.** Write new C# from verified layouts. GPL projects (WolvenKit-7, dingdio/Witcher3-Blender-Tools) are reading material only; never copy their code. Ported permissive code keeps its notice (`THIRD_PARTY.md`).
3. **No game assets or hand-written shaders in the repo.** The mount reads the install in place and compiles all shaders at runtime from the game's DXIL cache (`DxcDisassembler` via `dxcompiler.dll` + `RuntimeShaderBridge` + `RuntimeShaderCache` with `Shader.CompileAsync` and local `.shader_c` cache). Never commit extracted assets, shader blobs, `.shader_c`, or dumps.
4. `Tw3.Core` and the `Tw3.Tool\ShaderGen\` pipeline are compiled into the mount as **linked source** (the mount loader resolves only `package.local.witcher3.dll`). Keep `Tw3.Core` warning-clean with nullable enabled and no NuGet packages. Mount code runs trusted; `thewitcher3\Code\` and `tw3_editor_test\Code\` run under the s&box whitelist.
5. All engine object creation (`Model`, `Texture`, `Material`, `SoundFile`, `Shader`) happens lazily inside `ResourceLoader.Load()` / `LoadAsync()`; mount time reads only tables of contents.
6. Style: tabs, spaces inside parentheses (`Foo( x )`), matching existing files.
7. The editor locks `package.local.witcher3.dll`. Rename the loaded DLL to `.old` and rebuild to deploy, then ask the user to restart the editor (see `docs\ENGINE_NOTES.md`). Never kill the user's editor.
8. **Never save the test scene** (`tw3_editor_test\Assets\scenes\minimal.scene*` is gitignored), and delete temporary test objects. Don't edit `.claude/` config.
9. Report outcomes faithfully: if a test failed or a step was skipped, say so with the output. Don't claim audio was heard or UI was checked when it was not.

## Git
Local repo on `main` (public GitHub target `tw3-sbox-mount`). Keep the repo-local git identity (`Claw256 <31168189+Claw256@users.noreply.github.com>`); do not change it.
Commit only when asked. `.gitignore` blocks `.claude/`, `minimal.scene*`, `bin/`, `obj/`, `.vs/`, `.sbox/`, `*.shader_c`, `*.failed`, `*.stamp`, `*.old`, and all game data/dumps: never force-add any.

## Workflow
Offline first (`Tw3.Tool`, see `docs\TOOLS.md`), then deploy and test live through the `sbox-cli` MCP server (`--connect` to the s&box `26.11.24a` named pipe; the old HTTP port 7269 endpoint is obsolete).

## Current architecture highlights
- **100% real TW3 DXIL shaders (zero hand-written):** `Tw3.Core\ShaderGen\DxcDisassembler.cs` (`dxcompiler.dll`) + `RuntimeShaderBridge.cs` + `RuntimeShaderCache.cs` (`tw3gen-v4`; `Shader.CompileAsync`, `EnsureCacheLoadedAsync()`, local `.shader_c` cache — `56/56` `.shader_c`, `0` `.failed`, offline `dxc` `30/30` core + `120/120` sweep pass). No 250-line cap or `*_det_dissolve*` redirect; emits `SV_Target2` F0 -> `m.Metalness` + metallic `m.Albedo`, `SV_Target0.w` -> `m.Transmission`, real `SV_IsFrontFace` (`i.face` under `S_RENDER_BACKFACES`), forward `alphaFallback` (`transparent_lit_21` 451 -> 88 lines), and unused `StaticCombo` pruning (`4x-16x` faster compiles). `ShaderPrewarmLoader.cs` serves `mount://witcher3/data/prewarm/<world>.json` (+ `core.json`) with `[ConVar("witcher3_shader_progress")]` and `[ConCmd("witcher3_prewarm_status")]`. `SkyMaterialLoader.cs` compiles water, sky, and clouds at runtime.
- **World, foliage & meshes:** `TerrainLoader.cs`, `WorldPlacementLoader.cs` + `PlacementInstancing.cs`, `SrtLoader.cs` + `FoliageLoader.cs` (`g_fl_VarianceOffset = 1f`, `SrtCardMode.Cross` default, `SrtVertexProperty.AmbientOcclusion` + `g_fl_VertexAoStrength` across all 4,044 draw calls), `MeshLoader.cs` / `W2Mesh.cs` (stream-3 `COLOR0` + `UV1` decoding for static and skinned meshes), `GrassExport.cs` + `GrassLoader.cs`, `WaterExport.cs` + `WaterLoader.cs`, `EnvLoader.cs`, `LightLoader.cs`, `NpcLoader.cs`, `CacheCollision.cs`.
- **Native animation:** `NativeAnimLoader.cs` mounts `.w2rig` as `ResourceType.AnimationSkeleton` (`.skel`) and `.w2anims` as `ResourceType.AnimationClip` (`animclips/<set>/<clip>.anim`) lazily via `ResolveChild`.
- **Voice-over:** `Tw3.Core\Archive\W3Speech.cs` + `SpeechLoader.cs` mounts `enpc.w3speech` lazily via `ResolveChild` (`mount://witcher3/speech/en/<stringId>.vsnd`).
- **Gameplay data:** `DataLoader.cs` + `DataSerializers.cs` serves `data/items.json`, `abilities`, `levels`, `loot`, `recipes`, `rewards`, `strings/<lang>/<bucket>.json`, `quests/`, `scenes/`, `journals/`.
