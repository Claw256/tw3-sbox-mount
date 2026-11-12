# Vertex stage survey (shader-gen overhaul, P3)

What the vertex shaders of the game's material graphs do, measured by tracing every vertex shader of the metadata records symbolically (`Tw3.Tool\VertexProbe.cs`, partial of `ShaderAlphaProbe`, same tracer and `dxc` disassembly cache as `shader-gen`).
No shader bytes or disassembly are reproduced here, only classes, counts and short formulas. **[run]** = produced by running the commands in section 7 on the real shader cache and bundles; **[read]** = read from a traced expression by eye (not machine-checked against the IR interpreter; the tracer is the one that passes `shader-gen-verify-all` for pixel shaders); **[assumed]** = inferred.

## 1. Headline

* **98.3 % of the mesh uses (52,535 of 53,466; 167 of 239 graphs) draw with a pure transform vertex shader** at their colour tag (0x25 / 0x21): `clip = ViewProj * ( World * ( POSITION * scale + offset ) )` and nothing else. No time, no wind vector, no vertex colour, no texture. **[run]** Among them are all of `pbr_std`, `pbr_std_tint_mask_*`, `mergedmesh`, i.e. nearly everything the generator emits (wave 1: 36,110 of 36,524 uses). The generator therefore **needs no vertex stage for these**; the mount's mesh vertices already carry the transformed positions.
* **The game has no wind in material-graph vertex shaders.** Across all 800 graph paths of the metadata (781 with a colour-tag vertex shader, 282 distinct colour-tag vertex shaders) the only vertex animation is in 931 uses (1.7 %, 72 graphs) of effect materials (section 4). Trees and grass are **SpeedTree `.srt`** resources (`docs\S4_WORLD.md`: 2.03 M tree + 19.0 M grass instances) drawn by SpeedTree's own shaders, which are **not** in `shaderdx12_0.cache` (no graph path contains speedtree / srt / grass / foliage; a case-insensitive search of the 800 paths for tree / grass / leaf / vegetation gives only `environment\vegetation\creeper\mesh_hedera\pbr_std_ts` and `fx\environment\leaf\leaf_mat_fx`, both `rigid` at the colour tag, run). Vegetation-named meshes that do use material graphs (1,227 uses by path name) use the static class (1,196) or the `dettlaff_veins`-like effect classes (31). **[run]**
* **Skinning is in the game's vertex shader (tags with bit 0x10)** but s&box skins with its own bone transforms (phase 5, `AnimLoader`), so the game's bone buffer is not reproduced (section 3). 13,802 of the 53,466 uses are drawn by a skinned chunk. **[run]**
* **Billboards, impostors, LOD fade:** `engine\materials\render\billboard.w2mg` has a plain transform vertex shader; no graph vertex shader builds a camera-facing quad. LOD cross-fade is in the pixel stage (screen-door discard, `SHADER_FORMULAS.md` section 7) fed by `INSTANCE_LOD_PARAMS`, which exists only in the instanced permutations (not drawn by the mount: one model per placed object). **[run, read]**

## 2. Method

1. For each record of a graph in the metadata (`ShaderMetaProbe`), `keys[0]` is the vertex shader. Each distinct key is disassembled (`dxc -dumpbin`, cached), parsed (`ParseIr`), and every `storeOutput` is traced (`Tracer { ModelMemory = true }`).
2. Features are collected from the DAG reachable from the **SV_Position** output only (the interpolants are classified by `docs\SHADERGEN.md` section 3): vertex inputs (`in.NAME.comp`), constant-buffer cells (`cbN[row].c`), textures, structured-buffer loads, and which of `sin cos frac floor pow ...` occur. Standard transform cells are ignored: VS `cb2[0..2]` world matrix, `cb2[8..9]` dequantisation, `cb1[36]` camera position, `cb1[0..3]` / `cb1[45..48]` view-projection rows (which one depends on the pass tag).
3. Class string = base (`rigid`, `skinned`, `+instanced`, `+vertexid`) plus markers: `wave` (sin/cos), `frac-noise` (frac/floor), `vcolor`, `normal-offset`, `uv-driven`, `tex-displace`, `time` (`cb0[0]`), `matparam` (`cb4[*]`, the material block), `othercb:*` (any other buffer).
4. Mesh uses per graph = every `.w2mesh` material resolved to its first graph exactly like `shader-gen-worklist` (53,715 uses, 249 without a graph, 53,466 with a colour graph; the 239 colour graphs of the worklist; wave 1 = 150 graphs, 36,524 uses; equal to the documented numbers). Skinned uses = the material's chunk is a skinned chunk (`W2Mesh.Chunks[i].IsSkinned && MaterialId == i`).

