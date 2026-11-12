# Shader generator (`Tw3.Tool shader-gen`) - findings and spec

Generates s&box `.shader` files from the game's own compiled pixel shaders instead of hand-writing them. Built on the symbolic tracer and IR interpreter of `Tw3.Tool\ShaderAlphaProbe.cs`
(see `docs\SHADER_FORMULAS.md`). Code: `Tw3.Tool\ShaderGen\` (partials of `ShaderAlphaProbe` so they can use its private tracer types). **Nothing here has been compiled by the s&box shader compiler yet** (editor only); what was checked by running code is stated per item.

## 1. Commands

```
Tw3.Tool shader-gen <graph path or unique substring> <tagHex> [outDir]
Tw3.Tool shader-gen-sweep [outDir] [graph substring...]
```
`shader-gen` writes `tw3_gen_<slug>_<tag>.shader` and `tw3_gen_<slug>_<tag>.expr.json` into `outDir` (default `<TW3_SCRATCH>\shadergen`; **never write them into the repo**: they are derived from shader disassembly).
`<slug>` = the graph path (without `.w2mg`) lowercased with every non-alphanumeric character replaced by `_`, trailing `_` trimmed; `<tag>` = lowercase hex without `0x` and without leading zeros
(`engine\materials\graphs\pbr_std.w2mg` tag `0x25` -> `tw3_gen_engine_materials_graphs_pbr_std_25`). It prints status, notes, approximations and the numeric self-check.
`shader-gen-sweep` does the 120 blended graphs of `shader-alpha-sweep` (the forward main tag of each, usually `0x21`) and writes `gen_status.tsv` (status, mesh count, blend mode, tag, node count, alpha/colour exactness, JSON check error, approximations).
Re-run: `set TW3_SCRATCH=<scratch>` then `dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll shader-gen 'engine\materials\graphs\pbr_std' 25` (the whole sweep takes about 15 s once `dxc` disassemblies are cached).

## 2. Pipeline

1. Metadata record of the graph with the requested tag (first by file offset that has a pixel shader); the same record's vertex shader key.
2. Pixel shader: `dxc -dumpbin` (cached) -> `ParseIr` -> `Tracer { ModelMemory = true }` (the same settings as `shader-dump`, so the numbers match `TW3_DUMP_VERIFY=1`). Every output component of every `SV_Target` and every discard condition becomes an expression DAG.
3. Vertex shader of the record: every vertex output (TEXCOORDn.c) the pixel shader reads is classified (section 3).
4. Emission: DAG -> straight-line HLSL (section 4), `.shader` skeleton modelled on `tw3_standard.shader`, `.expr.json` (section 5), then the self-check (section 6).

## 3. Interpolant classification (vertex shader of the same record)

Each pixel-shader `TEXCOORDn.c` is matched to the vertex shader's output `TEXCOORDn.c` and classified structurally by the leaves of its expression tree (not by position, so it works for all families):

| vertex output expression | meaning | s&box expression |
|---|---|---|
| constant | constant (e.g. the 0 `TEXCOORD2.xyz` of pbr_std, 1 for a missing vertex colour) | the constant |
| a bare `TEXCOORD0` vertex input | UV0 | `i.vTextureCoords.xy` (`TEXCOORD1+` inputs: `.zw`, flagged unmapped) |
| bare `COLOR` input | vertex colour | `i.vVertexColor` |
| `POSITION` + world matrix rows `cb2[0..2]` (+ dequantisation `cb2[8..9]`) | world position component = the matrix row | `vWorldPosM.c` = `Tw3ToRed( i.vPositionWithOffsetWs + g_vCameraPositionWs ) * 0.0254` |
| `NORMAL` / `TANGENT` / `NORMAL x TANGENT` through the same rows (behind a `rsqrt` normalisation) | world normal / tangent / bitangent component | `Tw3ToRed( i.vNormalWs / vTangentUWs / vTangentVWs )` |
| `NORMAL` input only, no matrix | object-space normal (m_fake_light_volume) | **approximated by the world normal, flagged unmapped** |
| uses `cb1[45..48]` | current clip position | not needed (velocity, clip sphere): mapped, unused |
| uses `cb1[49..53]` or `cb2[4..6]` | previous clip position | same |
| uses `cb1[10]` | view-space depth | `flViewZ` = `Depth::Linearize( Depth::Normalize( i.vPositionSs.z ), i.vPositionSs.xy ) * 0.0254` (as `tw3_standard`) |
| uses frame constants `cb12/cb13` | fog colour and amount | **default 0 (no fog), flagged unmapped** |
| `POSITION` with extra inputs (vertex displacement) | displaced world position | the undisplaced position, flagged unmapped |
| anything else | unclassified | 0, flagged unmapped |

Pixel inputs that are not interpolants: `SV_Position0.xyz` -> `i.vPositionSs`, `SV_IsFrontFace0` -> constant 1 (front-facing; the back-face reflection of pbr_std is not applied; **not flagged**, `S_RENDER_BACKFACES` is needed to have `i.face`).

**Axes and units.** The mount converts RED (x, y, z) metres to engine (y, -x, z) inches (`docs\ENGINE_NOTES.md`; `tw3_terrain.shader` does the same). All world-space vectors and positions are converted back to the game's frame (`Tw3ToRed( v ) = ( -v.y, v.x, v.z )`, positions times 0.0254) before the traced maths runs,
because the game mixes them (`dot( N, camera - position )`); a world normal that comes out is converted forward again with `Tw3FromRed( v ) = ( v.y, -v.x, v.z )`. **Assumption:** meshes use the same conversion as the terrain; not tested in the engine.

## 4. Mapping and emission

* **Leaves.** `const` -> literal. Material parameter (`cb4[row]`) -> `g_fl_<name>` (scalar) or `g_v_<name>.c` (vector/colour), `<name>` = game name with non-alphanumerics replaced by `_` (`ColorShift_ KeepGray` -> `ColorShift__KeepGray`); scalar-vs-vector comes from the graph's parameter chunk type (`CMaterialParameterScalar / Vector / Color`), else from how many components the shader reads.
  Defaults are baked into `Default()`: scalar = the graph's `scalar`, **1.0 when omitted** (`SHADER_FORMULAS.md` section 1); colours = the graph's colour / 255; vectors = the graph's vector, 0 if omitted. The mount binds instance values by name.
  Texture parameters -> `g_t_<name>` with `CreateInputTexture2D( Tw3_<name>, Linear, 8, ... )`, `SrgbRead( false )` (raw bytes, the gamma handling is part of the expression), default grey (normal map default `0.5, 0.5, 1`), anisotropic wrap sampler `g_sSampler0` like `tw3_standard`.
  Samples are grouped per (texture, coordinates) into one `float4 vS<n>` and read by channel. `sample` -> `Tex2DS`, `sampleLevel/Bias/Grad` -> `g_t_x.SampleLevel / SampleBias / SampleGrad( g_sSampler0, ... )`. Cube maps, texture arrays, `sampleCmp`, `textureLoad` and non-parameter textures are **not supported**: replaced by a constant and flagged.
* **Globals** (pixel stage): `cb2[2]` -> `g_vFxTint` (default 1,1,1,1), `cb2[0]` -> `g_vFxParams` (default 0), `cb0[9].w` -> `g_flDayNight` (default 1), `cb0[0].x` -> `g_flTime` (the built-in), `cb1[36].xyz` (camera) -> `Tw3ToRed( g_vCameraPositionWs ) * 0.0254`, `cb0[1].zw` -> `g_vInvViewportSize`.
  The scene depth: any `1 / ( linearisation of a t15 read )` node is replaced by `flSceneZ` = `Depth::GetLinear( i.vPositionSs.xy ) * 0.0254` (the clamp the shader puts around it stays).
  Every other `cbN[row]` is declared as an input `g_vTw3_cb<N>_<row>` (float4, default 0) and **flagged unmapped**; the colour-shift palette rows `cb2[7..9], [11..13]` default to an assumed identity.
* **Expression code.** One statement per shared or large operation (`flT<n>`, `iT<n>`, `bT<n>`), everything else inlined and fully parenthesised; branches that the tracer resolved are `select` (`?:`), so both sides are always evaluated.
* **GBuffer permutation (tag low nibble 5, three targets: pbr_std 0x25):**
  `RT0.rgb` -> `m.Albedo = pow( saturate( x ), 2.2 )` (the game stores gamma, section 1.4); `RT1.xyz` -> `m.Normal`: the traced expression has already applied the frame from the interpolants (`n.x T + n.y B + n.z N`), so it is a world normal in the RED frame, stored best-fit encoded (`0.5 n / max|n| * LUT + 0.5`);
  the generator replaces the LUT read by 1 (it only scales the vector) and decodes with `normalize( rt1 * 2 - 1 )` -> `Tw3FromRed` (**deviation from the task text:** `TransformNormal` is not used because the frame is already inside the expression; the green-channel question of the normal map stays open); `RT1.w` -> `m.Roughness = saturate( RT1.w )`: the game's lighting pass uses RT1.w as the roughness itself (`SHADER_LIGHTING.md` section "Roughness, not gloss"; the generator's note says so). An earlier `1 - gloss` mapping (ASSUMED, section 12 of `SHADER_FORMULAS.md`) was wrong, and the deployed `pbr_std_25` still had it until the 2026-11 regeneration (the other 147 shipped shaders already matched the generator, byte for byte);
  `RT0.w` (translucency) and `RT2` (specular F0) have no s&box input and are **not emitted** (kept in the JSON); `RT3` velocity ignored; `m.Transmission = 0`.
* **Forward permutation (low nibble 1):** alpha -> `m.Opacity = saturate( alpha )` under `S_TRANSLUCENT` (else 1); colour: additive graphs (`RBM_Addtive`) -> `m.Emission` (the expression already contains `g_vFxTint`), `m.Albedo = 0`, `m.Opacity = 1`; alpha-blend graphs -> `m.Albedo = saturate( colour )` (**ASSUMED** linear output).
  When the colour reaches values the tracer cannot resolve (the shader's own lighting loops, dynamic constant-buffer indexing) the colour is **replaced by the raw `Diffuse`/`diffuse` texture, `pow( x, 2.2 )`** (or grey 0.5) and the shader is `partial`. The surface is then lit by s&box (`Roughness 1`, vertex normal).
  Discards whose inputs are material data (textures that are parameters, mapped interpolants) become `clip( cond ? -1.0 : 1.0 )` under `F_ALPHA_TEST`; LOD-dither / clip-sphere discards (non-parameter textures, clip-space interpolants, opaque values) are dropped and noted.
* **Features** the material must set are listed in the first comment of each shader and in `features` of the JSON: `F_TRANSLUCENT` (+ `F_ADDITIVE_BLEND`) from the graph's `blendMode` (`RBM_AlphaBlend`, `RBM_Addtive`), `F_RENDER_BACKFACES` from `isTwoSided`, `F_ALPHA_TEST` only when a material discard was kept.
* **Masked pass (tag 0x4023) folded in (wave 1).** A s&box material uses one shader, so the alpha test cannot live in a separate depth-only shader. Every colour generation now also traces the graph's 0x4023 record (the depth pre-pass with the material alpha test, `SHADER_FORMULAS.md` section 1.3) with its **own** vertex stage and `list2` parameter layout, keeps the discard conditions whose inputs are material data (same rule as above), drops the LOD dither / fade / clip-sphere discards (noted) and emits the kept ones into the colour shader under `#if ( F_ALPHA_TEST )`, temporaries named `MflT*` / `MvS*`. The mount sets `F_ALPHA_TEST` by the existing rule (`isMasked || ( canOverrideMasked && enableMask )`), which is exactly the rule that selects the 0x4023 permutation in the game (inferred from counts, `shader-mask-flags`). The cutoffs are traced per graph, not a table: pbr_std 0.33, tint_mask / colorshift 0.7, `pbr_hair_simple` `sat( Diffuse.a + MaskAdd ) < 0.17`, ghost_under **0.2** (all verified from `shader-mask-sweep 4023`; `dlc\bob pbr_std` samples at `TextureTile * UV`). A kept discard that needs unexpressible inputs (tracer leaves, e.g. the toad noise hash) is dropped and noted like any other.

