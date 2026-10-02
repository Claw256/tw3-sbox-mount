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
| `tw3_cubecheck <n> [filter]`, `tw3_cubemeans <path>` | Read back RGBA8 (or R16F) cubes at every mip and compare with offline numbers. |
| `tw3_layout cube\|array` | Experiment: find the engine's byte order for cube/array data with unique colours per face and mip. |
| `tw3_r16test`, `tw3_pcmtest` | Experiments: R16F readback behaviour; PCM sound creation at various lengths and channel counts. |
| `tw3_snd <path>`, `tw3_sndsweep <n> [filter]`, `tw3_play <path>` | Load a mounted sound / sweep sounds and count unplayable ones / play one (play mode) and report the handle. |