## 3. Permutation (tag) bits and the skinned layout **[run]**

The 143,946 (graph, tag, vertex shader) rows of the 239 graphs reduce to 14,397 distinct vertex shaders. Which input / output each tag bit adds, measured by pairing tags that differ in one bit (pbr_std, `Tw3.Tool vertex-survey`, rows `vs_features.tsv`):

| tag bit | effect on the vertex shader |
|---|---|
| 0x10 | skinned: adds `BLENDINDICES`, `BLENDWEIGHT` (346 of 458 pairs), the bone buffer (t0) and ~200 instructions |
| 0x100 | a second skinned permutation (adds `BLENDINDICES` + `BLENDWEIGHT` without 0x10, about 300 instructions against 900; not decoded) |
| 0x2000 | instancing: adds `INSTANCE_TRANSFORM0..2`, `INSTANCE_LOD_PARAMS`, `SV_InstanceID` (+ `*_PREV`, `INSTANCE_SKINNING_DATA` when skinned) |
| 0x40 / 0x80 | vertex pulling: adds `SV_VertexID`, drops the fixed vertex inputs (85 % / 83 % of rows with the bit have `SV_VertexID`, 6 % without) |
| 0x4000 | adds interpolants (TEXCOORD1/2, motion-vector style), no input change |
| 0x20000 | adds `COLOR0` + `TEXCOORD1` (vertex colour permutation) and `SV_ViewportArrayIndex` |
| 0x40000 | with 0x20000: in some graphs the object-space X and Y are multiplied by `sat( COLOR0.w )` (vertex alpha collapses the mesh in XY, Z untouched) |
| 0x80000, 0x100000, 0x200000 | `TEXCOORD2` input (second UV set) |
| 0x10000 | (character graphs only) per-vertex texture fetch, see 4.5 |

The low nibble is the pass (`SHADER_FORMULAS.md` section 1): 5 = GBuffer, 1 = forward, 3 = depth; 0xA and 0xB were not decoded here. Not every combination is a different shader (0x8000 changes nothing in pbr_std). This is a measurement, not the game's flag names.

**Skinning (tags with 0x10, e.g. pbr_std 0x35, 904 instructions)** **[read]**: four influences. `p = POSITION * scale + offset` (dequantised); `wsum = w0 + w1 + w2 + w3` (`BLENDWEIGHT.xyzw`); for influence `i`, `row = uint( cb2[11].x + float( BLENDINDICES.i ) * cb2[11].y )` indexes a **`StructuredBuffer<float4x4>` at t0** (64 bytes per bone, the four rows loaded at element offsets 0, 16, 32, 48 as float4); the skinned position is `sum_i ( w_i / wsum ) * ( p transformed by matrix_i )`, then the usual world matrix and view-projection. The matrix is applied as an affine 4x3 transform with a translation part (the row / column convention was not re-derived). Normals / tangents go through the same blend. `cb2[11]` = (first bone index of the object in the shared buffer, stride multiplier), set per draw; the buffer is the engine's dynamic bone palette (**[assumed]**: world-space bone matrices times inverse bind poses, as `W2Mesh` stores bone names + bind matrices).
46 graphs (e.g. `barghest_pbr_skin`, `emisive`, `pbr_bob_pattern2`) have permutations with a **texture fetch in the vertex shader** (section 4.5).