## 5. `.expr.json` schema

```
{ "graph", "tag", "psKey", "vsKey", "blendMode", "features": [...],
  "defs": [ { "name": "d1", "expr": <node> } ... ],          // shared sub-expressions, dependency order, referenced as kind "def"
  "targets": { "SV_Target0": { "x": <node>, "y": ..., "z": ..., "w": ... }, ... },   // every written component, all targets
  "discards": [ <node> ... ],                                  // discard when the node is true (all of them, including dither)
  "unmapped": [...], "approximations": [...] }
```
Node: `{ "const": <float> }` (strings `"nan"`, `"inf"`, `"-inf"` for non-finite values), `{ "op": "<name>", "children": [...] }`, `{ "ref": { "kind", "name", "comp", ... }, "children": [uv/lod nodes for tex] }`.
An optional `"t"` (`"i"` integer, `"b"` bool; absent = float) is on consts, ops and refs of non-float type. Ref kinds (extra fields in brackets):

| kind | name | comp | extras |
|---|---|---|---|
| `param` | the game's parameter name (verbatim, e.g. `ColorShift_ KeepGray`) | `x..w` | `slot` (the `cb4` row) |
| `tex` | texture parameter name, or `t<reg>` for a global texture | one of `rgba` | `mode` (`sample`, `sampleLevel`, `sampleBias`, `sampleGrad`, `sampleCmp`, `load`), `reg`, `param` (bool); children = the coordinates (then the lod / bias / gradients) |
| `interp` | the pixel input, e.g. `TEXCOORD3`, `SV_Position0`, `SV_IsFrontFace0` | `x..w` | `row` (input signature row), `semantic` (section 3 kind), `mapped` |
| `global` | `cb<N>[<row>]` | `x..w` | |
| `def` | `d<n>` | `""` | |
| `opaque` | the tracer's leaf name | `""` | `ssa`, `idx` (values the tracer could not express: loops, unresolved phis, buffer loads) |

