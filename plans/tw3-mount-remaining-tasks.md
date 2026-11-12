# Witcher 3 mount: remaining tasks and live status

Companion to `tw3-mount-full-map.md` (strategy) and `i-want-to-create-crispy-reef.md` (phases 1-5 history).
This file is the working checklist. It is updated each time a subagent finishes. Last updated: 2026-10-19, after the MiMo wave (registry wiring + wave 1 shaders + S4) merged and the terrain crash fix was verified live.

Working rules in force:
- The lead only orchestrates: dispatches subagents, copies files, builds, deploys, runs live editor tests through the MCP. No project code is written by the lead.
- Subagents get explicit, distinct private directories (`%TEMP%\<name>_work`) and copy results to `%TEMP%\lead_merge\<file>.<key>`.
- Subagents cannot reach the editor, so live tests run through the lead's MCP connection.
- Every editor crash costs a manual restart (about 6 minutes). Order live tests from lowest to highest crash risk.
- Subagent numbers are re-run by the lead before they are trusted (this wave: numeric gate 150/148/2 reproduced, registry consistency checked, foliage and vbrush sweeps re-run and matched).
- Nothing is committed. Commit only when asked.
- Subagent model this wave: MiMo 2.6 Pro (Claude weekly limits reached). The cn and sgp regional endpoints returned 401 Invalid API Key; everything ran on `xiaomi-token-plan-ams/mimo-v2.6-pro`. If a future wave uses cn/sgp, fix the keys first.

## Legend
`[ ]` not started, `[~]` in progress, `[x]` done and verified, `[!]` blocked or failed.