## 4. Vertex classes of the colour tag **[run]** (counts) and **[read]** (expression structure)

`Tw3.Tool vertex-survey` prints this table (graphs, mesh uses, skinned uses among them, wave-1 uses):

| class | graphs | mesh uses | skinned | what it is |
|---|---:|---:|---:|---|
| `rigid` | 167 | 52,535 | 13,802 | pure transform (4.1) |
| `rigid+wave+frac-noise+time+matparam` | 12 | 355 | 216 | hair sway / illusion shimmer (4.2) |
| `rigid+wave+time+matparam` | 7 | 304 | 293 | ghost wobble (4.3) |
| `rigid+frac-noise+normal-offset+uv-driven+time+matparam` | 11 | 98 | 0 | river / fog-ground vertex offset along the normal (4.4) |
| `rigid+matparam+othercb:cb1[41]` | 1 | 42 | 0 | `transparent_reflective` (uses a camera constant row cb1[41] and one material value) |
| `rigid+wave+frac-noise+normal-offset+time+matparam+othercb:cb3[0]` | 3 | 39 | 5 | `fairytale_shield_m`, `dettlaff_veins`, `monsters_bloody`: normal-offset wobble with a `cb3[0]` (per-object effect constant) |
| `rigid+frac-noise+normal-offset+uv-driven+time` | 14 | 26 | 2 | waterfall / tornado / healing meshes (like 4.4 without material parameters) |
| `rigid+frac-noise+uv-driven+time+matparam` | 4 | 20 | 0 | waterfall strips, cloud arena, spider web |
| the remaining 14 classes | 20 | 47 | 10 | single effect graphs (`pbr_pseudo_apex` 14 uses with `cb0[6]`, `keira_portal_m2`, `m_lightning_mesh` 3, `ice_character_m` ...) |

(`Tw3.Tool vertex-survey` lists every class; all 800 graphs: `vertex-survey-all` gives 1,575 of 2,074 colour-tag rows `rigid`, the rest the same families.)

### 4.1 `rigid` (static) — 98.3 % of uses
`SV_Position = ViewProj * world * dequantised POSITION`. Interpolants are exactly those of `docs\SHADERGEN.md` section 3 (TEXCOORD0 = UV, world normal / tangent / bitangent, clip positions for velocity). **Nothing to emit.** The pixel stage reads only what the interpolant classification already maps.

### 4.2 Hair sway / shimmer (12 graphs, 355 uses; `pbr_hair_moving` 259 uses, 188 skinned) **[read]**
Parameters (material block): `MovementSpeed`, `Amplitude`, `Frequency`, `Gusts`; time = `cb0[0].x` (VS). In object space, per axis: three **gust envelopes** `w = 2 / ( g * g + 2 )` with `g = frac( coord * k1 - time * k2 ) * Gusts * 2 - Gusts` (k1 about 0.0005 / 0.0014, k2 about 0.09 - 0.098; slightly different per axis and per envelope), summed, times `Amplitude * 0.05 * sin( Frequency * dot( p, dir ) - MovementSpeed * time )` with `dir` a fixed direction with components of order 0.1 - 90 (differs per axis); plus a second `Amplitude * 0.01 * sin( ... )` term; the sum is added to the dequantised position **before** the world transform. All constants are literals of the graph's vertex shader (not read from a constant buffer); only the four parameters vary per material.
s&box: expressible as is in a vertex shader (`g_flTime` for `cb0[0].x`, the four floats as material inputs). For rigid meshes apply it to `vPositionOs`. s&box skins inside `ProcessVertex`, so for the skinned permutation (188 of the 259 `pbr_hair_moving` uses) apply it afterwards to `o.vPositionWs`, using the object-space position (`i.vPositionOs`) as the phase input (approximation: the game applies it before skinning). `illusion_shader_pbr_det`, `keira_illusion_m`, `q203_ghost_m_visible`, `pbr_std_tint_wraith_dissolve` have the same family (`sin` + `frac`, `cb4[0..3]`, time).

