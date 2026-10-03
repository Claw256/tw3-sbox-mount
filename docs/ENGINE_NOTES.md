# s&box engine notes (installed build 26.09.29)

How the mount system works and the quirks found while testing against the **installed** engine at `D:\Games\Steam\steamapps\common\sbox\`.
The public source (`C:\Users\Rexami\Documents\s&box projects\sbox-public`) is a useful guide but **is newer than the install**; always confirm behaviour live.

## How a mount is loaded
- `Sandbox.Mounting.Directory.LoadAssemblies()` runs at startup (not in standalone mode), enumerates `mount\*` under the install root, and loads `mount\<name>\<name>.dll`
  with `Assembly.LoadFile`. There is no manifest. A `BaseGameMount` subclass with a public parameterless constructor is registered; `Ident` becomes the `mount://<ident>/` prefix.
- Mounts are trusted assemblies: unsafe code and plain `System.IO` are fine, the sandbox whitelist does not apply. They cannot be published as workshop packages.
- The mount is compiled **against the installed DLLs** (`bin\managed\Sandbox.{Engine,System,Filesystem,Mounting}.dll`, `Private=false`) so it always matches the running build.
  `Tw3.Core` is compiled in as linked source, because the loader only resolves `witcher3.dll` (no dependency DLLs).
- `mount\<name>\assets` becomes the asset path `mnt_<name>`; custom shaders go in `mount\<name>\Assets\shaders\` (see "Custom shaders" below).
- Resource paths: `mount://witcher3/<path>` with a forced engine extension (`.vtex`, `.vsnd`, `.vmdl`, `.vmat`, `.scene`, `.prefab`) appended, e.g.
  `mount://witcher3/environment/terrain_surroundings/common/textures/cave_single_rocks.xbm.vtex`.
- `Initialize` must set `IsInstalled`; `Mount` registers one `ResourceLoader` per asset with `context.Add(type, path, loader)`; decoding happens lazily in the loader's `Load()` on the **main thread**.
  The mount indexes ~366,000 bundle entries and registers ~53,000 loaders (textures, sounds, a few text files) within about a second; the console log timestamps show all three registration lines in the same second.

## Deploying while the editor runs
The editor locks `witcher3.dll`. **A loaded DLL can still be renamed:** rename `witcher3.dll` to `witcher3.dll.old`, then build with deployment (`dotnet build Sandbox.Mounting.Witcher3 -c Release`),
and ask the user to restart the editor to load it. Delete the `.old` file once nothing holds it. A copy straight over the locked file fails.

