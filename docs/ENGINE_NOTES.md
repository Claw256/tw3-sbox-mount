# s&box engine notes (installed build 26.09.29)

How the mount system works and the quirks found while testing against the **installed** engine at `D:\Games\Steam\steamapps\common\sbox\`.
The public source (`C:\Users\Rexami\Documents\s&box projects\sbox-public`) is a useful guide but **is newer than the install**; always confirm behaviour live.

## How a mount is loaded
- `Sandbox.Mounting.Directory.LoadAssemblies()` runs at startup (not in standalone mode), enumerates `mount\*` under the install root, and loads `mount\<name>\<name>.dll`
  with `Assembly.LoadFile`. There is no manifest. A `BaseGameMount` subclass with a public parameterless constructor is registered; `Ident` becomes the `mount://<ident>/` prefix.
- Mounts are trusted assemblies: unsafe code and plain `System.IO` are fine, the sandbox whitelist does not apply. They cannot be published as workshop packages.
- The mount is compiled **against the installed DLLs** (`bin\managed\Sandbox.{Engine,System,Filesystem,Mounting}.dll`, `Private=false`) so it always matches the running build.
  `Tw3.Core` is compiled in as linked source, because the loader only resolves `witcher3.dll` (no dependency DLLs).
- `mount\<name>\assets` becomes the asset path `mnt_<name>`; custom `.shader` files would go in `mount\<name>\Assets\shaders\` (the install's other mounts ship a `.shader_c` beside each `.shader`).
  **A dropped-in `.shader` does not compile by itself in the retail install** (tested live 2026-10-02: a copy of quake's `simple_color.shader` placed in `mount\witcher3\Assets\shaders\` produced no `.shader_c` after 20 s;
  `Material.Create( "x", "shaders/tw3_probe.shader" )` logged `Error loading resource file "shaders/tw3_probe.shader_c" (ERROR_FILEOPEN: File not found)`, while the same call for the quake mount's precompiled `shaders/simple_color.shader` logged nothing).
  Not tried: restarting the editor with the shader already in place. Plan: use stock engine shaders and map Witcher 3 inputs onto them.
- Resource paths: `mount://witcher3/<path>` with a forced engine extension (`.vtex`, `.vsnd`, `.vmdl`, `.vmat`, `.scene`, `.prefab`) appended, e.g.
  `mount://witcher3/environment/terrain_surroundings/common/textures/cave_single_rocks.xbm.vtex`.
- `Initialize` must set `IsInstalled`; `Mount` registers one `ResourceLoader` per asset with `context.Add(type, path, loader)`; decoding happens lazily in the loader's `Load()` on the **main thread**.
  The mount indexes ~366,000 bundle entries and registers ~53,000 loaders (textures, sounds, a few text files) within about a second; the console log timestamps show all three registration lines in the same second.

## Deploying while the editor runs
The editor locks `witcher3.dll`. **A loaded DLL can still be renamed:** rename `witcher3.dll` to `witcher3.dll.old`, then build with deployment (`dotnet build Sandbox.Mounting.Witcher3 -c Release`),
and ask the user to restart the editor to load it. Delete the `.old` file once nothing holds it. A copy straight over the locked file fails.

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

## s&box MCP server (editor)
`claude mcp add --transport http sbox http://127.0.0.1:7269/mcp`; it runs inside the editor, so it is only reachable while the editor is open. Useful tools: `editor_status`, `compile_status`
(check `Success` and `Diagnostics`; a stale result right after an edit usually means the recompile has not finished), `console_command`, `read_console` (use `since` cursors and a `filter`),
`play_start`/`play_stop`, `camera_screenshot` (play mode) and `create_game_object`. A `call_tools` batch that runs many sweeps can time out at the MCP layer while the commands still finish; read the console afterwards.
