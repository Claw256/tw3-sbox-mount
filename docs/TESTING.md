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

## Offline validation recipes that worked
- **Sound:** convert to Ogg and decode with `ffmpeg -v error -i x.ogg -f null -` (0 errors for all 863 loose Vorbis); `ffprobe` durations equal samples / rate; `-af astats` / `volumedetect` for level sanity.
- **Textures:** `tex-png` and look at it; `bc-verify` against ffmpeg's DDS decoder; for cubes, contact sheets under each layout hypothesis, then compare the engine's readback to offline numbers.
- **Containers:** check every consistency the format offers (sizes add up, tables end where the next begins, CRCs match) and sweep **all** files, not a sample.
- **Meshes:** `mesh-sweep` (every non-skinned mesh, consistency checks), `mesh-png` and look at it (building, fountain and a hanging corpse were checked this way), winding measured against the stored normals over 56 million triangles.
- **CR2W values:** `cr2w-sweep` requires every property value to consume its bytes exactly; types that do not fit stay raw and are tallied, so gaps are visible rather than silent.

## Known gaps in testing (be honest about these)
- **Phase 4 models have not been loaded in the engine yet** (the editor needs a restart to load the new `witcher3.dll`). Unchecked live: axis conversion, triangle winding as the engine sees it, UV orientation, `Texture.Load` from inside a model loader, the stock `shaders/complex.shader` input names (`Color`, `Normal`), whether one engine `Mesh` can be added to several LODs, normal-map channel layout.
- Geometry was checked offline only (consistency sweep plus software renders of four meshes).
- Nobody has **listened** to any decoded audio. PTADPCM has no independent decoder to compare against.
- The editor Asset Browser's **Mounts** section has not been checked by eye (the MCP cannot see mounted assets).
- `SoundFile.Duration` is unusable for mounted sounds, so engine-side lengths are unchecked (lengths were verified offline).
- Array mip levels cannot be tested because arrays are uploaded with one mip.
