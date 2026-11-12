# Shader generation overhaul - plan

User decisions (2026-10-19): accuracy = **match the game's look in-engine**; noticed differences = colour/tint, specular/shininess, normals/bump, transparency/cutouts; scope = **full pipeline** (vertex + pixel + lighting model + terrain/water/sky); ground truth = numeric gates **plus engine readback** (render in s&box, read pixels, compare with an offline reference).
Subagent model: Sonnet 5.5 medium on anthropic / anthropic-pro / anthropic-pro-2 / anthropic-team. Subagents have NO editor/MCP access (verified: the sbox MCP is not in their allowlist) - every live engine step is the lead's.

## Why the generated shaders are not accurate (investigated)
The numeric gate (148/150 PASS, <=1e-5) only proves that our emitted expression equals the game's own IR interpreter for the G-buffer OUTPUTS. It does not prove the look matches, because:
1. **Lighting is not the game's.** Only RT0/RT1/RT2 (albedo, normal, gloss/spec) are mapped onto s&box `m.Albedo/Normal/Roughness`; s&box lights the surface with its own PBR. Specular F0, roughness mapping (`1-gloss` is ASSUMED), ambient/sky, sun, shadows, tone mapping: the game's deferred lighting + post passes are undecoded.
2. **Unmapped constants**: every other `cbN[row]` is an input defaulting to 0 and flagged unmapped; wetness `cb2[0]`, colour-shift palettes (assumed identity), `cb0[9].w`, fog `cb12/cb13`, object-space normal approximated, `SV_IsFrontFace` fixed to 1.
3. **No vertex stage**: wind/foliage bending, vertex displacement, vertex-colour use, skinning, LOD fades are missing; interpolants classified structurally.
4. **Masked/blended permutations**: alpha cutoffs folded behind F_ALPHA_TEST (0.33/0.7/0.17+MaskAdd/0.2), blended opacity only exact for some graphs; depth/soft-particle inputs approximated.
5. **Unevaluable ops**: ddx/ddy (ice_character_m), 1.3e-4 tracer-vs-interpreter gap (keira_portal_m), unresolved phis -> 0, 69 of 121 early passes had interpreter-fed nodes.
6. **Engine side unverified**: 147 of 148 generated shaders never compiled by the s&box compiler and never deployed to the mount (only pbr_std_25 is); registry path never ran on real meshes; sRGB/gamma and tangent-sign (speckle) issues open.
7. **Architecture**: the generator is a set of partials of the 1,600-line `ShaderAlphaProbe.cs` probe (tracer types private), command/probe/library concerns mixed, no unit-level regression harness besides `shader-gen-verify-all`.

## Target architecture (Tw3.Tool/ShaderGen/ -> later Tw3.Core/Shaders/)
Stages as separate modules with explicit data types: `DxilReader` (dxc dump + IR parse) -> `Tracer` (symbolic, expression DAG) -> `ExprGraph` (serialisable `.expr.json`, pure data) -> `Interpolants` (vertex-stage classification) -> `ConstantMap` (cbN[row] semantics table, data-driven) -> `LightingModel` (game lighting -> s&box) -> `HlslEmitter` -> `Registry` -> `Verify` (gate) -> `Readback` (engine comparison). Keep command names; keep `shader-gen-verify-all` = 150/148/2 as the regression gate at every step.

