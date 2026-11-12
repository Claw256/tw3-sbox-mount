# Testing

Two layers: **offline** checks in `Tw3.Tool` (fast, no s&box) and **live** checks in the running s&box editor through the sbox MCP server. A change is not done until both pass
for the area it touches. The offline sweep proves the data is parsed correctly; only the live check proves the engine accepts it (the engine rejected compressed cube maps and shrinks array mips, which no offline test could have shown).

## Workflow for a mount change
1. Build the mount without deploying: `dotnet build Sandbox.Mounting.Witcher3 -c Release -p:DeployToSbox=false` (0 warnings, 0 errors).
2. Deploy: rename the locked `...\sbox\mount\witcher3\witcher3.dll` to `witcher3.dll.old`, then `dotnet build Sandbox.Mounting.Witcher3 -c Release`. Ask the user to **restart the editor** and reopen `tw3_editor_test`.
3. Check the mount loaded: MCP `read_console` with filter `witcher3` must show the three "Indexed ... / Registered textures ... / Registered sounds ..." lines.
4. Run the battery below. Probe code in `tw3_editor_test\Code\` hotreloads (check `compile_status`; it can lag one edit behind).
5. After a failure, read `D:\Games\Steam\steamapps\common\sbox\logs\sbox-dev.log`: it holds the full exception text that the console omits.

## Live battery (last run: all clean, build deployed 2026-10-02)
Expected console lines after the mount loads:
`Indexed 292505 files in 31 bundles (73361 duplicates)`,
`Registered textures: 22237 2D, 3130 cube, 119 array from texture.cache (0 unsupported), 872 inline .xbm`,
`Registered sounds: 1434 loose, 25499 embedded in banks (648 served from their full loose copy, 0 repeated ids skipped)`.

| Test | Command | Last result |
|---|---|---|
| Every texture type | `tw3_texsweep 2500` | 2,636 sampled, 0 failed (DXT1/3/5, BC7, ATI1N/2N, RGBA8, float, cubes, arrays) |
| Real cube maps | `tw3_texsweep 100 .w2cube` | 18/18 (was 12/18 before BC cubes were decoded to RGBA8) |
| Probe cubes | `tw3_texsweep 1500 .w2l` | 1,556/1,556 loaded, but none of the sampled entries was an R16F one (every sweep stride tried, 2, 7 and 10, hit only RGBA8, so the 778 R16F probes apparently sit at positions those strides skip). R16F was checked separately: `tw3_tex dlc/bob/data/levels/bob/env_area/q704/gravity_chamber/area.w2l.4408B624` shows `format=R16F`. A sweep that samples R16F probes specifically (stride 3, offset 1, or pick by hash from `Tw3.Tool tex-list .w2l`) has not been run. |
| Arrays | `tw3_texsweep 400 .texarray` | 359/359 |
| Inline xbm | `tw3_tex fx/vignette/vignette.xbm`, `.../environment_brdf_lut.xbm` | RGBA8 (expanded gray) and RGBA32F |
| Cube layout end-to-end | `tw3_cubemeans fx/cubemaps/quen/forest_cube.w2cube` vs `Tw3.Tool tex-cubemeans quen\forest_cube` | all 6 faces x 9 mips identical |
| R16F probe data | `tw3_cubemeans dlc/bob/data/levels/bob/env_area/q704/gravity_chamber/area.w2l.4408B624` vs `Tw3.Tool tex-halfmeans 4408B624` | raw half values identical on all 6 faces (the "R mean 0.0" shown is a probe conversion bug, not data) |
| Every sound type | `tw3_sndsweep 3000` | 3,367 sampled, 0 failed |
| PTADPCM bank | `tw3_sndsweep 200 fx_haptic` | 72/72 |
| Redirected music | `tw3_sndsweep 200 music_kaer_morhen` | 20/20 |
| Loose sounds | `tw3_sndsweep 300 loose` | 359/359 |
| Playback | `play_start`, then `tw3_play sounds/loose/700623854.wem` (Vorbis), `.../1029448853.wem` (Opus), `sounds/fx_haptic/4978686.wem` (PTADPCM), `sounds/music_kaer_morhen/34875086.wem` (redirected) | all four: handle valid and playing |
| No load exceptions | search `sbox-dev.log` for `Exception when loading` | 0 |

## Phase 4 live results (2026-10-02, installed build 26.09.29)
Run through the sbox MCP in play mode (`tw3_model`, `tw3_modelsweep`, `tw3_matinfo`, `tw3_mattest`, `tw3_shaderdemo`, `camera_screenshot`; `editor_camera_screenshot` shows the editor viewport, `camera_screenshot` renders the scene's main camera, the object named `Camera`; `run_csharp` is the fastest way to move that camera or count materials).
- **Mount:** `Registered 26496 .w2mesh models` logged at startup beside the texture and sound lines.
- **Models load and draw:** fountain (3 materials), the Skellige building (17 materials, 35k triangles), a flat box and a position-only merged shadow mesh all load and render; the fountain stands upright and faces where expected (RED to engine axis conversion is right).
- **`tw3_modelsweep 300`:** 302 sampled, 227 ok, 75 failed; the log shows all 75 are the expected ones (74 skinned meshes, 1 mesh with no geometry). No unexpected exception.
- **Bugs found and fixed (fixes deployed, not yet re-tested live):** material names must end in `.vmat`; `Color`/`Normal` are not the stock shader's input names (`g_tColor`/`g_tNormal` are; `tw3_mattest` showed which attribute names read back); model bounds unset.
- **Likely inside-out faces:** the building showed far walls and roof but not the near wall. The loader now swaps two indices per triangle (offline measurement said the data is clockwise). **To be confirmed after the next restart:** if the building looks right, the flip is correct; if it looks worse, take it out.
- **Custom shader:** `tw3_standard.shader` compiled by the editor in the test project and rendered TW3 trim textures with the normal map visible on a stock box (see ENGINE_NOTES "Custom shaders").
- **Not yet checked live:** textures on the real meshes (the run above still used the wrong input names, so surfaces showed the engine's checker), UV orientation, multiple LODs per mesh, normal-map channel layout, a `.shader_c` placed in the mount folder.

## Offline validation recipes that worked
- **Sound:** convert to Ogg and decode with `ffmpeg -v error -i x.ogg -f null -` (0 errors for all 863 loose Vorbis); `ffprobe` durations equal samples / rate; `-af astats` / `volumedetect` for level sanity.
- **Textures:** `tex-png` and look at it; `bc-verify` against ffmpeg's DDS decoder; for cubes, contact sheets under each layout hypothesis, then compare the engine's readback to offline numbers.
- **Containers:** check every consistency the format offers (sizes add up, tables end where the next begins, CRCs match) and sweep **all** files, not a sample.
- **Meshes:** `mesh-sweep` (every non-skinned mesh, consistency checks), `mesh-png` and look at it (building, fountain and a hanging corpse were checked this way), winding measured against the stored normals over 56 million triangles.
- **CR2W values:** `cr2w-sweep` requires every property value to consume its bytes exactly; types that do not fit stay raw and are tallied, so gaps are visible rather than silent.

## Known gaps in testing (be honest about these)
- **Verified live** (see the live sections below): textures, winding, UVs, axis conversion, bounds, LOD switching, multi-material meshes, alpha test, two-sided is set from the graph, alpha/additive blending, the water profile, skinned meshes in bind pose.
- **Not verified live:** two-sided rendering on a real two-sided mesh; additive blending on a real additive mesh (the djin sphere looked alpha-blended); the river, glow-plane and world-transparency opacity profiles; the hair and beard meshes; the Geralt shirt; very large meshes; depth sorting between several blended objects; the normal-map green channel (judged by eye on one texture only); sRGB of diffuse textures; skinning and animation (nothing with bones has been spawned: `AddBone`, the blend-weight vertex layout and `AnimationBuilder` are untried).
- Nobody has **listened** to any decoded audio. PTADPCM has no independent decoder to compare against.
- The editor Asset Browser's **Mounts** section has not been checked by eye (the MCP cannot see mounted assets).
- `SoundFile.Duration` is unusable for mounted sounds, so engine-side lengths are unchecked (lengths were verified offline).
- Array mip levels cannot be tested because arrays are uploaded with one mip (still true on 26.10.02).
- No automated regression battery exists for the phase 4/5 work: the offline tools (`skin-sweep`, `rig-sweep`, `anim-verify`, `shader-meta-verify`, `shader-alpha-verify`) are the closest, and each takes seconds to minutes; `anim-verify` and `shader-alpha-sweep` take longest.

## Offline results, phase 4 tail and phase 5 start (2026-10-02, no editor connected; the sbox MCP refused the connection)
- **Sweep failure tally:** `sbox-dev.log` holds 134 `skinned mesh` and 1 `no geometry` exceptions for the 135 failures of `tw3_modelsweep 500`: nothing unexpected. (Skinned meshes now decode, see below, so they will no longer throw after the next deploy.)
- **Normal map channels:** BC3 and BC1 normals (`turf_tile_normal`, `woman_average__body_n`) decoded with `tex-png`: R and G average 124-131 (spread 0-251), B averages 240-254, alpha is 194 on the BC3 one and a constant 255 on the BC1 one. That is X and Y in R and G with Z in B, as `tw3_standard.shader` assumes.
  **Not checked:** whether the green channel is flipped (DirectX vs OpenGL) - needs a relief screenshot in the engine.
- **Skinned geometry:** `skin-sweep` over all 6,730 (details in FORMATS.md). **Not yet loaded in the engine.** `MeshLoader` now draws them as static bind-pose meshes if it reaches them (it ignores bone data), untested live.
- **Rigs:** `rig-sweep` 417/417 parse; `rig-match` 4,226 of 6,692 skinned meshes agree with a rig bind pose within 1 cm.
- The mount builds with 0 warnings and 0 errors (`-p:DeployToSbox=false`).

## Live: skinned meshes and the mesh bounds fix (2026-10-02, editor connected)
- `tw3_modelsweep 500`: 509 ok, 1 failed (an empty shadow mesh with no `renderChunks`); it was 375 ok before skinned meshes decoded.
- Skinned meshes draw as static bind-pose meshes with real textures: Geralt's head (front and side close-ups, scars, hair), a cow, and a forearm piece (`ag_01_ma__body_bandage_left`). They face +x at yaw 0 like static meshes (use yaw 180 to face a camera on -x).
- **Bug found and fixed:** engine meshes had default (empty) bounds, so models were culled depending on camera position and angle. `MeshLoader` now sets `Mesh.Bounds` per chunk (see ENGINE_NOTES). After the fix the head and arm piece stayed visible from every angle tried (front, side, far, off-centre). Not tested: very large meshes, LOD switching.
- Not checked: hair and beard meshes, the many meshes with sibling chunks sharing streams.

## Live: multi-material meshes, LODs, normal maps (2026-10-02)
- **Multi-material:** the Skellige building (17 materials), a villager tunic (2 materials, cloth plus rope belt) and boots (fur lining plus leather) all draw with the right textures on the right parts. A Geralt shirt (3 materials) was spawned but not looked at.
- **Bug found, and its first diagnosis was wrong:** black chessboard squares and soft dark blotches covered the building's walls, roof and window, clearest from a distance. I first blamed materials with no `Normal` (a flat 1x1 normal is now set for them; the window still showed a checker after that, so it was not the cause, though the fallback is harmless).
  **Cause:** `g_tAmbientOcclusion` was never set, and the stock complex shader reads the engine's black and purple error texture as an occlusion mask. Found with `tw3_matset g_tAmbientOcclusion white` on the live materials, which removed the pattern from the whole building at once. Textures themselves all loaded (`tw3_matinfo`, now fixed to read `g_tColor` and `g_tNormal`, lists every texture size; brick, planks and the building's maps also render correctly on a test box).
  The `tw3_shaderdemo` test box had the same unset input, which is the "checkerboard overlay on the plank cube" seen by the user.
  Fix: `MeshMaterials.Create` sets `g_tAmbientOcclusion` to white (the probe's demo box does too). **Deployed 16:05, not yet checked live in the mount's own build.**
- Contact shadows and the sun's shadows made no difference to the pattern (tested off).
- **Head LODs:** after the LOD-mask fix, forcing LOD 0 and LOD 1 each draws one complete head (LOD 1 a little coarser at the ear and chin), no doubled shell.
- **Glass:** the window material (a `.w2mi` with `Diffuse` = a frosted pane, no `Normal`, emissive parameters) is drawn opaque; transparency and emission are not implemented.
- **Normal maps:** the carved panels of the building show clear relief with the stock complex shader, and the strands read as raised with shading below their lower edges under a sun from above and behind the camera (sun rotation 58, 17). That fits a green channel that is not flipped, but it is a visual judgement on one texture, not a measurement. `tw3_standard` still has not been tried on meshes.
- **LODs:** the building declares `renderLODs [0, 10, 30, 50]` m. `lod-info` shows 35,137 / 14,947 / 7,361 / 3,198 triangles for LOD 0 to 3 (eight further position-only entries are per-LOD shadow geometry). Forcing each with `ModelRenderer.LodOverride` (works in the installed build) shows LOD 0, 1 and 2 complete and ever simpler, and **LOD 3 hollow: it has no chunk for material 0 (the plank walls)**, so walls and most of the roof are missing.
  Automatic switching works: with no override the building stays solid at 56 m and 71 m and shows the hollow LOD 3 at about 230 m. The engine seems to choose by screen size rather than by the declared metre distances (the large building stayed on lower LODs well past 50 m), not confirmed.
  Whether the original game covers the missing walls some other way (a merged distance proxy is likely) is unknown. Not checked: other meshes' LODs, a mesh whose chunks share one `Mesh` across LODs (the cow's chunks carry mask 3), pop-in at the switch.

## Live: tw3_standard, alpha test, blending (2026-10-02)
- `tw3_matinfo` shows every material of the building, head and torso on `shaders/tw3_standard.shader`. The thatch roof alpha-cuts (ragged edges, rafters visible). The deployed mount carries a rebuilt `tw3_standard` with `F_TRANSLUCENT` and `F_ADDITIVE_BLEND` (compiled by the editor without errors).
- Blending was tried on the fountain water and a glass ball: both have **no diffuse texture** (`color=1x1`), so at that point they drew as flat opaque pale surfaces. The opacity approximation (see FORMATS "Material graphs") was built and deployed afterwards (16:24) and is **not checked live**.
- Opacity cannot be decoded from the data files (see FORMATS); what is implemented is a guess (an `Opacity` parameter if present, else diffuse alpha, else a flat 0.5).
- **Checked live after the 16:24 deploy:** the translucent path works. The djin sphere (`fx/characters/djin/djin_sphere`) and the glass ball (`.../votive/witches/glassball`) are see-through and show the fountain behind them, and the fountain water is now a darker murky surface instead of flat opaque pale grey. Not checked: whether the amounts of transparency match the game, depth sorting between several blended objects, additive meshes other than the djin sphere (it looked alpha-blended, not additive; its graph set was not inspected).
- The real opacity expressions were then read out of the game's DXIL pixel shaders (FORMATS "Material graphs"). A build that applies them for the water, rivers, glow planes and m_world_transparency (new `tw3_standard` knobs: soft depth, fade out/in, fresnel, diffuse alpha mix) was deployed 20:08 and is **not checked live yet**; things to look at: the fountain water (soft depth should fade it at the basin edge and floor), whether `Depth::GetLinear` works in a translucent pass, and that nothing renders black or invisible.

## Live after the engine update to 26.10.02 (2026-10-03)
- The editor reported engine 26.10.02 (was 26.09.29). The mount loaded as before (same four `Registered` lines), the `tw3_standard` shader built on the old engine still ran, nothing rendered black or invisible.
- Sweeps: `tw3_modelsweep 500` 509 ok / 1 failed (the empty shadow mesh); `tw3_texsweep 400 .texarray` 359/359; `tw3_texsweep 1000` 1,014/1,014 including 5 R16F probe cubes (the first time R16F probes appeared in a sweep sample; they loaded).
- `tw3_layout array`: still no layout with mips matches (best 3 of 12), so texture arrays remain mip 0 only on 26.10.02.
- **Water with the real opacity profile (deployed 20:08, `transparent_reflective`):** the fountain water is now a dark translucent green-grey surface with the basin floor, pedestal and wall reflections visible through it; soft depth (`Depth::GetLinear`) works in the translucent pass (no errors, no black surface). Looked at from above and from a low angle. Not compared against the real game, and the river, glow plane and world-transparency profiles were not spawned (no test mesh looked at).

## Phase 4 live re-test (2026-10-02, after the loader fixes)
- Editor starts cleanly with `tw3_standard.shader` + `.shader_c` in the mount folder; `Material.Create( "x", "shaders/tw3_standard.shader" )` gave no error with the test project's copy removed, so the mount's shader is found.
- **Verified live:** the Skellige building (solid walls, stone/wood/thatch textures), fountain (grey stone), a hanging merchant sign (salamander emblem upright, so UV orientation is right) and a signpost all render correctly; the triangle winding swap and `g_tColor`/`g_tNormal` are right. A far view (~2,900 units) keeps the building intact.
- `tw3_modelsweep 500`: 510 sampled, 375 ok, 135 failed (failure causes not yet tallied; earlier samples were only skinned/empty meshes).
- Not yet done: `MeshLoader` still uses the stock complex shader (move to `tw3_standard`), normal-map channel layout check, confirming LODs actually switch.

## Live: skeletons, skinned parts and one animation (2026-10-03, build 26.10.02)
- Hand-made 3-bone strip with u8 blend indices bends under a two-frame animation (default and `tw3_standard` shaders). Probes in `tw3_editor_test\Code\Tw3SkelProbe.cs`.
- Geralt's head, a villager torso and a forearm piece load as skinned models in bind pose at consistent scale and height (82, 21 and 36 bones). Bending the `jaw` bone moves only the chin and lower lip (weight remapping verified by eye).
- `man_heavy_movement.w2anims` loads as a skeleton-plus-animations model (rig `man_base`, 94 bones, 4 animations of 39 frames); the torso part bone-merged onto it follows it; engine bone positions agree with the offline pose to 4 digits. Not verified: the walk looking right over a full cycle by eye, the root-motion removal, head parts (facial bones do not follow), interpolation, the bad tracks listed in FORMATS.md.

## Live: terrain tiles (2026-10-03, build 26.10.02)
`tw3_terrain levels/prolog_village <row> <col> <count>` (probe `Tw3TerrainProbe.cs`): 3 x 3 tiles show hills with no seams and real scale; 8 x 8 and the full 16 x 16 (256 tiles in 1.5 s) read as White Orchard from above (village and fields, river valley), north up, east right. Not verified: the match of any object to the terrain live (offline only), the colour map as a diffuse beyond a grey macro look, memory use, collision.

## Live: terrain ground splatting (2026-10-03/05, build 26.10.02)
- Tiles with `tw3_terrain.shader` and the per-slice ground textures (31 inputs at that time; 15 per tile since the remap, see the 2026-10-19 section): the first run drew the engine's error checkerboard (Attribute inputs, see ENGINE_NOTES), the second banded textures (array mips read slice-major), the third (mip-major fix) a plausible landscape in a 3 x 3 block: dark green grass, a trodden dirt path, a ploughed field, rock on steep slopes, red patches where the battlefield is, no visible tiling. The 16 x 16 view from above is dark with lighter dirt and rock patches (ground albedo is dark in the data; the minimal test scene's lighting adds to it).
- **Not verified:** the deployed build with the per-texture slope softness (`g_vSoft0..7` from `textureParams.val.x`) was deployed but never run; colour space (sRGB read assumed) and brightness against the game; the macro overlay blend look; the normal arrays (unused); memory use of 256 tiles with 15 + 15 ground textures each; how the tile edges look where neighbouring tiles disagree.

## Live: generated shaders, registry, village spawn (2026-10-19, engine 26.10.13a)
Editor opened by the user; run through the sbox MCP (`run_csharp` is the most useful tool: it runs C# on the main thread, so shader loads, scene counts and camera moves are one call each). Mount DLL = the 08:12 build.

**Results (all by running code, numbers from this session):**
- **Compile check:** the editor compiles a `.shader` dropped into `tw3_editor_test\Assets\shaders` in a background queue (log line `Compiling: shaders/x.shader (n/N)`, about 3 s per shader, 4 VS + 4 PS variants each) and writes the `.shader_c` and `.meta` beside it. All **148 gate-passing generated shaders compiled with 0 errors** (149 queued with one deliberately broken control; the control failed with `error[E30015]: undefined identifier` and wrote no `.shader_c`). The two gate failures (`keira_portal_m`, `ice_character_m`) were not compiled or deployed. Compiling all of them took about 7 minutes. `Tw3.Tool shader-gen-hlsl-check` (dxc) and the engine compiler agree on all 148 (no case where dxc passed and the engine failed).
- **Misleading log noise:** `Failed on-demand recompile ... reason: Invalid Dependency Information` and `Error loading resource file ... .shader_c (File not found)` are logged for every new shader when a material or MCP script touches it before the queue reaches it. They are **not** compile failures; a real failure prints `error[Exxxxx]` with the source line and leaves no `.shader_c`. `asset_info` / `asset_compile` do not know these shaders (`CanRecompile` false, `IsCompiled` false): do not use them as the check.
- **Deploy:** the 148 `.shader` + `.shader_c` + `.meta` and a registry made with `Tw3.Tool shader-gen-registry <dir of the 148 shaders> <out>` (155 lines, 148 shaders) were copied to `...\sbox\mount\witcher3\Assets\shaders`. **Do not ship the registry written by `all` or the one in `lead_merge\wave2`**: it lists 253 variants, 89 of which have no shader (it also names the two gate failures), so those materials would fall back to tw3_standard at best.
- **Finding, registry load time:** `MeshMaterials.generatedRegistry` is a `static readonly` initialised when the mount loads (log line `generated shader registry: ...` at startup). The registry therefore has to be deployed **before the editor starts**; copying it afterwards changes nothing until a restart. This session the map was empty (startup warning: no `tw3_gen_registry.txt`), so it was filled for the test through reflection from the deployed file (155 entries, same parse as the mount's). **The mount's own file reading and its `N entries from ...` log line were therefore not exercised.** Restart the editor with the registry in place to see it.
- **Village spawn** (`tw3_place_spawn levels/prolog_village 150`): 12 prefabs, 9,481 objects, 0 failed models, 22.5 s. Material slots by shader (counted from the scene): **14,009 on generated shaders, 772 on `tw3_standard`, 1 on `complex`**. No shader or material warning in the console. Frame time with the camera on a small view: 8.3 ms (120 fps cap), 5,189 draw calls, 6.76 M triangles.
- **Look:** thatch, planks, stone, fences and tents draw with their textures on generated shaders (screenshots from the main camera at about 20 m up). Alpha-tested thatch shows ragged holes, so `F_ALPHA_TEST` and the folded 0x4023 discard work. The holes show black (unlit interior or back faces seen through them); not separated from a black albedo, and not compared with the hand-written path (no `nogen` switch can be flipped live: `Switch()` reads `w3_groups.txt` at startup).
- **Roughness check:** two spheres with the same trim textures, one on the current generated `pbr_std` (roughness = normal alpha) and one on a copy with `1 - roughness` (the old mapping): **visible but subtle**. The `1 - gloss` sphere has a few sharper bright highlights along edges, the new one is flatter. This only shows the direction of the change in s&box's lighting, not that either matches the game; the game-side evidence for roughness = RT1.w is the traced shader, not this screenshot. A numeric readback (harness I) is still open.
- **`tw3_place_clear`** (probe fix H): `removed 12 prefab roots with 9481 objects`. The spawn stats (failed / mirrored / sheared) printed 0 / 0 / 0; whether the new prefab-name read yields real values was **not** checked (0 may also be the true value).
- **Terrain remap** (run last): all 64 tiles of rows 4-7 of White Orchard loaded in 23 s; tiles with the full 15 ground slices bound: (5,7), (6,8) to (6,11), (7,5) to (7,12), found by counting non-1x1 `g_tGround0..14` textures. Spawning `tw3_terrain levels/prolog_village 6 8 2` (four 15-slice tiles) drew without a crash or a warning; ground shows several textures with plausible overlay mixing. Seen in the shot: a thin dark line across one tile (possible seam or crack) and a dark overall ground (colour space still open). Not checked: whether the remapped ids pick the right textures, tiles with more than 15 ids compared before and after.
- **tw3_standard roughness fix (F):** the source copy was compiled in the test project (compiled without error) and deployed with its `.shader` into the mount; the previous `.shader_c` is kept in `%TEMP%\lead_stage\tw3_standard.shader_c.bak`. It is in use by 772 slots after the next editor start; not looked at.
- Scene `minimal` was not saved (`SceneHasUnsavedChanges` false after `play_stop`); test objects were deleted; the temporary test shaders were removed from `tw3_editor_test\Assets\shaders` (the 148 generated ones and their `.shader_c` files remain there untracked, plus `tw3_standard`).

**Tool tips for next time:** `read_console` `since` returns the *last* N entries when the cursor is stale, use `filter` for one command's line; do not call `describe_toolset` on `scene` or `asset` (tens of KB); `play_start` is needed before `tw3_place_spawn`; set `CameraComponent.ZFar` and the main camera's `GameObject` position by `run_csharp`, then `camera_screenshot` (the main camera is the object `Camera`, not `editor_camera`).