### 4.3 Ghost wobble (7 graphs, 304 uses, 293 skinned: `ghost_over`, `ghost_under`, `*_bob`) **[read]**
`offset = apmlitude * sin( time + sinus_scale * p.z )` added to the dequantised object-space **x and y** (the parameter is spelt `apmlitude` in the game; `sinus_scale`; the other two block entries `ShadowSamples`, `SamplingRadius` are pixel-stage). z is untouched.

### 4.4 Vertex offset along the normal (11 graphs 98 uses + 14 graphs 26 uses + others) **[read]**
`m_river_vertex_offset`, `q402_fog_ground`, `m_waterfall_mesh`, tornado / healing meshes. `offset = vertex_offset * N( u, v, time )`, displacement along the object-space normal (`NORMAL * 2 - 1`): a 1-D value noise (hash of `floor( t )`, smoothstep between neighbours) with `t = u * 100 * vertex_offset_scale - time * vertex_offset_speed`, shaped by a profile in v (`1 - frac( v * 10 * vertex_offset_scale )`, smoothstep). The dumper prints the multiplier as `vertex_offset * 0`, i.e. a constant that the tracer's number formatting shows as 0 (value not recovered; **open**: if it really is 0 the offset is dead). Time is `cb0[0].x`.
s&box: hash + smoothstep noise is plain HLSL (integer ops allowed in the vertex stage).

### 4.5 Texture in the vertex shader (46 graphs, permutations with bit 0x10000 only; 4,584 (graph, tag) rows) **[read]**
`textureLoad` from a texture at t1 with coordinates `( 0, BLENDINDICES.x, 0 )` (a Texture2DArray-like load indexed by the bone index) returning rgb added to the skin matrix row (a **per-bone matrix / morph offset**), blended by `sat( COLOR0.w )`: two skinned positions are mixed with the vertex alpha (dismemberment / morph wounds, character graphs only). Not used by the colour tags (0x25 / 0x21 of any graph); only 1xxxx tags (e.g. 0x1EE033). **Not needed.**

### 4.6 Vertex alpha squeeze (0x40000 variants) **[read]**
`p.xy *= sat( COLOR0.w )` in object space. Not used by the colour tag; which draws use the permutation is **unknown** (**open**: probably a mesh flag; checking needs the mesh/material flags that choose the tag).

### 4.7 Other graph classes surveyed
* Terrain: `terrain_material` records (tag 0x2105): the vertex stage is 16 instructions (hull/domain do the work, `SHADER_FORMULAS.md` section 8). Not a vertex-animation problem.
* `billboard.w2mg`: static (above).
* Sky / skybox graphs (`sky_layered`, `skybox_layered`, sun, moon): rigid at the colour tag (their records are inside the 1,575 `rigid` rows).
* Water: no material-graph water with vertex waves among the 239 mesh graphs except 4.4; the world water plane is a separate system (`docs\S4_WORLD.md`).
* `staticshaderDx12_0.cache` (940 shaders: 339 VS, 334 PS, 222 CS ...): 27 of the 339 vertex shaders use sin or cos: 17 with only a POSITION input and a fixed 149 instruction body (a shared helper family, presumably sky / dome; **assumed, not identified**), 7 with ten TEXCOORD inputs (large, 1,454 - 4,612 instructions: GPU particle vertex layouts; **assumed**), `POSITION+COLOR` (676 instr.), `POSITION+NORMAL` (270 instr.), and two skinned ones (`BLENDINDICES` 356 instr., `BLENDINDICES+BLENDWEIGHT` 601 instr.). None was traced further. **No static-cache vertex shader has grass / tree inputs** (the layout of a SpeedTree vertex: no such semantic names appear in the 339 input signatures beyond the above); **assumed** that SpeedTree shaders are compiled by the SpeedTree runtime and are not in either cache.