## 1. In progress now
- [~] **Editor restart pending** (one restart loads build C: terrain compaction C# + generated-shader registry wiring + S4 decoders, 734 KB, deployed 08:12). The running editor still holds build A (05:13) with the new 32-slot terrain shader. After the restart: terrain splat visual checklist, generated shaders selected on real meshes (registry), masked-graph alpha test.
- [~] **Terrain compaction** — merged and crash-verified live. Per-tile remap (15 diffuse + 15 normal + control + macro = 32 textures) in `TerrainLoader.ReadControl`/`MeshLoader.CreateTerrain`, defaults bound to every unused input, `tw3_terrain.shader` at 15 slots with `g_vVal`/`g_vValB` remapped. **Live result: `tw3_terrain levels/prolog_village 8 8 3` drew 9 tiles in 0.1 s without a crash** (the same draw killed the editor with the 64-slot shader). White Orchard splat renders: grass, fields, roads, pond, sun-facing slope shading. The remap itself (drop of ids beyond 15, nearest-by-usage) is in the deployed C# and gets its first live test after the restart.

## 2. Live test battery
Order, safest first. Done this session (engine 26.10.13a):
- [x] Registration lines and `compile_status`: all 7 lines correct, 5725 placement prefabs, 10 worlds.
- [x] Texture sweep `tw3_texsweep 2500` (2,720 sampled, 0 failed) and `tw3_texsweep 100 .w2cube` (18/18).
- [x] Model sweep `tw3_modelsweep 300`: 302 ok / 1 fail (`dlc/bob/.../shadow_mesh_52x52` — its .vmdl_c is not generated; note for the model loader). Textured prop renders correctly (gamma chain + gloss).
- [x] Sound sweep `tw3_sndsweep 300 loose` (359 ok, 0 failed) + `sbox-dev.log` scan: no new exceptions; known noise only (`vmdl_dummy` extension errors from the anim dummy materials, `reference_level_diffuse.texarray.slice0` missing slice).
- [x] Generated `pbr_std` vs `tw3_standard` through `tw3_shaderdemo`: **after the wire2 probe fix the generated shader renders correctly** (binds `g_t_Diffuse`/`g_t_Normal`), A/B box pair on identical inputs is visually near-identical. Roughness mapping (`1 - gloss`) still an assumption — a dedicated specular A/B remains open.
- [x] Placement: `tw3_place_stats` matches the offline table to the digit (32,501 rows / 18,462 placed / skips 10,050 + 2,577 + 1,283 + 111 + 18). `tw3_place_spawn levels/prolog_village 150` (9,481 objects) and radius 0 full world (257 prefabs, **18,462 objects**, 21 s) both spawn and render; the prefab-clone route works. Full village verified by eye.
- [x] Terrain draw (crash check): 9 tiles, no crash — see §1.
- [ ] Terrain splat visuals after restart: brightness, slope rock, per-texture softness, tile seams at 15-id boundary, rim at grazing angles, ground normals. Check a >15-id tile for the dropped-id remap (≤2.05 % of base texels expected to change).
- [ ] Registry-selected generated shaders on real meshes (spawn village again; expect `witcher3: generated shader registry: N entries` line at first use).
- [ ] Masked graphs (0x4023 fold) on a real alpha-tested mesh (foliage/cutout), cutoffs 0.33/0.7/0.17/0.2.
- [ ] Roughness mapping decision (`1 - gloss` is an assumption).

## 3. Shader generator — wave 1 merged
Pipeline, gates and wave 1 are done. Lead re-verified: `shader-gen-verify-all` = **150 files, 148 PASS, 2 FAIL** (matches), registry 155 variant lines / 148 unique shaders, every referenced shader present, gate failures not referenced.
- [x] Registry selector wired into `MeshLoader` (wire2): `Traits.Textures`, `GraphFlags.Inputs` with generator-identical defaults (omitted scalar = 1.0), registry reader (`tw3_gen_registry.txt`, mounted content or `<mount>\Assets\shaders`), selection by `(graph, ATDB flags)`, features `F_ALPHA_TEST`/`F_TRANSLUCENT`/`F_ADDITIVE_BLEND`/`F_RENDER_BACKFACES`, every declared input bound (grey/flat defaults). `TerrainLoader.cs` byte-identical (verified by diff).
- [x] Masked (0x4023) pass decided: **fold** — every graph with a 0x23 depth PS also has 0x4023; the discard is folded into the colour shader behind `F_ALPHA_TEST` (25 shaders folded, folds gated at 0 error). LOD dither/fade/clip-sphere dropped and noted.
- [x] Wave 1 generated: 150/150 colour graphs (36,524 mesh uses), 148 gated PASS (worst 5.59e-7 vs limit 1e-5), 2 FAIL stay hand-written (`keira_portal_m` 1.30e-4 tracer-vs-interpreter; `ice_character_m` ddx/ddy not evaluable) — their `.shader` files sit in `failed_gate\` so the registry cannot select them.
- [x] Alpha cutoffs confirmed from traces: pbr_std 0.33, tint/colorshift 0.7, hair_simple `sat(Diffuse.a + MaskAdd) < 0.17`, **ghost_under 0.2** (the 0.17 figure in earlier notes was wrong; traced value wins — docs corrected).
- [ ] Compile-check the emitted HLSL live in the editor (148 shaders, none has been through the s&box compiler yet — NEEDS-EDITOR-COMPILE; the blended/additive set is structurally checked only).
- [ ] Gate gaps: `ddx`/`ddy` not evaluable (`ice_character_m`), `keira_portal_m` 1.3e-4, interpreter-fed nodes in 69 of 121 earlier passes, unresolved phis emitted as 0, colour-shift matrices default to identity (assumed), `roughness = 1 - gloss` (assumed).
- [ ] Terrain graph (hull/domain stages) not generated yet.
- [ ] Lighting pass undecoded: specular F0 and the true roughness mapping are open.
- [ ] 4 graphs did not fold masked: `pbr_std_wear`, `pbr_std_wear_paint` (their uses are never alpha-tested), `pbr_spec_tint_mask_det_flow`, `toad_pbr_std` (material discards need unexpressible inputs — recorded as gaps).

## 4. World
- [x] S4 decode merged (MiMo): `.flyr`/`.vbrush` foliage (`W2Vegetation.cs`, 16,616 .flyr + 148 .vbrush, 21,054,060 instances = 2,032,555 tree + 19,021,505 grass; White Orchard 836 cells / 769,833; lead re-ran the sweep and matched), `.srt` trees (546/546, structural only — geometry payload not decoded), `.env` environment/sky (`W2Env.cs`, 752/752, 250,439 flattened params incl. `m_sky`/`m_water`), water (`W2Water.cs`, `minWaterHeight` per tile + 264 water-ish meshes). Probes: `foliage-sweep`, `srt-sweep`, `env-sweep`/`env-dump`, `water-sweep`. Docs: `docs/S4_WORLD.md`.
  - Open in S4: `minWaterHeight` semantics ambiguous (White Orchard tiles read −37 while the river surface is ~+2 m), `.srt` geometry undecoded, foliage instance transforms not yet engine-side.
- [ ] Vegetation engine loader (grass/tree instancing from `.flyr` + `.srt`), water surface rendering, sky from `.env`.
- [ ] Placement follow-ups: the 432 layer components with no sector twin; default for the 2,848 objects in initially hidden layers; collision; bone-attached characters, cloth, decals, particles.
- [ ] **Probe fix needed**: `tw3_place_clear` and the spawn's failed/mirrored/sheared counts are broken — the mount bakes "tw3_place tile R_C: N objects, F failed..." into the prefab root name, but the engine replaces the root name with the file stem on `GameObject.Clone`, so the parse yields vacuous zeros and `clear` matches nothing (cleanup works via `play_stop`). Fix: pass the stats another way (e.g. a child object named `stats|...`) or clear by prefab path prefix. The model-failure count is separately verified offline (0 unresolved hashes) so no data is lost.
- [ ] Streaming structure (S5): sector and area structure, load/unload schedule, memory budget.
- [ ] Other 9 worlds. Novigrad, Skellige and Bob have many tiles over 15 ground ids, so the compaction budget needs revisiting there.
- [ ] Collision: the convex-hull WIP is uncommitted and untested; terrain collision not started; `collision.cache` deferred.

## 5. Characters and animation
- [ ] Entity assembly for proper rigs and part lists.
- [ ] Facial and cloth animation.
- [ ] Interpolation unverified; 9 junk animation buffers unrecoverable (static first-frame pose); `.w2cutscene` not decoded.

## 6. Phase 7 (not started)
- [ ] Geralt controller, locomotion mapping, NPCs, `.w3strings`.
- [ ] Wrap everything in an s&box game/gamemode (multiplayer needs the same mount enabled on every client).

## 7. Housekeeping
- [ ] Dependency-ordered commits (only when asked). The tree holds the collision WIP, wave 1, shaders, placement, generator, registry wiring, S4. `tw3_editor_test/Assets/scenes/minimal.scene*` stays out.
- [ ] Docs: add the 64-slot per-draw texture finding to `ENGINE_NOTES.md` (crash: `CTextureManagerVK::GetImageViewForMipLevel`, 64-bit dirty slot mask wraps at slot ≥ 64; fix = ≤ 32 declared textures per material); note the `camera_screenshot` vs `editor_camera_screenshot` scene-context gotcha and the ZFar tip; update `TESTING.md`, `TOOLS.md`, `README.md`, `CLAUDE.md` open items.
- [ ] Known visual artifact: white speckles on some surfaces (normal-map green channel / gloss) — still open, visible on meshes and terrain.
- [ ] Deploy hygiene: mount DLL backups currently `witcher3.dll.old` (05:13 build A) and `witcher3.dll.compaction0630` (06:30 build B); the live file is build C (08:12).

## 8. Done (verified)
- [x] Wave 1 (2026-10-19): `.w2ent` decoder (24,098 files, 0 failures) and White Orchard placement table (32,501 rows); animation decode gaps (all 25,308 animations decode; orientation 2,089,481 of 2,089,482 plausible); shader formulas with evidence (`docs/SHADER_FORMULAS.md`). Verifiers re-run by the lead.
- [x] Terrain compaction merged + crash fix verified live (9 tiles drawn, no crash, splat renders).
- [x] Registry wiring merged (generated shaders bind correctly; live A/B vs tw3_standard near-identical).
- [x] Wave 1 shaders merged (150 generated, 148 gated PASS at ≤ 5.59e-7, masked fold decided and gated).
- [x] S4 merged (foliage/trees/env/water decoders + probes + docs; sweeps re-run by the lead).
- [x] Shader generator pipeline built and wired; `tw3_standard` and `tw3_terrain` compiled on engine 26.10.13a.
- [x] Crash forensics, terrain slot-usage tool (`terrain-slot-usage`), binding-limit test kit (`%TEMP%\lead_merge\limit_kit`, not run).

## 9. Changelog
- 2026-10-19: file created. Terrain compaction dispatched on anthropic-team after a 429 rate limit on anthropic-pro. Live battery pending on the compaction deploy.
- 2026-10-19 (later): terrain compaction completed on anthropic-pro-2 (after two 429s), merged, deployed as build B. `docs/TERRAIN_SLOTS.md` merged. Placement spawn verified (18,462 objects full world).
- 2026-10-19 (MiMo wave): Claude weekly limits reached — dispatched on MiMo 2.6 Pro (ams; cn/sgp keys invalid). Three runs completed and merged: wire2 (registry wiring into MeshLoader, probe fix), wave1 (150 shaders, masked fold, cutoffs corrected to ghost_under 0.2), s4 (foliage/env/water decoders). Lead re-ran all three verifiers and matched. Build C deployed. Terrain crash fix verified live (no crash on the 9-tile draw). `place_clear`/spawn-stats parse bug found (engine replaces prefab root names).
