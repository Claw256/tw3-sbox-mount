# Next steps (short brief) - 2026-10-19

## State
- Repo has: shader-generator refactor (A), lighting/constants/vertex probes (B/C/D, integrated by E), generator fixes (roughness = RT1.w, `g_vFxParams` default (0,1,0,0), `g_vTw3_LightDir`). Both projects build 0 warnings / 0 errors; `shader-gen-verify-all` = 150 files / 148 PASS / 2 FAIL.
- 150 regenerated shaders are in `%TEMP%\lead_merge\wave2\` (not in the mount). Three are copied to `tw3_editor_test\Assets\shaders` but never compiled.
- Editor was closed (clean shutdown 15:26), so no live test has run since. Nothing is committed.
- Blur investigation: no data, engine-streamer or shader cause found (`tw3-blurry-textures.md`). Waiting on the user to point to an example. Possible cause: DLSS Performance (`r_dlss_quality 1`).

## When the editor is reopened (lead, live, via sbox MCP)
1. Compile-check the three dropped-in shaders; fix or quarantine any that fail.
2. Compile the other 145; each must declare 32 textures or fewer. Failures go to `failed_gate`.
3. Deploy the compiled shaders + `tw3_gen_registry.txt` to `...\sbox\mount\witcher3\Assets\shaders`. The DLL is already current (08:12 build); a restart is needed only if C# changes.
4. Spawn the village (`tw3_place_spawn levels/prolog_village 150`). Check the registry log line and that generated shaders render. Do the masked-alpha test on a cutout mesh.
5. Roughness check: compare screenshots before and after the fix.
6. Terrain remap check on a tile with more than 15 ground ids (run last, crash risk).

## Subagent work (offline, Sonnet 5.5, private copies, no editor)
- F: fix hand-written `Assets\shaders\tw3_standard.shader`. Replace `1 - gloss` (lines ~178-179) with roughness = normal alpha, and update the "ASSUMED" comments.
- G: doc cleanup from the review: `TERRAIN_SLOTS.md` ("not implemented"), `ENGINE_NOTES`, `TESTING`, `CLAUDE.md`, `NEXT_SESSION_PROMPT.md` (31 -> 15 slots, 64-slot crash finding, `editor_camera_screenshot` tip, `shader-gen-verify-all` needs the expr_json dir argument).
- H: probe fix for `tw3_place_clear` and the spawn stats. The engine replaces the prefab root name on clone, so keep stats in a child object or track the roots.
- I (after the compile check): readback harness. Render a known surface and light in s&box, read the pixels back, compare against `LightingReference.cs`.
- Later phases: P4 lighting emulation, P6 coverage (terrain, water, sky, characters), then vegetation loader, collision, streaming (S5), other worlds.

## Needs from the user
- Reopen the editor on `tw3_editor_test` with `AI.EnableMcpCommunication` on.
- An example of the blurry texture (screenshot or location), or try `r_dlss_quality 4` in the live view.
- Optional: in-game Witcher 3 reference screenshots of White Orchard props for lighting calibration.

## Rules
- The lead writes no project code; subagents implement. The lead re-runs every subagent number before merging.
- Never save `minimal.scene`. Never kill the editor. Commit only when asked.