## 5. How to express each class in s&box

s&box vertex shader (verified in `sbox-public\game\core\shaders\foliage.shader`, `bark.shader`, `common\trunk_bending.hlsl`, `vertexinput.hlsl`; the public source is newer than the install, so confirm in the editor): `PixelInput MainVs( VertexInput i ) { PixelInput o = ProcessVertex( i ); ...; return FinalizeVertex( o ); }` with `i.vPositionOs`, `i.vTexCoord`, `i.vTexCoord2`, `i.vColor`, `i.vBlendWeight` (skinned models), `GetTransformMatrix( i.nInstanceTransformID )` (object-to-world 3x4), `g_flTime`, `g_vWindDirection`, `g_vWindStrengthFreqMulHighStrength`. A vertex-stage deformation is done by changing the object-space position, then `o.vPositionWs = mul( matObjectToWorld, float4( vPositionOs, 1 ) )` and `o.vPositionPs = Position3WsToPs( o.vPositionWs )` (as `foliage.shader` does), or by offsetting `o.vPositionWs` and recomputing `vPositionPs`.

| class | in s&box |
|---|---|
| rigid | default `ProcessVertex`; nothing. |
| skinned | **cannot** be done from the game's bone buffer (the mount cannot bind a `StructuredBuffer` to a custom shader; render attributes are not settable from a mount, `docs\ENGINE_NOTES.md`). Use s&box skinning: models with a skeleton and `BLENDINDICES / BLENDWEIGHT` vertex streams are skinned by the engine in `ProcessVertex` (the mount already builds skinned parts and bone-merges, phase 5). The shader just keeps `ProcessVertex`. |
| wave (4.2, 4.3), noise offset (4.4) | plain HLSL after `ProcessVertex`, reading `g_flTime` and the material parameters as ordinary material inputs; positions in the game are **metres in RED axes**: parameters like amplitude are in metres in the game's object space, the mount's object space is inches with the axis swap `( y, -x, z )`; scale the offsets by 39.37 and swap the axes (as `tw3_terrain.shader` does). |
| vertex colour (4.6) | `i.vColor.w`; the mount must pass the mesh's vertex colour (it does for meshes that have the stream; not verified for all). |
| texture in VS (4.5) | `Texture2D.Load` in the vertex stage is allowed; irrelevant (not in the colour tags). |
| time | `g_flTime` (the built-in, already used by the generator for `cb0[0].x` in the pixel stage). **Caveat:** the game's `cb0[0].x` in the vertex stage is the same time constant as in the pixel stage (`SHADERGEN.md` section 4, `[run]` both read `cb0[0].x`) but its unit / origin (seconds since level start?) is **assumed**. |
| wind (SpeedTree) | out of scope of the material graphs. s&box has `foliage.shader` (vertex-colour driven detail bending + trunk bending, `g_vWindDirection`); SpeedTree's wind parameters live in the `.srt` blob (undecoded) and the environment `m_speedTree` parameters (`S4_WORLD.md`). |
| billboard / impostor | none in the graphs. Camera facing, if ever needed, is built from `g_vCameraRightWs`-like globals or `Position3WsToPs`; not required. |
| LOD fade / dither | pixel stage; not needed (one LOD chosen on the CPU by the mount). |
| morph / cloth | cloth has no vertex-shader cloth in the graphs (`environment\shaders\special\cloth.w2mg` is rigid at the colour tag); the facial/morph texture fetch (4.5) is character-only and permutation-only. |

## 6. What to implement first (visual parity)