Names are the **game's** (not the HLSL names); the HLSL name follows from the rules in section 4. The ops are the tracer's node op names, listed below.

## 6. Verification (run by code)

`pbr_std` tag 0x25 (the end-to-end case): **complete**, 249 distinct nodes, 16 output components. The self-check (`GenSelfCheck`) reads the written `.expr.json` back, evaluates it with the tracer's `Sem` on the same pseudo-random environments as `TW3_DUMP_VERIFY=1` (6 seeds) and compares with the IR interpreter's outputs: **96 comparisons, max relative error 1.40e-7**, the same as the existing check.
This tests the serialisation, the schema and the op semantics; **it does not test the generated HLSL text** (no shader compiler available here). The HLSL emitter shares the DAG and the leaf naming with the JSON writer, but its operator text was only reviewed by eye. Compile it before trusting it.
The self-check also compares every **kept** discard condition (colour tag and the folded 0x4023 ones) with the IR interpreter's value of the same condition SSA over the 6 seeds (wave 1: 6 comparisons per folded graph, max rel err 0).

**Wave 1 (150 colour graphs, 36,524 mesh uses):** all 150 generated (`shader-gen-sweep` for the 120 directly-imported blended graphs + `shader-gen` per worklist row for the rest); `shader-gen-verify-all`: **148 PASS, 2 FAIL**, worst PASSing error **5.59e-7** over 5,544 comparisons. The two FAILs are the known gate gaps and stay hand-written: `keira_portal_m` (1.30e-4, tracer-vs-interpreter difference, its exported tree fails the same way) and `ice_character_m` (`ddx`/`ddy` are not evaluable, 0 comparisons). Their `.shader` files were moved to `failed_gate\` so `shader-gen-registry` cannot select them.

Sweep (`shader-gen-sweep`, 120 blended graphs of 606 mesh uses, 12 s): **1 complete** (`m_lightning_mesh`), **119 partial, 0 failed**. 86 have an exact alpha expression (every leaf mapped; many are the additive graphs, whose alpha is the constant 0), 34 do not.
Per-graph reasons are in `gen_status.tsv` (first 12 approximations per graph; graph counts below are lower bounds): fog interpolants default 0 (91 graphs), unresolved phis (54), unmapped frame constants `cb12/cb13` (39; most do not reach the alpha), lighting-dependent colour replaced by the raw diffuse (32), unclassified vertex outputs (11), cube / texture-array parameters (9 / 3), non-parameter textures (7), object-space normal (5).
JSON self-check across the 120: max relative error 1.8e-3, and **above 1e-5 only for 5 graphs** (`transparent_lit` 1.8e-3, `pbr_voal` (bob) 1.2e-3, `ice_character_m` 1.7e-4, `keira_portal_m` 1.3e-4, `shader_spidereweb` 8.1e-5), always in components with opaque/loop leaves; the tracer DAG itself differs from the interpreter by the same amount there (the generator adds nothing).
`transparent_lit`'s and `pbr_voal`'s alpha components are exact (0 error); the errors are in the lit colour.

Priority graphs (alpha-blend): `transparent_lit` 0x21: partial (alpha depends on the lighting term `Lspec` -> opaque leaves replaced by 0, colour = raw Diffuse); `m_fake_light_volume`: partial (object-space normal approximated by the world normal, fog 0, scene colour read `t6` replaced by 1, JSON error 3.5e-9);
`pbr_voal` (bob and ep1): alpha exact, colour approximate; `alpha_standard`: partial (`cb12[67].w` unmapped = 0, one unresolved phi = the interior-volume term, which `SHADER_FORMULAS.md` says to use as 0; colour = raw diffuse).

## 7. Operations seen and their meaning

Union over the 120 sweep graphs + pbr_std. HLSL on the left, evaluator semantics (`Sem` in `ShaderAlphaProbe.cs`, float32 with rounding per operation unless noted) on the right.

| op | HLSL | semantics |
|---|---|---|
| `fadd fsub fmul fdiv` | `+ - * /` | float32 arithmetic |
| `neg` | `-a` | |
| `abs sqrt rsqrt exp2 log2 sin cos floor` | same-named intrinsics | `rsqrt = 1 / sqrt`, `exp2 = 2^x` |
| `acos`, `ftrunc` (`trunc`), `frac` | `acos`, `trunc`, `frac` | `frac = x - floor( x )` |
| `sat` | `saturate` | clamp 0..1, NaN -> 0 |
| `min max` | `min max` | NaN operand returns the other |
| `pow` | `pow` | `MathF.Pow` |
| `select` | `( c ? a : b )` | both branches evaluated |
| `olt ogt oge ole oeq one ult ugt uge ule ueq une` | `< > >= <= == !=` (`u*`: negated opposite, NaN-true) | as `Sem` (ordered false on NaN, unordered true) |
| `i:eq i:ne i:slt i:sle i:sgt i:sge i:ult i:ule i:ugt i:uge` | `== != < <= > >=` (unsigned: `(uint)` casts) | integer compares |
| `add sub mul sdiv` | `+ - * /` on `int` | 32-bit wrap, division by 0 = 0 |
| `and or xor` | `&& \|\| !=` on bool, `& \| ^` on int | |
| `shl lshr ashr` | `<<`, `(int)( (uint)a >> b )`, `>>` | shift count masked with 31 |
| `uitofp sitofp fptosi fptoui` | `(float)(uint)`, `(float)`, `(int)`, `(int)(uint)` | bool input -> 0/1 |
| `f2bits` | `asint` | bit cast |
| `zext sext` | `a ? 1 : 0` / `a ? -1 : 0` for bool, else identity | |
| `ddx ddy` | `ddx ddy` | **the evaluator returns NaN (no derivatives)**; the HLSL is the real derivative |
| `cb12row cb13row` (any `cb<N>row`), `arr:<name>`, unresolved `phi`/`leaf` | **not supported: replaced by 0 / false and flagged** | NaN / interpreter value of the SSA id (opaque ref) |

Ops the generator also knows but did not meet in this set: `frem tan asin atan sinh cosh tanh ceil round ord uno udiv urem srem imax imin umax umin imad umad countbits firstbitlo firstbithi bits2f trunc mov` (same mapping rules).

## 8. Deviations from the task spec, open questions

* **Op names are the tracer's own** (`fadd`, `fmul`, `frac`, `olt` ...), not the short names (`add`, `mul`, `lt` ...) of the spec's example list, because the evaluator calls `Sem( op, ... )` with the tracer's names. Say if the short names are wanted (a mapping table is trivial).
* The JSON has extra top-level fields (`defs`, `targets`, `discards`, `features`, `unmapped`, `approximations`) and ref kinds `def` and `opaque`; shared sub-expressions are `defs` (a pure tree of a 10,000-node DAG would be exponential).
* `shader-gen-verify` (the numeric gate) belongs to another agent; the generator's own self-check is the JSON round-trip described in section 6 and prints per generation.
* `m.Normal` is taken from the traced world normal instead of `TransformNormal` (section 4).
* The `F_*` features and `S_TRANSLUCENT` are the material's choice as in `tw3_standard`; they are listed in each shader's header comment, not forced.
* Range: scalar inputs use `Range( -1000, 1000 )` (instance values go outside 0..1, e.g. `VarianceOffset` 315); float4 inputs have no range. Both follow `tw3_standard` idioms but are not compiled.
* Unverified by compiling: `Tex2DS` with computed `float2`, `SampleLevel / SampleBias / SampleGrad` on the input textures, `g_vInvViewportSize`, `Depth::*` in the depth pass, `asfloat( 0x7F800000 )` literals, int/bool temporaries, `bool` ternaries. `RenderState`, `StaticCombo`, input declarations are copied from `tw3_standard`.
* Open: the real default of `cb2[0]` (wetness) and the colour-shift matrices; `cb0[9].w` meaning; the lighting-loop colour of the forward graphs (needs a different approach: let s&box light the surface, as done). The 0x4023 alpha-test permutation is folded into the colour shader behind `F_ALPHA_TEST` (wave 1, above); the 0x4025 one was not seen to add anything and is not generated.


## 9. Reproducing the shipped set

`tools\regen-shaders.ps1` rebuilds `Tw3.Tool` and regenerates the shipped set and its registry into an output folder. It contains no game data and writes nothing into the repo except the `Tw3.Tool` build output. Run it from a private copy of the repo (`robocopy` without `.git bin obj`) if another agent may be building the tree:

```
powershell -NoProfile -ExecutionPolicy Bypass -File tools\regen-shaders.ps1 -OutDir <out> [-Scratch <scratch>] [-Compare "D:\Games\Steam\steamapps\common\sbox\mount\witcher3\Assets\shaders"] [-SkipBuild]
```

Steps (the script prints each command line to `<out>\logs\commands.txt`):

1. `dotnet build Tw3.Tool\Tw3.Tool.csproj -c Release`
2. `Tw3.Tool shader-gen-worklist <scratch>\worklist`: `shader_gen_worklist.tsv`, 345 rows (239 colour, 106 mask); the scope is the rows with `role = colour`, `wave = 1`, `available = yes`: **150 colour graphs** (pbr_std and tint_mask opaque graphs, all blended and additive graphs).
3. `Tw3.Tool shader-gen <graph> <tag> <out>\all` once per scope row (`<tag>` from the worklist, e.g. `25` for pbr_std, `21` for blended). The 0x4023 alpha test is folded into each colour shader (section 4), so there are no separate mask shaders.
4. `Tw3.Tool shader-gen-verify-all <out>\all`: the gate (1e-5). Failing shaders go to `<out>\failed_gate` and are not shipped. Expected: **148 PASS, 2 FAIL** (`keira_portal_m`, `ice_character_m`, section 6).
5. `Tw3.Tool shader-gen-registry <out>\shaders <out>\shaders`: writes `tw3_gen_registry.txt` next to the gate-passing `.shader` files (no `all` argument, so variants without a shipped shader are left out).

Output: `<out>\shaders` holds the `.shader` files and the registry; this is the set to copy into the mount's `Assets\shaders`. The `.shader_c` and `.meta` files are not produced here: the editor compiles them (`docs\ENGINE_NOTES.md`, "Custom shaders"; a shader compiled in the editor's project is copied with its `.shader`). Never ship the registry written by `all` (section 6 and `SHADERGEN_REGISTRY.md`).

Scope limits: this is wave 1 only (the deployed 148 shaders). Wave 2 and the `all` registry are not part of the shipped set. `Tw3.Tool` reads the bundles and texture cache in the install, so the install must be present.
