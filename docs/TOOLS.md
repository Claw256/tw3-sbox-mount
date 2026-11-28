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
| `shader-dump <graph> <tagHex> <ps\|vs\|hs\|ds\|gs> [maxNodes] [inlineLimit] [loopTrip]` | Every output component of one shader stage as an expression (plus discard conditions); `TW3_DUMP_VERIFY=1` adds the IR-interpreter check (pixel stage without loops). `loopTrip` unrolls the terrain loop. |
| `shader-mask-sweep [tagHex]`, `shader-mask-flags`, `shader-paths [filter]` | Alpha-test discard conditions of every graph; `isMasked`/`canOverrideMasked` and 0x23/0x4023 pixel-shader presence; graph paths in the shader metadata with their tags. |
| `graph-scalar-defaults`, `mat-param-stats [graph substring] [topN] [names]`, `shader-static-scan <outDir>` | Evidence for the omitted-scalar = 1.0 rule; parameter value ranges on mesh instances; one-line summaries of every static-cache shader. Findings in `docs/SHADER_FORMULAS.md`. |
| `anim-verify [max sets]` | Decode every animation and report coverage of the data bytes, quaternion length and continuity statistics, loop closure, key counts and a comparison with rig bind poses; lists the tracks that fail. Takes a few minutes. |
| `anim-plausible [path filter]`, `anim-junk`, `anim-bad <filter> [n]`, `anim-quant`, `anim-sign`, `anim-sign2`, `anim-floats [n]`, `anim-fac` | The before/after plausible-track sweep (raw addresses vs `Decode` with fallback poses); the junk-buffer investigation (9 animations whose deferred buffer is not track data); the 24-bit position order and `AsFloat` sign-rule measurements; `.w3fac` float-track skeletons. Findings in `docs/ANIM_GAPS.md`. |
| `anim-dump`, `anim-bufs`, `anim-bufmap`, `anim-hex`, `anim-shift`, `anim-find`, `anim-keys`, `anim-fallback` | Track/buffer inspection of one animation set: decoded tracks, buffer contents and sizes, hex windows, address-shift experiments, key dumps and the `fallbackData` decode. |
| `anim-sweep [max sets]` | Parse every `.w2anims` and tally buffer versions, orientation methods, compression values and frame counts. |
| `shader-cache-list/-extract/-dump`, `shader-meta-list/-verify/-tags/-extract` | The shader cache containers and the metadata table that maps a graph path and technique tag to vertex and pixel shader keys (see FORMATS "Material graphs"). Extracted blobs go in the scratchpad, never in the repo. |
| `shader-gen`, `shader-gen-sweep`, `shader-gen-verify`, `shader-gen-verify-all <dir>`, `shader-gen-export`, `shader-gen-worklist`, `shader-gen-registry [shaderDir] [outDir] [all]`, `shader-gen-hlsl-check <dir> [--keep <outdir>]` | The shader generator (SHADERGEN*.md). `shader-gen-verify-all` needs the directory that holds the `.expr.json` files (e.g. `Tw3.Tool shader-gen-verify-all %TEMP%\lead_merge\wave2`); `shader-gen-hlsl-check <dir>` compiles every `*.shader` in the directory with `dxc` (SHADERGEN_HLSLCHECK.md). |
| `anim-probe <path.w2anims> [animation] [bones]` | The animation list of a set and, for one animation, its bitwise-compressed track table and first data bytes. |
| `lod-info <path>` | Per LOD of one mesh: chunk, vertex and triangle counts, materials, and the position-only entries. |
| `skin-probe <path>` | One skinned mesh: raw trailer, renderChunks entries, the first bytes of each stream, bone names and the first vertices' bone ids and weights. |
| `rig-sweep` | Parse every `.w2rig` and check parents, counts, quaternion and scale sanity. |
| `rig-match [n]` | Compare the model-space bind pose of rigs with the inverse bind matrices of skinned meshes (finds a rig containing all the mesh's bone names). |
| `mesh-png <path> <out.png>`, `mesh-obj <path> <out.obj>` | Software render (front, side, top) or OBJ export of a mesh's first LOD, to check geometry without the engine. |
| `mat-dump <path>`, `mat-sweep <ext>` | Material parameters of one file; tally of base materials and parameter names/types over all files of an extension. |
| `ccache-info [name substring] [max]`, `ccache-sweep`, `ccache-bounds [substring] [max]`, `ccache-capsules [n]`, `ccache-world <layer prefix>`, `ccache-obj <substring> <out.obj>` | `collision.cache` (docs/COLLISION_CACHE.md): header, kinds and the shapes of matching entries; verify every table, hash, payload and PhysX convex/triangle blob; collision AABB vs the visual mesh box; capsule convention; collision coverage of a world's placed meshes; OBJ export of one entry's shapes (to the scratchpad). |
| `light-survey <world\|all>`, `light-export <world> <out.json>` | Placed light sources of a world (docs/LIGHTS.md): per-source counts (template, sector, layer), height check against the terrain, `all` sweeps every world and every `.w2l`; `light-export` writes the same records the mount serves as `data/lights/<world>.json`, indented. White Orchard (`prolog_village`): 317 records, 0 failures. Probe: `Tw3.Tool\LightProbe.cs`. |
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
| `world-layer-sweep <prefix>`, `world-...` | World definitions and `.w2l` layers (sweep, chunk/property tallies). |
| `entity-sweep [prefix]`, `entity-inspect <w2ent> [appearance|*]`, `entity-placements <w2w> <prefix> [out.tsv]` | Typed `.w2ent` templates (components, appearances, `SAppearanceAttachment`, attachments) over the whole install; one entity's resolved template/appearance tree; the placement table of a world with resolved mesh rows, double-placement detection and the terrain cross-check. Findings in `docs/PLACEMENT.md`. |
| `foliage-sweep`, `srt-sweep`, `env-sweep`, `env-dump <path>`, `water-sweep` | Sweeps over every `.flyr` foliage cell, `.vbrush`, `.srt` SpeedTree file, `.env` environment and the water definitions, with invariant checks; `env-dump` prints one environment. Findings in `docs/S4_WORLD.md`. |
| `srt-sweep`, `srt-sweep-header`, `srt-mesh <path> [lod] [obj] [png] [raw]` | `srt-sweep` parses every `.srt` with `SrtTree` + `SrtGeometry` (layout checks, vertex declarations, index ranges, bounds, normals, winding, texture resolution in `texture.cache`); `srt-sweep-header` is the older CR2W/header-only sweep. `srt-mesh` prints one file's strings, render states, declarations, LODs and per-property ranges, and with `obj`/`png` writes a visual-check OBJ or three-view PNG to `%TEMP%\srt_obj` (never into the repo). Findings in `docs/SPEEDTREE.md`. |
| `srt-build-sweep [plane\|cross\|collapsed]`, `foliage-world <world> [cells]` | `srt-build-sweep` builds every `.srt` with `SrtMeshBuild` as the mount's `SrtLoader` does (parts, leaf rule by state description, materials, texture.cache resolution and formats, index ranges, tangent signs, LOD start distances, collision capsules/spheres, bounds after leaf-card expansion). `foliage-world` lists what the mount's foliage prefabs (debug only, switch `foliageprefabs`) of one world hold: its `.flyr` cells and prefab names, tree-section instances per cell (`cells` prints every cell), the skipped grass section, and per distinct tree the instances and the LOD 0 draw calls and triangles of its model. White Orchard: `foliage-world prolog_village`. Probe: `Tw3.Tool\TreeProbe.cs`; findings in `docs/SPEEDTREE.md` "Mount loader". |
| `place-instancing <world> [N] [out.json\|-] [radius m]` | How much of a world's placement (the mount's table, `WorldPlacementWorld`, default switches) can be drawn instanced: objects per mesh (histogram), transforms that are not plain position + rotation + uniform scale (non-uniform, mirrored, sheared), shadow proxies, sources; the same for the tiles `tw3_place_spawn <world> <radius>` clones (default 150 m); the split for N = 1..64; then the instance data (`PlacementExport.Build`, the mount's `data/placement/<world>.json`) for the chosen N (default 4) with a round-trip check of every instanced transform, written to `out.json` when given. White Orchard: `place-instancing prolog_village 4 %TEMP%\placement_wo.json` (1 s). Findings in `docs/PLACEMENT.md` "Instancing"; game console `tw3_place_inst`. Probe: `Tw3.Tool\PlacementInstancingProbe.cs`. |
| `foliage-export <world> <out.json> [yawflip]` | Writes the mount's `data/foliage/<world>.json` (`FoliageExport.Build`, the instance data the game's `Tw3Foliage` draws instanced) to a file and prints its size, the largest cell, instance and model counts; exit 1 on a failed cell or tree or a re-read mismatch. White Orchard: `foliage-export prolog_village %TEMP%\foliage_wo.json` (4.38 MB, 124,816 instances). Schema in `docs/SPEEDTREE.md` "Instanced foliage data"; game console `tw3_foliage on\|off\|stats\|radius <m>\|lod <x>\|shadows on\|off\|cull on\|off\|collision on\|off`. |
| `sky-ref-check <sky_layered expr.json> [cases]`, `sky-eval <world> [hours...]`, `sky-dome-uv <mesh>` | Sky (docs/ENVIRONMENT.md, "Sky"): `sky-ref-check` compares `SkyProbe.SkyModel` (a line-by-line C# copy of `tw3_sky.shader`'s `Tw3SkyFog` / `Tw3SkyDome`) with the game's traced `sky_layered` pixel shader (the `.expr.json` of `shader-gen "environment\shaders\special\sky_layered" 21`, evaluated by `GenEval`) on random frame constants (3,000 cases: 9,000 comparisons, max relative error 3.4e-5); it checks the transcription and the constant-row roles, not which env curve feeds a row. `sky-eval` evaluates the sky with the exported keys and the game-side mapping of `Tw3Sky.Apply` and prints colours; `sky-dome-uv` prints how a mesh's UV0 relates to its x, y (the cloud dome UV fit). Probe: `Tw3.Tool\SkyProbe.cs`. |
| `script-survey [out.md]` | Index of the shipped WitcherScript sources (`content0\scripts\{core,engine,game}`, 1,524 `.ws` files). Writes only names and counts: per-folder file/KB/type/function counts, the kinds (class, struct, enum, state) and the type index (name, kind, base class, file, function count) with the largest classes. Regex-based, so counts are approximate. No script text is copied; with `out.md` the result is written there, the numbers quoted in `docs/SCRIPTS.md` come from it. |
| `strings-sweep` | Decodes every `<lang>.w3strings` in `content0` (18 files) and checks the invariants: id table strictly sorted and unique, strings tile the data block, zero terminators, clean UTF-8 (hard failure for encrypted files, a note for plain ones), key table sorted by hash, and for encrypted files that the id key found against the plain reference (`br`) agrees with the cipher word. FORMATS.md records 1,748,572 strings and 0 failures. |
| `strings-info <lang\|path>` | Header of one file: version, key, string and key counts, strings start, cipher word (encrypted files) and the first and last stored id. |
| `strings-get <lang\|path> <id> [br]` | Text for a stored id (`0x` hex or decimal). With a plain reference language as third argument (for example `br`) the id is a real id: the file's id key is inferred from the reference and reported. |
| `strings-bad <lang>` | Strings that are not strict UTF-8 or contain control characters other than `\n \r \t \v` (first 12 with hex of the first bytes, then the count). |
| `defs-sweep [--ngplus]`, `defs-shape`, `defs-item`, `defs-ability`, `defs-loot`, `defs-recipe`, `defs-find`, `defs-csv` | Gameplay definition tables (xml/csv): load every table through `Tw3.Formats.GameDefs`, counts per table type, cross-reference checks, single lookups. Probe: `Tw3.Tool\DefsProbe.cs`; schemas and verified counts in `docs/GAMEDEFS.md`. |
| `quest-sweep [quest\|phase\|all]`, `quest-show <path>` | Parse every `.w2quest`/`.w2phase` with `W2Quest` (0 failures in 1,041 files), check block/connection/phase-handle/script-bag consistency and print block, object, socket, script-function, parameter-type and fact histograms; `quest-show` prints one file's graphs, connections, scripts and facts. See QUESTS.md. Probe: `Tw3.Tool\QuestProbe.cs`. |
| `quest-scenes`, `quest-scene <path>` | Parse every `.w2scene` with `W2Scene` (6,222 files; sections, flow edges, 502,857 section-trailer events checked against `eventsInfo`, string ids); histograms of sections, elements, nodes, events, choice actions, script functions; `quest-scene` dumps one scene. Probe: `Tw3.Tool\QuestProbeScenes.cs`. |
| `quest-journals`, `quest-journal <path>`, `quest-comms`, `quest-comm <path>` | Sweep/dump `.journal` (`W2Journal`) and `.w2comm` spawn sets (`W2Community`). |
| `quest-links`, `quest-strings`, `quest-all` | Cross-file checks (scene sockets vs scene inputs/outputs, phase inputs, journal paths vs `.journal` guids, scene references); string ids of scenes and journals against `br`/`en` `.w3strings`; all four sweeps with an exit code. |
| `quest-survey <ext> [pathFilter]`, `quest-trailers <ext> <chunkClass>` | Property schema per chunk type (raw values and trailers) over every file with the extension; trailer length histogram and hex of examples for one chunk class. |
| `defs-shape <substring>` | Element path tree (counts, attribute names) over every `.xml` in the bundles whose path contains the substring (gameplay definition tables). Probe: `Tw3.Tool\DefsProbe.cs`. |
| `player-dump <path> [filter] [max]`, `player-chunks`, `player-table`, `player-find`, `player-xml`, `player-grep`, `player-ability`, `player-stats`, `player-speed`, `player-levels`, `player-difficulty` | Player/gameplay data probes (`Tw3.Tool\PlayerDataProbe.cs`): dump or search chunks and tables of player-related resources and xml definitions, ability lookups, stat aggregation (`player-stats` prints base/add/mult per stat), movement speeds, level and difficulty tables. |

Independent validation that worked well: **ffmpeg** (`-af astats`, `volumedetect`, decoding converted Ogg, decoding DDS) and offline ground truth compared with engine readback.

## Probe commands (`tw3_editor_test\Code\Tw3Probe.cs`, run in the open s&box editor)
Run through the sbox MCP `console_command` tool (the sbox-cli bridge since engine 26.11.03a, see STATUS.md; tool names unchecked there), then read results with `read_console`. See [TESTING.md](TESTING.md) for the full battery.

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

## Game project console commands (`thewitcher3\Code\`, run in play mode)

| Command | What it does |
|---|---|
| `tw3_lights on\|off\|stats\|scale <x>\|radius <x>\|shadows on\|off` | Controls the `Tw3Lights` component (placed light sources from `data/lights/<world>.json`, docs/LIGHTS.md): toggle, counts, intensity and radius scale, shadows. Written and built; not run in the engine. |
| `tw3_foliage on\|off\|stats\|radius <m>\|lod <x>\|shadows on\|off\|cull on\|off\|collision on\|off` | Controls the `Tw3Foliage` component (instanced trees from `data/foliage/<world>.json`, docs/SPEEDTREE.md \"Game-side renderer\"): toggle, counts (cells decoded, models loaded, instances and batches drawn, rebuild time, colliders), draw radius in metres, LOD distance scale, shadow casting, frustum culling, tree colliders. Written and built; not run in the engine. |
| `tw3_place_inst on\|off\|auto\|stats\|radius <m>\|lod <x>\|shadows on\|off\|cull on\|off\|collision on\|off` | Controls the `Tw3PlacementInstances` component (repeated static meshes of the placement drawn instanced from `data/placement/<world>.json`, docs/PLACEMENT.md "Instancing"; shares `Tw3InstanceField` with `Tw3Foliage`): `auto` (default) draws only when the mount's tile prefabs leave the instances out (mount switch `placeinstanced`), `on` forces drawing (double draw if the prefabs still hold them), `off`; counts, draw radius, LOD scale, shadows, culling, pooled colliders. Written and built; not run in the engine. |