1. **Nothing for rigid and skinned meshes** (98.3 % of uses): the current interpolant classification (SHADERGEN section 3) is right; skinned meshes need the engine's skinning, which the mount already does. Do not spend effort on a game-faithful vertex stage for them.
2. **Wind for trees and grass is not a shader-graph problem.** It needs the SpeedTree `.srt` decoder first (S4_WORLD open work); then use or adapt s&box `foliage.shader` / `trunk_bending.hlsl` with `g_vWindDirection`; per-vertex phase / stiffness come from the SRT vertex data, not from COLOR0. This is the only wind-like effect that would be visible across the whole map.
3. **Hair sway (4.2)** if hair is revisited: `pbr_hair_moving` (259 uses, mostly skinned heads/beards); a 10-line vertex function.
4. **Ghost wobble (4.3)** and **river / waterfall offset (4.4)**: effect materials, 304 + ~150 uses; cheap to emit as an optional vertex block of the generated shader (`#if` on a feature) because the parameters are material inputs the generator already maps. Defer unless those effects are in scope.
5. **Generator work item (when implemented): a `VsDeform` step in `Interpolants`**: for graphs whose colour-tag SV_Position expression has non-standard leaves (the table of 4), print the DAG (as `shader-dump ... vs` does) and emit it as `float3 TwDeform( float3 vPosOs )` using the same leaf mapping (`cb4` row -> `g_fl_/g_v_` parameter, `cb0[0].x` -> `g_flTime`). The DAG is already available from the tracer; the only new part is the mapping of `in.POSITION0 * cb2[8] + cb2[9]` to `vPositionOs` in the game's metre frame. Estimated at 52 graphs / 1,000 uses; not worth it before items 1 - 2.

## 7. Reproduce

```
set TW3_SCRATCH=<scratch>
Tw3.Tool shader-gen-worklist <scratch>      # writes shader_gen_worklist.tsv (239 colour graphs, 53,466 uses)
Tw3.Tool vertex-survey <scratch>            # ~4.5 min the first time (14,397 vertex shaders, dxc cached afterwards, ~1 min); prints the class table; writes vs_features.tsv, vs_by_graph.tsv, vs_uses.tsv
Tw3.Tool vertex-survey-all <scratch>        # all 800 graphs, colour tags only (282 vertex shaders, seconds); writes vs_all_graphs.tsv
Tw3.Tool shader-dump <graph> <tagHex> vs 4000 100   # a vertex stage as expressions (existing command)
```
Files written are feature tables (names of inputs, constant-buffer cells, ops), no shader bytes. `vs_uses.tsv` is cached: delete it to rescan the meshes (about 40 s).

## 8. Verified vs assumed, open questions

* **Run**: all counts and the class table; the tag-bit effects; that the colour-tag vertex stage of 167 graphs reads nothing but POSITION and the standard transform cells; that no graph's colour-tag vertex stage reads `COLOR0` for position; that the skinned permutation reads a structured buffer at t0 with 64-byte elements (the dxc resource table shows `StructuredBuffer<matrix<float, 4, 4>>`) and four weights; static-cache vertex shader counts.
* **Read by eye from traced expressions, not interpreter-checked**: the formulas in 4.2 - 4.6 and the skinning formula. The VS interpreter path was not run (`shader-alpha-verify` is pixel-only); a numeric check would need an IR run of the vertex shaders with random inputs against `DagEval` (the machinery exists: `Interpret`, `DagEval`).
* **Assumed**: the unit/origin of `cb0[0].x`; the contents of the bone buffer; the purpose of the 17 + 7 static-cache vertex shaders with trig; that SpeedTree shaders are not in either cache (not found by path name or semantic names, but not proven absent); which draws select the 0x40000 vertex-alpha permutation.
* **Open**: the `vertex_offset * 0` multiplier of 4.4; whether `pbr_hair_moving` constants are the whole hair animation (the skinned head also moves with the skeleton); SpeedTree wind (needs the `.srt` decoder); the vertex colour stream of meshes (present / absent per mesh) is not measured here.
