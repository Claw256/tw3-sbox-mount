# Shader constants survey (P2) - what the constant-buffer rows of the generated graphs mean

Survey over the **150 generated colour graphs** (the `.expr.json` set of wave 1: 123 forward `0x21`, 27 GBuffer `0x25`), pixel shader and vertex shader of each metadata record.
Code: `Tw3.Tool\ConstProbe.cs` (`const-probe <exprDir> [outDir]`), `Tw3.Tool\ConstProbeTrace.cs` (`const-trace <graph> <tagHex> <ps|vs> <cb> <row> [comp] [levels] [depth]`).
Data: `docs\shader_constants.tsv` (the curated verdict table), `docs\shader_constants_by_graph.tsv` (graph x constant: usage counts, no asset bytes). The raw per-row tables with consumer shapes (derived from the disassembly) stay in the scratchpad (`<TW3_SCRATCH>\const\`).
Each statement is marked **[run]** (counted / read by running the probe over the real shader cache, reproducible: two runs give byte-identical tables) or **[assumed]** (inferred from usage shapes, not proved).

## 1. Method and counts

* Static scan: every `cbufferLoadLegacy` of both stages (register from the resource binding, row, components read, `i32` vs `f32`; a non-constant row = dynamic array index). Dynamic scan: the symbolic tracer (`ModelMemory = true`, as the generator) builds the expression DAG of every output (`SV_Target*`, discards; for the vertex stage every output) and records for each constant leaf the roots it reaches and the shape of each consumer.
* Result **[run]**: 20,780 (graph, stage, cb, row, component) entries; pixel stage reads cb0, cb1, cb2, cb4, cb12, cb13; vertex stage cb0, cb1, cb2, cb3, cb4, cb12, cb13. **Constant buffers are per stage** (DX11 style slots): `cb2` in the vertex shader is the world matrix, `cb2` in the pixel shader is the per-draw FX block; `cb4` in the pixel shader is the material parameters (1,757 components, **0 unnamed**), `cb4` in the vertex shader holds the vertex-stage material parameters (also named: `MovementSpeed`, `Amplitude`, `vertex_offset`, `noise_coord`, ...).
* 53 graphs have at least one pixel-stage constant that reaches an output and is not mapped by the generator today (all in the forward-lighting block cb12/cb13, plus `cb0[9].xyz`, `cb0[0].y/w`, `cb0[2]`, `cb0[7]`, `cb2[16..17]`); 116 graphs have unmapped vertex-stage constants (the fog block `cb12`, in 115 of them). The vertex stage is classified structurally by the generator, so the vertex-stage constants matter only for interpolants (fog); see `docs\SHADER_VERTEX.md` for the vertex survey.
* Interpolants: pixel `TEXCOORD0/1` of the GBuffer permutation are the current/previous clip position (velocity), not fog **[run]**: the traced uses are `x/w - prevx/prevw` only.

## 2. Frame / object layout (verdicts in `shader_constants.tsv`)

### Pixel stage
| cb | rows | meaning | verdict |
|---|---|---|---|
| cb0 | `[0].x` | time in seconds (97 graphs; scroll speeds, `sin` phases) **[run]** | MAPPED-OK `g_flTime` |
| cb0 | `[0].y`, `[0].w` | second clock (7 graphs: `moonmat` uses `y * 0.0339 + w` as a phase) **[assumed]** | UNKNOWN, treat y as time, w = 0 |
| cb0 | `[1].zw` | 1 / viewport size: 287 of 296 uses are `* SV_Position.xy` (screen UV) **[run]** | MAPPED-OK |
| cb0 | `[2].zw`, `[7].y` | unknown (3 / 6 graphs, fx) | UNKNOWN, 0 |
| cb0 | `[9].xyz` | main directional light direction: `sat( N . cb0[9].xyz )` in the lit fx graphs (16 graphs); sign (towards the light) **[assumed]** | NEEDS-MAPPING |
| cb0 | `[9].w` | day/night: `lerp( night, day, w )` appears literally in sky/fx graphs (`m_waterfall_strips`), 1 = day **[run for the pattern, assumed for the orientation]** | MAPPED-OK default 1 |
| cb0 | `[10].xyz` | a second direction (sun/aard/bomb graphs, normalised in the shader) | UNKNOWN |
| cb1 | `[36].xyz` | camera world position (RED metres): `camera - worldPos` (399 uses) **[run]** | MAPPED-OK |
| cb1 | `[37..39].xyz` | 3x3 matrix (1 graph, water splash) | UNKNOWN |
| cb2 | `[0]` | per-draw FX parameters: see 3.1 (wetness in `pbr_std`, fade amount in ghost/FX graphs) | MAPPED-OK, default `(0,1,0,0)` needed |
| cb2 | `[2].xyzw` | FxTint: `.xyz` multiplies colour (223 uses), `.w` multiplies the final alpha through `sat` (413 uses), 119 graphs **[run]** | MAPPED-OK default 1 |
| cb2 | `[7..9]`, `[11..13]` | colour-shift matrices A and B, see 3.2 (17 graphs) | NEEDS-MAPPING (identity default plausible) |
| cb2 | `[16..17]` | FX slots 16/17 (transparent_lit, pbr_voal, splash) | UNKNOWN |
| cb4 | all | material parameters, named | MAPPED-OK |
| cb12 | `[0].xyz`, `[1..3].z` | camera position and camera forward axis (view depth = dot with `camera - pos`) **[assumed]** | not needed (`flViewZ`) |
| cb12 | `[21..22].xy` | `z_view = 1 / ( ( d * [22].x + [22].y ) * [21].x + [21].y )` on the t15 depth read (85 graphs) **[run]** | MAPPED-OK (the generator replaces it by `flSceneZ`) |
| cb12 | `[36..48]` | the fog block, also evaluated per pixel in 8 graphs | see 3.4 |
| cb12 | `[66..74]`, `[100..111]`, `[184..193]`, `[219..288]`, dynamic | forward lighting: light list/count (`[287].z`: `==0`, `!=2`), ambient, shadow (10 graphs, only `pbr_voal`, `transparent_lit/reflective`, spiderweb, ice, quen, fog_ground, ...) | UNKNOWN (P1/P4); s&box lights the surface |
| cb13 | rows 0..67 + dynamic arrays | forward lighting arrays / shadow data (19 graphs, dynamic row index in 8) | UNKNOWN (P1/P4) |

### Vertex stage
| cb | rows | meaning |
|---|---|---|
| cb0 | `[0].x` | time (46 graphs; wind phases) |
| cb1 | `[0..3]`, `[45..48]` | two sets of view-projection rows contracted with the world matrix: clip position (56 / 94 graphs) **[run]**; `[4..7]`, `[49..53]` the previous-frame set (velocity); `[10]` = view depth row (89 graphs); `[36].xyz` camera position, subtracted from the object translation (camera-relative position) |
| cb2 | `[0..2].xyzw` | world matrix, 3 rows of (R.xyz, translation); **all 150 graphs** **[run]**; `[4..6]` previous-frame matrix (27 graphs) |
| cb2 | `[8].xyz`, `[9].xyz` | position dequantisation: `pos = POSITION * [8] + [9]` (all 150 graphs: 2,226 uses, the shape is always `in:POSITION * cb2[8]`, `+ cb2[9]`) **[run]** |
| cb3 | `[0]` | 4 graphs, per-object vertex constants, unknown |
| cb4 | rows | named vertex material parameters (wind amplitude, displacement, ...); 39 graphs; P3 |
| cb12 | `[0]`, `[22].z`, `[36..48]`, `[100..111]`, `[184..193]`, ... | vertex fog, see 3.4 (115 graphs) |
| cb12/cb13 | dynamic rows | 26 graphs: vertex-lit particle/light accumulation (3 iterations) **[assumed]** |

## 3. Specific questions

### 3.1 Wetness `cb2[0]` (pixel)
`cb2[0]` is a **generic per-draw FX vec4**, its meaning depends on the shader family **[run: patterns]**.
* `pbr_std` (0x25): `wet = sat( ( sat( up-ness ) - cb2[0].z ) / cb2[0].y ) * cb2[0].x`, where `up-ness` is a weighted sum of the world-normal interpolant components (the weights come from the traced expression; read as an up-facing mask); then albedo `*= 1 - 0.4 * wet`, gloss `+= ( cb2[0].w - gloss ) * wet` (with the `0.02` / normal-alpha floor). So `x` = wetness amount, `y` = ramp range, `z` = threshold, `w` = gloss target (wet gloss). Read by 61 graphs; the y/z/w roles appear only in `pbr_std` and `megascope_background`.
* FX graphs (`ghost_over`, additive effects): `x` is a fade amount, `alpha *= 1 - x`, `w` a lerp factor towards a constant (noise tile 6.0 / distort 0.08). Default 0 = fully visible.
* Recommended default: `(0, 1, 0, 0)`: `x = 0` dry / not faded; **`y` must not be 0** (the division gives 0/0 = NaN; `sat( NaN )` is 0 on D3D but do not rely on it). With the current all-zero default the wet term is `sat( inf or NaN ) * 0`.
* Writer: not determinable offline **[assumed]**: the weather/rain system for world meshes, the effect system (entity fade) for FX meshes.

### 3.2 Colour-shift palette `cb2[7..9]`, `[11..13]`
17 graphs: `pbr_std_colorshift`, `pbr_std_tint_mask*`, `pbr_spec_tint_mask*`, `*_dissolve`, ... **[run]**.
* Structure: two sets of 3 rows x 4 components. The diffuse (after the tint-mask lerp) is multiplied by a 3x3 matrix whose row k is `phi( lerp( A.k, B.k, t ), A.k, B.k )`: the shader chooses between set A, set B and their blend (a branch on the colour-shift weight). The component order inside a row is reversed (`.z, .y, .x`, BGR), `.w` is the alpha-like fourth column.
* Is identity correct as default? For `A = B = identity` the matrix multiply returns the diffuse unchanged, so identity is the **neutral** value and a safe default **[run: structure; assumed: that identity is what the engine writes when no colour shift is set]**. Each material also carries named `ColorShift_*` parameters in `cb4` (read as ordinary parameters): the matrices in cb2 are per object, not per material.
* Writer: **[assumed]** the entity appearance colour shift (hue / saturation / luminance per colouring entry) converted to matrices on the CPU. Nothing in the graphs or materials contains these rows.

### 3.3 `cb0[9].w`, `cb2[2]`
* `cb0[9].w`: day/night blend, 1 = day (sky/fx graphs use `lerp( night, day, w )`), default 1 is right **[run: pattern; assumed: orientation]**. `cb0[9].xyz` (same row) is a direction vector.
* `cb2[2]` FxTint: mapped correctly (colour xyz, alpha w), default (1,1,1,1) **[run]**.

### 3.4 Fog `cb12/cb13`
* Evaluated in the **vertex** stage of the forward (0x21) permutations (115 graphs read cb12 there), written to `TEXCOORD1.xyz` (fog colour) and `TEXCOORD1.w` (amount); `TEXCOORD0.xyzw` carries a second term (colour `xyz` and weight `w`) in the lit forward graphs **[run]**. In the GBuffer permutation (0x25) there is no fog at all (pbr_std's vertex shader reads no cb12).
* Vertex formula (shape **[run]**, wording assumed): `v = normalize( worldPos - cb12[0].xyz )`, `d = dot( v, cb12[38].xyz )` (sun direction); colour = `cb12[40] + ( select( d > 0, cb12[39], cb12[41] ) - cb12[40] ) * |d|^2 * k`; a second set `[45..47]`; density from `[42]`, `[43]`, `[48]` with `exp2` / `log2` and a height offset `cb12[42].y + cb12[0].z`.
* Pixel use: `colour = c + ( fog.xyz - c ) * fog.w` (transparent_lit), additive graphs `alpha *= 1 - fog.w`. **Recommended: fog off = leave both interpolants at 0** (`fog.w = 0` makes the lerp the identity), which is what the generator does today. Cost of not emulating: no aerial perspective on blended/forward objects (the opaque GBuffer pass has none anyway; fog is applied in the deferred lighting).

### 3.5 Object-space normal, `SV_IsFrontFace`
* `SV_IsFrontFace`: read by 27 graphs (the `pbr_std` family, GBuffer 0x25 and some forward) **[run]**. Use: `select( face == 0, mirrored, normal )` for the sampled normal: on back faces the tangent-space normal's component along the vertex normal is mirrored (`n - 2 ( n . N ) N` shape), so the back face of a two-sided leaf is lit as seen from behind. The generator fixes it to 1; correct only for single-sided / front-facing surfaces. **Recommendation**: with `F_RENDER_BACKFACES` use the s&box face flag (`i.face`), else 1 **[assumed: the s&box name was not checked against this build]**.
* Object-space normal (5 graphs, `m_fake_light_volume`): remains approximated by the world normal; the vertex shader contains only `NORMAL` with no matrix.

## 4. Verdict summary
* **MAPPED-OK**: cb0[0].x, cb0[1].zw, cb0[9].w, cb1[36].xyz, cb2[0].x (default 0), cb2[2], cb4, cb12[21..22] (depth), the whole vertex-stage matrix/clip/camera set (not needed).
* **NEEDS-MAPPING**: `cb0[9].xyz` (light direction input, default world up), `cb2[0].yzw` default (0,1,0,0), colour-shift rows default identity (and a per-object input), `SV_IsFrontFace` (back-face mirror), vertex cb4 (P3), fog (stay 0).
* **UNKNOWN**: `cb0[0].y/w`, `cb0[2].zw`, `cb0[7].y`, `cb0[10].xyz`, `cb1[37..39]`, `cb2[16..17]`, `cb3[0]` (vertex), the forward-lighting blocks `cb12[66..288]` / `cb13` (belong to P1/P4: the lighting model).
* Recommended per-graph effect of the unmapped defaults (0): none visible for fog; wetness is dry; unmapped lighting blocks (10 graphs) fall back to the raw diffuse as today.

## 5. Not done / limits
* The writers of the per-frame / per-object buffers (what the engine puts in them) cannot be determined from the shaders alone; every "writer" statement is **[assumed]**.
* Meaning of rows only used by 1-7 graphs was not chased (marked UNKNOWN).
* The survey covers the colour permutation (0x21 / 0x25) of the 150 graphs; the 0x4023 mask pass, shadow/depth permutations and the other tags were not surveyed.