## Custom shaders (investigated 2026-10-02)
- **Compilation is an editor feature.** `Sandbox.Engine.Shaders.ShaderCompile` (public source) only initialises when `Application.IsEditor`; it runs `vfx_vulkan.dll` and the resource compiler and writes `<name>.shader_c` beside the `.shader`. The running game and mounts load only the compiled `.shader_c`.
- **The editor compiles shaders in registered asset folders** (the open project's `Assets`), not in a mount's `Assets`. A `.shader` dropped into `mount\witcher3\Assets\shaders\` was never compiled (`Material.Create` logged `shaders/x.shader_c ... ERROR_FILEOPEN`). The same `.shader` in `tw3_editor_test\Assets\shaders\` compiled within seconds (about 140-150 KB `.shader_c` plus a `.shader.meta` with a guid).
- **Workflow:** write `tw3_standard.shader`, let the editor compile it in the test project (compile errors land in the console: `Compiling: ...`, `Failed to load shader file`, `Found feature "X" multiple times`), then copy the `.shader_c` into `Sandbox.Mounting.Witcher3\Assets\shaders\` (the csproj deploys `Assets\**` to the mount folder). Other mounts do the same: they ship `.shader_c` beside `.shader`.
  Edit the `.shader` in the test project and copy the `.shader` back to the mount's `Assets` so the source stays in the repo. A `.shader_c` is tied to the engine build it was compiled with (26.09.29), so recompile after an engine update.
- `common/features.hlsl` already defines `F_RENDER_BACKFACES` (use it for two-sided; do not redeclare it). Idioms from the stock shaders: `Material::Init( i )`, `TransformNormal( ts, i.vNormalWs, i.vTangentUWs, i.vTangentVWs )`, `ShadingModelStandard::Shade( i, m )`, `RenderState( CullMode, F_RENDER_BACKFACES ? NONE : DEFAULT )`, `CreateInputTexture2D` plus `Texture2D g_tColor < Channel(...) >`.
- **Tested:** `tw3_standard.shader` (diffuse, normal, optional alpha test) loaded through `Material.Create( ..., "shaders/tw3_standard.shader" )` and rendered Witcher 3 trim textures on a stock box with the normal map visibly embossing. Not yet verified: that a `.shader_c` in the **mount** folder is found (the running editor did not see one added after start; check after a restart), and that the assumed normal-map layout (X and Y in R and G, Z rebuilt) is right for real TW3 normal maps.
- **Never leave a `.shader_c` in a mount folder without its `.shader` source.** The editor's startup shader scan (`StartupLoadProject.CompileAllShaders`) calls `Path.GetFullPath` on every shader asset's source path; an orphan `.shader_c` has none, and the editor then dies at launch with `Bootstrap::Init Error ... The path is empty. (Parameter 'path')` (hit 2026-10-02 05:22). The other mounts ship both files. The mount csproj deploys `Assets\**`, so keep both in `Sandbox.Mounting.Witcher3\Assets\shaders\`; if the editor won't start, check `mount\witcher3\Assets\shaders` for a lone `.shader_c` (or delete `mount\witcher3\Assets`).
- Stock `shaders/complex.shader` takes its textures under the attribute names **`g_tColor` and `g_tNormal`**; `Color` and `Normal` are silently ignored (`GetTexture` reads back null).

## Quirks that cost time
| Area | Quirk | What to do |
|---|---|---|
| Textures | `TextureLoader.FromDds` handles 2D only, with DX10 headers (BC1 71, BC2 74, BC3 77, BC4 80, BC5 83, BC7 98, RGBA8 28, RGBA16F 10, RGBA32F 2). It reverses mip order itself (engine data is smallest mip first). | `Dds.Build` writes the header; pixel data stays in cache order. |
| Textures | **Cube maps cannot be created in a compressed format** ("invalid image format DXT1"). RGBA8, R16F work. | Decode BC1-BC5 to RGBA8 on the CPU (`BcDecoder`). BC6H/BC7 decode is not implemented (no cube needs it). |
| Textures | Engine cube data order is mip-major, smallest mip first, six faces per mip. | `TextureLayout.ToEngineCube`. Measured with the `tw3_layout` probe (unique colour per face and mip). |
| Textures | **Arrays: this build shrinks the slice count with every mip** (like a volume): an 8x8, 3-slice, 4-mip array wants 852 bytes, not 1,020. The public source's own test says arrays keep every slice, so the source is newer. | Upload arrays with one mip only (`ArrayMip0`). They alias at a distance. Revisit after an engine update. |
| Textures | `Texture.GetPixels3D` into RGBA8 returns **zeros for R16F** textures; reading R16F natively into `ushort[]` works. | Read back in the texture's own format when testing. |
| Textures | Cube textures report `Depth == 6`; `Texture.ImageFormat` reports the format you created. | Use `Depth` to tell cubes from 2D. |
| Sound | `SoundFile.FromPcm/FromOgg` run on the main thread and the engine decodes Ogg Vorbis itself. Loop points go in `PcmOptions`/`LoadOptions` (LoopStart -1 = none). | |
| Sound | **`SoundFile.Duration/Channels/Rate` throw `NullReferenceException` for runtime-created sounds** (the native VSound handle is unset). | Use `IsValidForPlayback` and `Sound.PlayFile(...)`. |
| Sound | `SoundFile.Load` of a path whose mount loader threw returns a *valid but unplayable* wrapper, not null. | Always check `IsValidForPlayback`; read `logs\sbox-dev.log` for the real exception (the console only shows "Exception when loading"). |
| Sound | The engine documents mono and stereo PCM only. | `Downmix.ToStereo` for 3/4/6-channel Opus (note: it must pass mono through; an earlier version threw on mono and broke 1,535 of 2,694 sampled sounds). |
| Game code | Game/editor-project code runs under the **whitelist**: `MemoryMarshal`, many `System` APIs are blocked. Mount code is exempt. | Put heavy logic in the mount; probe code stays simple. |
| Game code | `Game.ActiveScene` outside play mode is **not** the editor scene. | Use `play_start` before scene-touching probes. |
| Editor | A project folder created without a `Code\` folder has no compiler until reopened. Hotreload works afterwards. | Reopen the project once after adding `Code\`. |
| Editor | The MCP `asset_search`/`asset_thumbnail` tools **do not see mounted assets** (they live in the Asset Browser's Mounts location). | Test mounts with the probe console commands instead. |
| Engine | Mounted assets are read-only; double-clicking one in the editor tries to launch `mount:\...` as a file and logs an Interop error (harmless). | |
| Models | **A runtime material's name must end in `.vmat`**; otherwise `Material.Create` logs `has the incorrect extension` and the model load throws. | Name materials `<model path>_<n>.vmat`. |
| Models | `Model.Builder` leaves the model bounds unset (`Model.Bounds` reads +-float.MaxValue, even after `WithViewBounds`/`WithHullBounds`). | Set `Mesh.Bounds` on every engine mesh: `CreateVertexBuffer`/`CreateIndexBuffer` do not compute it (only `CreateBuffers` does), and a mesh left at default bounds is culled like a point at the model origin, so models vanished depending on camera position and angle (found 2026-10-02 with skinned heads and the cow). |
| Models | The `Model` loaded through the mount renders with the standard `Vertex` layout (`Mesh.CreateVertexBuffer( count, Vertex[] )`; the overload with a layout argument is obsolete). | |
| MCP | The main scene camera is scripted by the test scene (moving it has no effect); object ids change on every play session. | Screenshot with the `editor_camera` object's id (re-find it with `find_game_objects` after each `play_start`). |

## s&box MCP server (editor)
`claude mcp add --transport http sbox http://127.0.0.1:7269/mcp`; it runs inside the editor, so it is only reachable while the editor is open. Useful tools: `editor_status`, `compile_status`
(check `Success` and `Diagnostics`; a stale result right after an edit usually means the recompile has not finished), `console_command`, `read_console` (use `since` cursors and a `filter`),
`play_start`/`play_stop`, `camera_screenshot` (play mode) and `create_game_object`. A `call_tools` batch that runs many sweeps can time out at the MCP layer while the commands still finish; read the console afterwards.
