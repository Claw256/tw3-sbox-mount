# Dev tools

## Tw3.Tool (console, offline, no s&box needed)
`Tw3.Tool\Program.cs` dispatches on `args[0]`. Paths to the Witcher 3 install and to ffmpeg (`C:\ProgramData\chocolatey\bin\ffmpeg.exe`) are hard-coded near the top of that file.
Run from the **workspace root** (`tw3_mount\`), because some commands locate `Tw3.Core\Audio` relative to the current directory.

```
dotnet build Tw3.Tool -c Release
dotnet run --project Tw3.Tool -c Release --no-build -- <command> [args]
```
If another process (for example a background subagent) is running the tool, the build fails with a locked-file error. Build from a private copy instead:
`robocopy Tw3.Core %TEMP%\tw3src\Tw3.Core /MIR /XD bin obj` (same for `Tw3.Tool`), build there and run that DLL.

| Command | What it does |
|---|---|
| `scan` / `verify` | List the 31 bundles and tally compression ids / decompress every entry and check size and CRC32 (reads ~38 GB, takes several minutes; 0 failures expected). |
| `dupes` | Paths present in more than one bundle and whether the copies are identical. |
| `exts` | File counts by extension over all bundles, plus `.xbm` statistics. |
| `cat <path> [out]` | Hex dump (or save) a file from the bundles. |
| `xbm-info <path>`, `xbm-scan` | Parse one or all 14,967 `.xbm`; `xbm-scan` also builds the compression-to-format table and reports inline-pixel outcomes. |
| `ls <substring> [max]` | List bundle paths containing the substring, smallest first, with sizes. |
| `cr2w-dump <path>` | Typed property tree of every chunk of a CR2W file, plus imports, buffers and the bytes left after the property list. |
| `cr2w-sweep <ext>` | Parse every file of an extension (`.w2mesh`, `.w2mi`, `.w2mg`, `.w2ent`, ...); report failures, chunk types, and property types the reader leaves raw (with one hex example each). |
| `mesh-sweep [n]` | Parse every `.w2mesh`, load its `.buffer`, and check stream bounds, indices, positions, material ids; tallies winding and rebuilt normals. |
| `mesh-info <path>`, `rc-table <path>`, `rc-dump <path> <row> <rows>` | Chunk table, stream offsets and normal statistics of one mesh; raw `renderChunks` decoding while investigating the layout. |
| `skin-sweep [n]` | Decode every skinned `.w2mesh` and check entries against the packed chunk table, stream sizes, indices, bone ids, weights, bounds and inverse bind vs `bonePositions`; tallies the odd cases. |
| `graph-props` | Tally of the scalar properties (blend mode, two-sided, masked ...) and chunk types of every `.w2mg`. |
| `blend-meshes`, `blend-params`, `blend-instances` | Meshes that reference alpha-blended or additive graphs (with examples); the parameter names those graphs declare; and the parameter values and texture presence on mesh instances using them. |
| `shader-alpha <graph substring> [tagHex]`, `shader-alpha-sweep`, `shader-alpha-verify <graph substring>...` | Extract a graph's forward pixel shader, disassemble it with `dxc` and print the opacity (and where small enough the colour) as an algebraic expression in parameter, texture, interpolant and global names; sweep all blended graphs used by meshes (report to the scratchpad); check the tracer against a small IR interpreter. Graph paths use backslashes, e.g. `engine\materials\graphs\transparent_reflective`. |
| `anim-verify [max sets]` | Decode every animation and report coverage of the data bytes, quaternion length and continuity statistics, loop closure, key counts and a comparison with rig bind poses; lists the tracks that fail. Takes a few minutes. |
| `anim-sweep [max sets]` | Parse every `.w2anims` and tally buffer versions, orientation methods, compression values and frame counts. |
| `shader-cache-list/-extract/-dump`, `shader-meta-list/-verify/-tags/-extract` | The shader cache containers and the metadata table that maps a graph path and technique tag to vertex and pixel shader keys (see FORMATS "Material graphs"). Extracted blobs go in the scratchpad, never in the repo. |
| `anim-probe <path.w2anims> [animation] [bones]` | The animation list of a set and, for one animation, its bitwise-compressed track table and first data bytes. |
| `lod-info <path>` | Per LOD of one mesh: chunk, vertex and triangle counts, materials, and the position-only entries. |
| `skin-probe <path>` | One skinned mesh: raw trailer, renderChunks entries, the first bytes of each stream, bone names and the first vertices' bone ids and weights. |
| `rig-sweep` | Parse every `.w2rig` and check parents, counts, quaternion and scale sanity. |
| `rig-match [n]` | Compare the model-space bind pose of rigs with the inverse bind matrices of skinned meshes (finds a rig containing all the mesh's bone names). |
| `mesh-png <path> <out.png>`, `mesh-obj <path> <out.obj>` | Software render (front, side, top) or OBJ export of a mesh's first LOD, to check geometry without the engine. |
| `mat-dump <path>`, `mat-sweep <ext>` | Material parameters of one file; tally of base materials and parameter names/types over all files of an extension. |
| `tex-sweep` | Inflate every texture in `texture.cache` (25,486; a few minutes). |
| `tex-png <name or fmt:XX[:n]> <out.png>` | Decode one 2D texture (BC1, BC3, RGBA8) to a PNG for viewing. |
| `tex-list <ext>` | Cache entries whose name ends with `<ext>`: format, size, mips, slices, hash. |
| `tex-slices` | Which cache entries are cube, array or unsupported, and whether their size equals slices x mip chain. |
| `tex-slice <name> <n> <out.png>` | Render mip 0 of slice `n` assuming slice-major layout. |
| `tex-means`, `tex-cubemeans`, `tex-halfmeans` | Per-slice or per-face mean colour at each mip straight from the cache (cubes read mip-major; `halfmeans` decodes format `0x10` as half floats). |
| `tex-cubelayouts`, `tex-cubesheet <name> <prefix>` | Score four cube layouts by mip consistency / write contact sheets of the six faces under two layouts. |
| `tex-probe10`, `tex-probe10stats` | The experiments that established format `0x10` is one half float per pixel. |
| `bc-verify <name>` | Decode mip 0 with `BcDecoder` and compare against ffmpeg's DDS decoder (BC1/BC3 verified: max difference 1). |
| `snd-scan` | Codec inventory of `soundspc.cache` and bank chunk layouts. `snd-info <names>` or `snd-info --list <tagHex> <channels>` prints WEM headers or lists matching loose files. |
| `vorbis-scan [outDir] [all]` | Convert every loose Wwise Vorbis WEM to Ogg with both codebook libraries; optionally write the results (all = 3.6 GB; validate with ffmpeg then delete). |
| `bank-scan`, `bank-prefetch` | Index every bank and convert embedded Vorbis / match truncated embedded files to loose copies. |
| `opus-scan [bankSampleCount]`, `opus-wav <entry> <out.wav>`, `opus-dump <channels>` | Decode all Wwise Opus WEMs with statistics / write one as WAV / dump channel statistics. |
| `ptadpcm-scan`, `ptadpcm-wav <bank> <id> <out.wav>`, `ptadpcm-dump [n]` | Same for PTADPCM. |

Independent validation that worked well: **ffmpeg** (`-af astats`, `volumedetect`, decoding converted Ogg, decoding DDS) and offline ground truth compared with engine readback.

## Probe commands (`tw3_editor_test\Code\Tw3Probe.cs`, run in the open s&box editor)
Run through the MCP `console_command` tool, then read results with `read_console`. See [TESTING.md](TESTING.md) for the full battery.

| Command | What it does |
|---|---|
| `tw3_tex <path>` | Load a mounted texture and log size, mips and image format. Paths are relative to `mount://witcher3/`, e.g. `environment/.../cave_single_rocks.xbm`. |
| `tw3_texsweep <n> [filter]` | Load every n-th registered texture whose path contains `filter` and tally formats and failures (cube/array shown as `FORMATxN`). |
| `tw3_show <path> [x y z]` | Drop a sprite using a mounted 2D texture into the **active (play-mode) scene**, for screenshots. |
| `tw3_shadertest [shader path]` | Experiment: `Material.Create` with a shader path (used to show that a dropped-in `.shader` does not compile). |
| `tw3_model <path.w2mesh> [x y z yaw]` | Spawn a mounted mesh with a `ModelRenderer` in the **active (play-mode) scene** and log bounds and material count. |
| `tw3_modelsweep <n> [filter]` | Load every n-th registered model and count valid ones. (Skinned meshes are expected to fail until phase 5; they register but throw when loaded.) |
| `tw3_matinfo` | Log each `tw3_model` object's materials and what `GetTexture( "Color" )`/`( "Normal" )` return. |
| `tw3_mattest [texture]` | Create a stock-shader material and set a texture under several attribute names; reports which read back (found `g_tColor`/`g_tNormal`). |
| `tw3_shaderdemo [shader] [diffuse] [normal]` | Spawn a stock box (play mode) with a runtime material on a given shader and two mounted textures. |
| `tw3_cubecheck <n> [filter]`, `tw3_cubemeans <path>` | Read back RGBA8 (or R16F) cubes at every mip and compare with offline numbers. |
| `tw3_layout cube\|array` | Experiment: find the engine's byte order for cube/array data with unique colours per face and mip. |
| `tw3_r16test`, `tw3_pcmtest` | Experiments: R16F readback behaviour; PCM sound creation at various lengths and channel counts. |
| `tw3_snd <path>`, `tw3_sndsweep <n> [filter]`, `tw3_play <path>` | Load a mounted sound / sweep sounds and count unplayable ones / play one (play mode) and report the handle. |
| `skel-check [n]` | Build the skeleton plan (`RigLibrary`, `SkeletonPlan`) for every skinned mesh and check index validity, parent order, bone limit (largest 252) and the RED to engine conversion. |
| `skel-mesh <mesh path>` | The rig chosen for one skinned mesh and its first bones. |
| `rig-dump <rig path> [name filter]` | Model-space and local bind transforms of a rig's bones. |
| `anim-list [path filter] [n]` | Animation sets with their bone count and the rig chosen for them. |
| `anim-pose <set> <animation> [time] [bone filter]` | The pose of an animation composed in RED space (root held at bind pose; `TW3_KEEP_ROOT=1` keeps its track), with the first tracks' keys. |
| `skin-stick <rig> <mesh...\|prefix/>` | Share of vertex weight on bones that neither the rig nor an ancestor in the mesh skeleton can drive (would stay behind in an animation); prefix mode lists meshes with stuck vertices. |
| `rig-find <bone>` | Rigs that contain a bone name. |
| `terrain-orient <w2w path> [max objects]` | Lay the stitched heightmap on the world in all eight orientations and report how well placed static meshes sit on the ground (the measurement behind the tile orientation). |
| `terrain-control <array path> <tile path>...` | Bit-field histograms of the control maps, a neighbour smoothness test, and (with `TW3_PATCH=x,y`) a 12 x 8 window of the first tile's control words as base/overlay/top fields. |
| `array-layout <array path> [slices]` | Compares each texture-array layout's mip 1 with the slice's mip 0 mean colour (`TW3_SCAN=s` finds where a block with that mean sits; `TW3_MIP0=1` takes mip 0 at `s * mip0`): proved arrays are mip-major. |