## Phases
- P0 Refactor + regression harness (no behaviour change; gate must stay 150/148/2, byte-identical `.expr.json` for a sample).
- P1 Lighting model decode: GBuffer layout RT0..RT3, deferred lighting shaders (sun, ambient, IBL, specular F0, roughness mapping, shadow, tonemap/post), write formulas + numeric reference implementation.
- P2 Constant semantics: which cb rows each graph reads across all 150 graphs + frame constants (cb0/cb1/cb12/cb13): names, defaults, per-instance vs global; colour-shift palette, wetness, fog, time.
- P3 Vertex stage: classify all vertex shaders (static / wind / skinned / displaced / billboard), decode wind parameters, emit s&box vertex code (or decide what s&box cannot express).
- P4 Lighting emulation in s&box: either map to s&box PBR with measured corrections, or emit a full custom forward shader reproducing the game's lighting; decided by P1 numbers + readback.
- P5 Engine readback harness: probe renders a known surface/light setup in s&box to a texture, reads pixels back, compares with the offline reference (CPU evaluation via the interpreter + P1 model); screenshots as secondary evidence. (lead runs live)
- P6 Coverage: terrain graph (hull/domain), water, sky, character/skin/hair graphs, blended opacity exactness, remaining 2 gate failures (ddx/ddy evaluator, keira tracer gap).
- P7 Ship: compile-check all generated shaders in the editor (<=32 declared textures each), deploy shader + registry to the mount, live A/B vs game reference captures.

## Wave 1 (dispatched now; all offline, private copies, deliverables in %TEMP%\lead_merge\)
- A refactor (anthropic): owns Tw3.Tool/ShaderGen/** and the split of ShaderAlphaProbe.cs. Gate unchanged.
- B lighting decode (anthropic-pro): new Tw3.Tool/Lighting*.cs + docs/SHADER_LIGHTING.md.
- C constants survey (anthropic-pro-2): new Tw3.Tool/ConstProbe*.cs + docs/SHADER_CONSTANTS.md + data table.
- D vertex-stage survey (anthropic-team, fallback anthropic): new Tw3.Tool/VertexProbe*.cs + docs/SHADER_VERTEX.md.
Program.cs dispatch lines: B, C, D each add distinct lines in their private copy; lead merges with `git merge-file`.

## Status
- [ ] A  - [ ] B  - [ ] C  - [ ] D  - [ ] P5 harness (after P1)  - [ ] P7 deploy

## Wave 1 results (all re-run by the lead and matched)
- A refactor: DONE+MERGED into repo (Tw3.Tool/ShaderGen/*, ShaderAlphaProbe.cs 1599->435 lines, 4 old partials deleted). Lead: build 0/0, verify-all 150/148/2 worst 5.59e-7, selftest PASS (40 results), pbr_std + pbr_std_tint_mask_det output byte-identical to the pre-refactor generator. `shader-gen-selftest` Program.cs line still to add.
- B lighting: sun path verified vs the game's own shader (120 vectors, diffuse 1.23e-6, spec 1.62e-6). Findings: tiled compute lighting, RT1.w = ROUGHNESS (current generated `Roughness = 1 - gloss` is INVERTED), F0 = pow(RT2,2.2), Oren-Nayar diffuse + GGX, no tonemap/fog in the pass. Files: Tw3.Tool/Lighting{Ir,Reference,Verify}.cs + docs/SHADER_LIGHTING.md, 2 dispatch lines (in lighting_report.md). NOT yet merged.
- C constants: lead re-ran const-probe, byte-identical (150 graphs, 20,780 rows). cb2[0] FxParams default 0 divides by zero -> use (0,1,0,0); cb0[9].xyz = sun direction needs mapping; colour-shift identity OK. Files: Tw3.Tool/ConstProbe{,Trace}.cs (partials of ShaderAlphaProbe; adapt to A's refactor), docs/SHADER_CONSTANTS.md + 2 tsv. NOT yet merged.
- D vertex: 98.3% of mesh uses are pure transform; NO wind in material graphs (trees/grass = .srt SpeedTree, no shaders); vertex animation only in effect graphs (hair sway, ghost wobble, river offset); skinning 26% uses engine skinning. P3 shrinks to hair/ghost/river + SpeedTree handled in the vegetation loader. Files Tw3.Tool/VertexProbe*.cs + docs/SHADER_VERTEX.md. NOT yet merged.

## Wave 2 (next)
- E integrate (merge B,C,D probes onto A's refactor; Program.cs lines; build 0/0; adapt C partials).
- F generator fixes: roughness = RT1.w mapping, g_vFxParams default (0,1,0,0), g_vTw3_LightDir, regenerate 150 shaders, gate stays 148/2.
- Then P4/P5 (lead live): readback harness + A/B vs reference.
