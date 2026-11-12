# Exact Witcher 3 material / shader formulas (workstream S3 findings)

Source of every formula: the game's own compiled shaders (`shaderdx12_0.cache`, DXIL, disassembled with `dxc -dumpbin`, traced symbolically by `Tw3.Tool shader-dump`, which grew out of the earlier `shader-alpha` tracer).
No shader bytes or disassembly are reproduced here, only formulas. Confidence tags: **[trace]** = read from the shader by the tracer and, where stated, cross-checked against an IR interpreter;
**[inferred]** = follows from the numbers but the shader cannot prove it; **[assumed]** = a guess that is only plausible.
Notation: `sat(x)` = clamp 0..1, `D` = `Diffuse` texture sample (raw bytes / 255, no sRGB decode), `N` = `Normal` sample, `UV` = mesh UV0 (passed through unscaled), `pow` as in HLSL, colours are 0..255 / 255.

## 0. What the shader cache tells us about structure (all **[trace]**)

* **Constant buffers are named by struct types that survive in the DXIL** (field names do not): `cb1 = CameraShaderConsts`, `cb2` (pixel stage) `= FrequentPixelConsts`, `cb4 = ShaderSpecificConstants` (the material block, one 16-byte row per `list2` slot), `cb6 = TerrainPixelConsts` (terrain: 32 x float2x4), `cb12/cb13` = frame/environment constants of the forward pass, `cb0` = viewport/time constants.
* **`FrequentPixelConsts` layout (pixel `cb2`)**: 7 x float4 (rows 0-6), float4x4 (rows 7-10), float4x4 (rows 11-14), 4 x float4 (rows 15-18). Used rows (meanings **[inferred]** from how pbr_std uses them): row 0 `x` wetness amount, `y` wetness range, `z` wetness threshold, `w` wet gloss (rain only; all 0 when dry); rows 7-9 and 11-13 = two colour-shift matrices (section 3.4); **row 2 = `(R, G, B, opacity)` per-draw effect colour and alpha**.
  In every blended graph `global(cb2[2].w)` multiplies the alpha (118 of the 120 graphs) and in additive graphs `cb2[2].xyz` multiplies the colour: it is the FX tint/opacity of the draw (default presumably `(1,1,1,1)`, **[assumed]**). `cb2[0].x` is used by many effect graphs as a "custom parameter 0" (`alpha_additive_shader`: `alpha = G * sat( bypass_custom0 * (1 - C0) + C0 )`, so `bypass_custom0 = 1` ignores it; use C0 = 1 for a placed mesh, **[assumed]**).
* **Vertex-shader `cb2` is a different buffer from the pixel-stage `cb2`**: VS `cb2[0..2]` = 3x4 world matrix (row r: `world.r = dot( rows[r].xyz, p ) + rows[r].w`), `cb2[8].xyz` / `cb2[9].xyz` = position dequantisation (`p = POSITION * cb2[8].xyz + cb2[9].xyz`, i.e. the mesh's quantisation scale and offset), `cb2[4..6]` = previous-frame world matrix.
* **`CameraShaderConsts` (`cb1`)**: `cb1[10].xyzw` = view-matrix z row (`viewZ = dot( cb1[10].xyz, world ) + cb1[10].w`; that it is the view matrix is **[inferred]**, it is what the soft-depth comparison needs), `cb1[36].xyz` = camera world position, `cb1[45..48]` = view-projection rows for camera-relative positions (`clip = M * ( world - cb1[36].xyz )`), `cb1[49..52]` = previous view-projection, `cb1[53].xyz` = previous camera position.
* **`cb0[0].x` is time in seconds** **[trace]**: `scroll = speed * cb0[0].x + uv * tile`, and the animated flipbook uses `frac( cb0[0].x * 0.15 ) * 64` as an 8 x 8 frame index.
* **`t15` is the scene depth buffer** **[trace]**: it is read at `SV_Position.xy * cb0[1].zw` (`cb0[1].zw` = 1 / viewport size) and linearised as `sceneZ = clamp( 1 / ( ( d * cb12[22].x + cb12[22].y ) * cb12[21].x + cb12[21].y ), +-3.4e38 )`.
  The pixel's own depth that it is compared with is the VS-provided **view-space z** (`viewZ` above). Soft depth is therefore always `sat( softness * ( sceneZ - viewZ ) )`, and `sceneZ` / `viewZ` are both distances along the view axis.
* **Interpolants (TEXCOORDn) differ per graph and per tag**: read them from the vertex shader of the same metadata record (`shader-dump <graph> <tag> vs`). Three families seen:
  * pbr_std family, GBuffer pass (tag 0x25): `TEXCOORD0` = current clip position, `TEXCOORD1` = previous clip position (motion vectors go to `SV_Target3`), `TEXCOORD2.xyz` = **0 in all five vertex permutations of pbr_std** (0x25, 0x2025, 0x20025, 0x22025, 0x40025, including the COLOR0 and instanced ones), so the wetness vertex factor `in.TEXCOORD2.z` used by the pixel shader is always 0 (**the whole wetness-by-vertex machinery is dead**), `TEXCOORD2.w, TEXCOORD3.z, TEXCOORD3.w` = **bitangent** `B = normalize( M * ( N x T ) * tangent.w )`, `TEXCOORD3.xy` = UV0, `TEXCOORD4.xyz` = world normal, `TEXCOORD5.xyz` = world tangent (pbr_std) or world position (the tint_mask_* graphs, with `TEXCOORD6` = world tangent). `N`, `T` come from the vertex as unorm `v * 2 - 1`; `M` is the 3x3 of the world matrix.
  * forward blended graphs (tag 0x21) such as lightshaft_mat: `TEXCOORD1.xyz` = fog in-scatter colour, **`TEXCOORD1.w` = fog amount (`1 - transmittance`)**, `TEXCOORD2.xy` = UV0, `TEXCOORD2.z` (or `.w` in other graphs) = view-space depth, `TEXCOORD3` = vertex colour (constant 1 when the VS has no COLOR input), `TEXCOORD4` = world normal, `TEXCOORD5` = world position.
    The FX graphs apply the fog as `colour *= sat( 1 - TEXCOORD1.w )`. m_fake_light_volume is a counter-example: `TEXCOORD2.xyz` = the **object-space** vertex normal (not rotated), `TEXCOORD2.w` = view z, `TEXCOORD3` = world position.
  * terrain (tag 0x2105): section 8.

## 1. Rules for reading material parameters (all **[trace]** / measured)

1. **An omitted `scalar` in a `.w2mg` parameter is 1.0, not 0** (`Tw3.Tool graph-scalar-defaults`: of 3,634 `CMaterialParameterScalar` chunks 2,521 write `scalar` and **none** writes the value 1, while 0 is written 674 times; 1,113 omit it). Examples of defaults that follow: `RSpecScale` 1, `VarianceOffset` 1, `Roughness_max` 1, `DetailPower` 1, `ColorShift_Enabled` 1, `ColorShift_ KeepGray` 1, `wetness_switch` 1, `alpha_value` 1, `subuvwidth`/`subuvheight` 1, `soft_alpha` 1, `alpha_multiplier` 1.
   Instances write full values, so this only matters for parameters an instance does not set.
   Colour defaults are written explicitly (`SpecularColor` 35/35/35/255, `VarianceColor` 128/128/128/255); other graph defaults (pbr_std_tint_mask_det): `DetailTile` (5,5,1,1), `AOPower` 0.5, `DetailAlbedoPower` 2, `DetailRange` 5, `DetailRotation` 0, `RSpecBase` 0, `Roughness_min` 0, `Translucency` 0, `ColorShift_ BlendColors` 0; textures default to `engine\textures\editor\grey.xbm` (Diffuse, TintMask) and `normal.xbm` (Normal, DetailNormal).
2. **Parameter names containing a space exist in the cache** (`ColorShift_ BlendColors`, `ColorShift_ KeepGray`, `Ambient - Fade [0-1]` ...): match them verbatim.
3. **Masking (alpha test)**: `CMaterialInstance.enableMask` is only ever written as 1 (2,892 mesh instances, never 0), so its default is 0. The masked permutation is **tag 0x4023** (depth pre-pass with discard, bit 0x4000); it exists for every graph that has a depth pixel shader (`Tw3.Tool shader-mask-flags`: all 648 bundle graphs with a tag-0x23 pixel shader also have one at 0x4023, whatever their `isMasked` flag).
   The alpha test is `discard when Diffuse.a < cutoff`, **cutoff 0.7** for the tint_mask / colorshift / pbr_spec_tint_mask_det / pbr_bob_pattern2 graphs (`Diffuse.a - 0.7 < 0`) and **0.33** for `pbr_std`, `pbr_det`, `pbr_std_no_wetness`, `pbr_std_ts`, `pbr_hair`, `pbr_hair_moving`, `pbr_spec`, `character_dismemberment_fx`, `pbr_plus_emissive`, `pbr_gemstones`; `pbr_hair_simple`: `sat( Diffuse.a + MaskAdd ) < 0.17`; ghost_under: 0.2; `dlc/bob pbr_std`: `Diffuse.a@(UV * TextureTile) < 0.7`. 615 other graphs have no material alpha test at all (only the LOD dither, section 7). Per-graph table with instance counts: `scratch/mask_table.tsv` joined with `graph_instance_counts.tsv` (regenerate, section 10).
   Which instances use the masked permutation is **[inferred]**: `masked = canOverrideMasked ? instance.enableMask : graph.isMasked` (pbr_std: `isMasked` 1, `canOverrideMasked` 1, `enableMask` on 1,143 of 21,182 instances; `pbr_hair`: `isMasked` 1 and no override). The depth pass of non-masked graphs has an empty pixel shader (1,886d3b..., `ret void`), so unmasked meshes never discard.
   The other three discards in every 0x4023 shader are the **LOD cross-fade dither** (a 16 x 16 dither texture `t18` against `TEXCOORD1.xy`, a fade texture against `TEXCOORD1.zw`) and a clip sphere (`dot( TEXCOORD0.xyz, TEXCOORD0.xyz ) < 1`); ignore them.
4. **Colour spaces (the rule the engine follows, measured in the shaders)**:
   * Colour parameters (`SpecularColor`, `VarianceColor`, the colour-shift palettes) are authored in **gamma space**; the shaders take `pow( c, 2.2 )` before multiplying and `pow( x, 1 / 2.2 )` before storing. Constants seen: 2.2 and 0.454545.
   * The GBuffer stores **albedo (RT0.rgb) and specular colour (RT2.rgb) gamma-encoded**; the lighting compute shaders decode RT0 with `pow( x, 2.2 )` and weight it with Rec.709 luminance (0.2126, 0.7152, 0.0722) (`staticshaderDx12_0.cache` entry 47d9ef0d..., which is an ambient / probe pass; the decode of RT0 is explicit there).
   * `Diffuse` is therefore a **gamma (sRGB) texture**: the shader samples the raw bytes and treats them as gamma colour (it does `pow( D, 2.2 )` for every multiplication in linear space). `Normal`, `TintMask`, `DetailNormal`, the terrain control map, and terrain normal arrays are **linear data**; `Normal.a` (gloss) and `DetailNormal.a` are linear too. In s&box terms: upload `Diffuse` (and terrain `diffuse` array, colour maps) as sRGB, everything else as linear.
   * What the s&box shader should output for albedo is therefore `A_lin = pow( D_gamma * ..., 2.2 )` where the formulas below produce gamma values, i.e. do the maths exactly as written (gamma in, gamma out) and convert once at the end, or equivalently sample `Diffuse` as sRGB and do the multiplications on the linear values.

## 2. pbr_std (GBuffer, tag 0x25) - the main lit shader **[trace]**, verified against the IR interpreter

`Tw3.Tool shader-dump 'engine\materials\graphs\pbr_std.w2mg' 25 ps` (set `TW3_DUMP_VERIFY=1` to compare with the IR interpreter: 16 output components x 6 random inputs, max relative error 1.4e-7; same check on tint_mask_det 2.0e-7, tint_mask_2det 1.2e-7, colorshift 1.1e-7).
Parameters read: textures `Diffuse` (t0) and `Normal` (t1); constants `wetness_switch`, `VarianceColor`, `VarianceOffset`, `SpecularColor`, `RSpecScale`, `RSpecBase`, `Translucency`, `ShadowGradient`. Four render targets:

**RT0 (albedo, translucency)**
1. `lum = D.r + D.g + D.b`, `v = ( VarianceOffset - 1 ) * 0.5`, `k = sat( ( ( 1 - lum * 0.6666 ) * sat( v ) + lum * 0.3333 ) * abs( v ) )`.
2. `albedo_c = lerp( D_c, sat( D_c * 1.5 * VarianceColor_c ), k )` for c in r, g, b. With the default `VarianceOffset` 1 this is the identity (`k = 0`); VarianceOffset 2 gives `k = 0.25` independent of the colour; VarianceOffset 0 gives `k = lum / 6`.
3. `RT0.rgb = sat( albedo_c * wetDark )` with `wetDark = ( wetness_switch * TEXCOORD2.z * ( max( albedo ) > 0.22 ? -0.3 : -0.15 ) + 1 ) * ( 1 - sat( sat( ( n_world.z - cb2[0].z ) / cb2[0].y ) * cb2[0].x * 0.4 ) )`. Dry: `TEXCOORD2.z = 0` and `cb2[0].x = 0`, so **`RT0.rgb = albedo_c`**. `D.a` is not read.
4. `RT0.w = Translucency` (raw float written to an 8-bit target, so effectively `sat( Translucency )`).

**RT1 (normal, gloss)**
5. `n_ts = ( N.rgb - 0.5 ) * 2` (all three channels are used, `n_ts.z = 2 * ( N.b - 0.5 )`; there is no z reconstruction and no renormalisation before the frame transform).
6. `n_world = n_ts.x * T + n_ts.y * B + n_ts.z * Nv` with `T` = world tangent, `B` = bitangent, `Nv` = world normal (section 0); on back faces the vector is reflected: `n = n - 2 * dot( Nv, n ) * Nv`. Then it is normalised and stored best-fit-encoded (`xyz = 0.5 * n / max|n| * LUT( max|n|, min|n| / max|n| ) + 0.5`, LUT = a global 2D texture; irrelevant for an s&box reproduction).
   **Green channel**: no flip, `B` carries the tangent-w sign.
7. `RT1.w = gloss`: for pbr_std, dry, **`gloss = N.a`** (the wet path is `g = lerp( N.a, N.a < 0.33 ? N.a * 0.95 : 0.33, TEXCOORD2.z )` followed by `sat( ( cb2[0].w - g ) * wet + g )` with `wet = sat( sat( ( n_world.z - cb2[0].z ) / cb2[0].y ) * cb2[0].x )`; both are inactive when dry).

**RT2 (specular colour)**
8. `s = RSpecBase + RSpecScale * ( 1 - N.a )` (scalar); `RT2.rgb_c = pow( sat( s * pow( SpecularColor_c, 2.2 ) ), 1 / 2.2 )`.
   (Dry; the wet branch pulls the value toward 0.02 via `cb2[0]` and, where the dry colour's max channel is below 0.2, toward 0.12, again gated by `TEXCOORD2.z`.)
   This is the **F0 / specular colour in gamma encoding**. `s` multiplies the *linear* colour, so `RT2.rgb = SpecularColor * s^(1/2.2)` when nothing saturates.
9. `RT2.w = ShadowGradient > 0 ? 0.5039 : 0.0020` (a one-bit flag, 128.5/255 vs 0.5/255).

**RT3** = screen-space velocity `( cur.xy/w - prev.xy/w ) * ( 0.5, -0.5 )`, `z` = depth difference, `w` = 1 (and `(2, 2, 0, 0)` when the velocity is 0): not needed.

Open (not decoded): how the lighting pass turns `RT1.w` (called gloss here because it enters `RSpecBase + RSpecScale * ( 1 - N.a )` and `Roughness_min/max` as `lerp( Rmin, Rmax, ... )`) into a specular lobe, and what it does with `Translucency`. The ambient/probe compute shader decodes only albedo (pow 2.2). The mapping `s&box roughness = 1 - gloss` is **[assumed]**: `RSpecScale * ( 1 - N.a )` makes the *reflectance* higher for low `N.a`, which hints at `N.a` being a roughness-like channel in `RSpec*` but a gloss in the stored `RT1.w`; decide by eye.

## 3. The tint_mask / detail family (pbr_std_tint_mask_det, _2det, _colorshift, _fresnel, _pattern) **[trace]**

Common inputs: `TintMask` (t3), `DetailNormal` (t2), `DetailTile` (xy used), `DetailRotation`, `DetailPower`, `DetailRange`, `DetailAlbedoPower`, `AOPower` (or `AmbientPower` in the 2det graph), `Roughness_min/max`, `ColorShift_*`, `SpecularColor`, `RSpecScale`, `RSpecBase`, `Translucency`. 7,000+ mesh instances use these graphs (pbr_std_tint_mask_det 2,349, _2det 1,994, _colorshift 1,190, _fresnel 226 + 93, _pattern 233 + 16).

### 3.1 TintMask channels (8,189 uses)
* **`TintMask.r` = ambient occlusion**: `ao = 1 + sat( AOPower ) * ( TintMask.r - 1 )` multiplies the albedo (`RT0.rgb *= ao`; `AmbientPower` in the 2det graph; `AOPower` 0.5 by default).
* **`TintMask.g` = colour-shift mask** (section 3.4) and, in the 2det graph, also the weight of `use_diffuse_for_spec`.
* **`TintMask.b` = detail mask**: values around 0.5 mean "no detail". In `_det` graphs `m1 = sat( ( TintMask.b - 0.55 ) * 2.2222 )` (detail only above 0.55). In `_2det` graphs `m1 = sat( ( b - 0.55 ) * 2.2222 )` selects detail 1 and `m2 = sat( ( 0.45 - b ) * 2.2222 )` selects detail 2.
  In the `_fresnel` graphs `TintMask.b` also multiplies the fresnel term.

### 3.2 Detail layer (`_det` graph; `u, v` = UV0, `dist` = distance camera to world position)
1. Detail UV: `uD = ( 1 - abs( r ) ) * Tile.x * u + r * Tile.y * v`, `vD = -r * Tile.x * u + ( 1 - abs( r ) ) * Tile.y * v` with `r = DetailRotation`, `Tile = DetailTile.xy` (for `r = 0` this is plain tiling; |r| = 1 degenerates to a shear, it is not a true rotation).
2. `dn = DetailNormal @ ( uD, vD )`, `rangeFade = sat( DetailRange - dist )` (full strength closer than `DetailRange - 1` m, zero at `DetailRange` m), `P = DetailPower`, `mask = sat( ( TintMask.b - 0.55 ) * 2.2222 )`.
3. **Detail albedo**: `f = max( 0, 1 - mask * ( dn.a - 0.5 ) * 0.5 * rangeFade * DetailAlbedoPower * P )`; `albedo_c = pow( pow( D_c, 2.2 ) * f, 1 / 2.2 )` (= `D_c * f^(1/2.2)`), then `* ao`. The `_det` graphs have no Variance parameters (the variance of section 2 step 1-2 applies only to pbr_std, _ts, _no_wetness, _parallax, _animated, _cards and _colorshift).
4. **Detail normal** (all three components used): `baseZ = 2 * ( N.b - 0.5 )`, `dnz = 2 * ( dn.b - 0.5 )`, `w = mask * rangeFade * baseZ * P`,
   `x = w * 2 * ( dn.r - 0.5 ) + dnz * 2 * ( N.r - 0.5 )`, `y = w * 2 * ( dn.g - 0.5 ) + dnz * 2 * ( N.g - 0.5 )`, `z = dnz * baseZ`, `n_ts = normalize( x, y, z )`, then the same frame transform as section 2 (`x * T + y * B + z * Nv`, with `T` in `TEXCOORD6` here).
5. **Gloss**: `d = mask * ( dn.a - 0.5 ) * 0.5 * rangeFade * P`; `RT1.w = sat( ( Roughness_max - Roughness_min ) * sat( d + N.a ) + Roughness_min )`. (`Roughness_max` defaults to 1, `Roughness_min` to 0.)
6. **Specular**: `s = RSpecBase + RSpecScale * ( 1 - sat( d + N.a ) )` (no Roughness remap here), `RT2.rgb_c = pow( sat( s * pow( SpecularColor_c, 2.2 ) ), 1 / 2.2 )`.
7. `RT0.w = Translucency`, `RT2.w = 0`.

`_2det`: `d = P * rangeFade * ( m2 * ( dn2.a - 0.5 ) * 0.5 + m1 * ( dn1.a - 0.5 ) * 0.5 )` (each `dn` sampled with its own `DetailTileN`, `DetailRotationN`), `f = max( 0, 1 - DetailAlbedoPower * d )`, gloss and specular as above with this `d`.
Detail normal: choose layer 1 when `TintMask.b > 0.5`, else layer 2; `w = baseZ * rangeFade * sat( ( abs( TintMask.b - 0.5 ) - 0.05 ) * 2.2222 ) * P`; the rest as in step 4 (`x = w * 2 * ( dn.r - 0.5 ) + dnz * 2 * ( N.r - 0.5 )` etc.).
`use_diffuse_for_spec` (2det): `base_c = lerp( pow( SpecularColor_c, 2.2 ), albedo_c_after_tint, use_diffuse_for_spec * TintMask.g )`, `RT2.rgb_c = pow( sat( s * base_c ), 1 / 2.2 )` (the albedo is the gamma-encoded value; the shader mixes it unconverted).

### 3.3 Variants
* `_fresnel`: `fr = pow( sat( 1 - dot( n_world, V ) ), FresnelPower ) * TintMask.b * FresnelStrenght` (`V` = unit vector to the camera) is **added to the gamma albedo** (r, g, b and the alpha channel used by the colour shift) after the detail darkening and before the AO / colour shift.
* `_pattern`: adds `Pattern_*` parameters and a `Pattern_Array` texture array (index, size, offset, rotation, three colours, roughness influence); not decoded in detail.
* `pbr_std_colorshift`: variance as in section 2 (`VarianceColor.w` is used for the alpha channel) followed by the colour shift; no detail layer.
* `pbr_std_ts` (two-sided), `pbr_std_no_wetness`, `pbr_std_parallax` (`Height`, `HeightScale`), `pbr_std_animated` (8 x 8 flipbook), `pbr_std_cards` (sub-UV cards with `BackTexture`) share the pbr_std outputs of section 2 with extra texture lookups; their texture parameters are listed as `cb4[..]` names by the tool when the graph file declares them as a different parameter type (display issue only).

### 3.4 Colour shift (`ColorShift_Enabled > 0`; `FrequentPixelConsts` rows 7-9 and 11-13)
Per pixel (after detail and AO prefactors): `rgba = ( r', g', b', D.a * f )` (gamma albedo and the alpha channel).
`t = ( TintMask.g )` if `ColorShift_ KeepGray <= 0`, else `TintMask.g * sat( ( ( maxc - minc ) / maxc - 0.1 ) * 5 )` (saturation based: grey pixels are kept).
Palette weight (`r, b` = the gamma albedo after the detail factor): when `ColorShift_ BlendColors > 0`, `u = sat( ( b / ( b + r ) - 0.3 ) * 1.4286 )`, `u' = sat( ( r / ( b + r ) - 0.3 ) * 1.4286 )`, `q = u / ( u + u' )` and the palette is `lerp( palette1, palette2, q )`; otherwise palette 2 is used when `r < b` and palette 1 when `r >= b` (read from the branch structure of the IR, `fcmp ult r, b`).
`out_row_k = lerp( x_k, dot( M_k, rgba ), t )` for the three rows `k` (r, g, b) where `M_k` = `lerp( cb2[7 + k], cb2[11 + k], q )` with palette 1 read as `( .x r, .y g, .z b, .w alpha )` and palette 2 as `( .z r, .y g, .x b, .w alpha )` (BGRA order).
The matrices are supplied per draw (entity appearance colours). **Default / identity values are not known** (**[assumed]**: an unmodified mesh gets identity matrices, so ignoring the colour shift is the safe choice). `ColorShift_Enabled` defaults to 1 in the graph.

## 4. Remaining pbr_std parameters in short
* `Translucency` -> RT0.w only (lighting-side effect, not decoded). Instance values -13.5 .. 8, median 0 (clamped by the 8-bit target to 0..1).
* `ShadowGradient` -> RT2.w flag only.
* `wetness_switch`, `Ambient*` (non-pbr_std), `Cavity*`, `Cubemap*` etc.: instances of pbr_std carry dozens of parameters from other graphs (`mat-param-stats` lists 90+ names); **only the parameters named in the section 2/3 formulas are read by the pbr_std-family pixel shaders** (`list2` of the metadata record; unlisted parameters are never read).
* Value ranges on real instances (`Tw3.Tool mat-param-stats graphs/pbr_std ... <names>`, count = instances that set the parameter, min / median / max): pbr_std (21,182 instances): `RSpecBase` -32 / 0 / 65 (10,391), `RSpecScale` -10 / 1 / 50 (10,440), `SpecularColor` median 60 (13,037), `VarianceOffset` -143 / 2 / 315 (9,799), `VarianceColor` median 128 (9,642), `Translucency` -13.5 / 0 / 8 (8,315), `wetness_switch` 0 / 1 / 1 (2,110), `DetailPower` -0.4 / 1 / 4 (1,222), `DetailRange` 0 / 5 / 100 (1,606), `AOPower` 0 / 0.6 / 4 (1,141); `Roughness_min/max` 211-224 instances. Values outside 0..1 are common (the shader saturates only where shown), so keep them as written.

### 4b. Parameter-by-parameter summary (what to implement; evidence; confidence)

Legend: **T** = verified by trace of the game's pixel shader (and IR-interpreter check where section 9 says so), **I** = inferred (not provable from the shader). "Evidence" names the metadata record (graph + tag) and the traced output.

| Parameter | Formula (dry, static mesh) | Evidence | Conf. |
|---|---|---|---|
| `Diffuse` (rgb) | gamma colour; sampled raw; albedo = variance(D) in pbr_std, detail/AO/tint chain in the tint_mask graphs | RT0 of pbr_std 0x25, tint_mask_det 0x25; lighting CS decodes RT0 with `pow( x, 2.2 )` (static cache 47d9ef0d) | T |
| `Diffuse.a` | not read by RT0 in pbr_std; alpha test `a < cutoff` (0.33 / 0.7 by graph, section 1.3); 4th channel of the colour shift in the tint graphs | tag 0x4023 discard conditions (`shader-mask-sweep`) | T (cutoff), I (when masked is on) |
| `Normal.rgb` | `n_ts = ( rgb - 0.5 ) * 2`, all three channels, frame `T, B, Nv` | RT1.xyz expression, pbr_std 0x25 | T |
| `Normal.a` | gloss (RT1.w); enters specular as `1 - N.a` | RT1.w and RT2 expressions | T |
| `SpecularColor` | gamma colour (0..255 / 255); `RT2 = pow( sat( s * pow( C, 2.2 ) ), 1/2.2 )` | RT2.xyz, pbr_std 0x25 | T |
| `RSpecScale`, `RSpecBase` | `s = RSpecBase + RSpecScale * ( 1 - gloss )`; default scale 1, base 0 | RT2.xyz; terrain step 9 has the same shape | T |
| `Translucency` | RT0.w, raw; consumed by lighting (not decoded) | RT0.w = parameter | T (stored), open (use) |
| `VarianceColor`, `VarianceOffset` | section 2 steps 1-2; default offset 1 = no variance, default colour 128/255 | RT0.xyz; defaults from `graph-scalar-defaults` and graph dump | T |
| `wetness_switch` | multiplies the wetness vertex factor `TEXCOORD2.z`, which is the constant 0 in all five pbr_std vertex permutations, so it has no effect | VS dumps of pbr_std tags 0x25, 0x2025, 0x20025, 0x22025, 0x40025 | T |
| `ShadowGradient` | RT2.w flag only | RT2.w | T |
| `TintMask.r / .g / .b` | AO / colour-shift mask (+ `use_diffuse_for_spec`) / detail mask (+ fresnel weight) | section 3.1; RT0, RT1, RT2 of tint_mask_det and _2det | T |
| `AOPower` (`AmbientPower` in 2det) | `ao = 1 + sat( p ) * ( TintMask.r - 1 )` | RT0.xyz | T |
| `DetailNormal.rgb` | detail normal, blended as section 3.2 step 4 | RT1.xyz | T |
| `DetailNormal.a` | detail albedo and gloss modulation about 0.5 (`( a - 0.5 ) * 0.5`) | RT0, RT1.w, RT2 | T |
| `DetailTile`, `DetailRotation` | detail UV `( ( 1 - abs r ) Tx u + r Ty v, -r Tx u + ( 1 - abs r ) Ty v )` | RT0/RT1 sample coordinates | T |
| `DetailPower` | strength factor `P` of the detail normal, albedo and gloss terms; default 1 | all three | T |
| `DetailRange` | `sat( DetailRange - dist )` distance fade of the detail | RT0/RT1/RT2 | T |
| `DetailAlbedoPower` | scales the detail albedo term | RT0 | T |
| `Roughness_min/max` | `gloss = sat( ( max - min ) * sat( d + N.a ) + min )`; defaults 0 and 1 | RT1.w of tint_mask_det | T |
| `ColorShift_*` | section 3.4 | RT0, RT2 of tint_mask graphs | T (formula), I (default palette = identity) |
| `use_diffuse_for_spec` | section 3.2 (2det) | RT2 of tint_mask_2det | T |
| `FresnelPower`, `FresnelStrenght` | section 3.3 | RT0 of `_fresnel` | T |
| `enableMask` | selects the 0x4023 permutation (inferred rule, section 1.3) | `shader-mask-flags`, `mat-sweep` | I |
| sRGB | colour textures/params gamma, data textures linear (section 1.4) | `pow 2.2 / 0.4545` constants in RT0, RT2 and the lighting CS | T (shader convention), I (RT format) |

## 5. Blended graphs: exact alpha (and the additive colours) **[trace]**; `G = cb2[2].w`

All forward pixel shaders are tag 0x21 (the permutation with the fewest flag bits). Shorthand: `dist` = distance camera to world position; `softZ( k ) = sat( k * ( sceneZ - viewZ ) )` (section 0); `nearF = sat( ( dist - blend_near_end ) / ( blend_near_start - blend_near_end ) )`, `farF = sat( ( dist - blend_far_start ) / ( blend_far_end - blend_far_start ) )`; `fog` = `TEXCOORD1.w`.
Already reproduced in `tw3_standard` before this work: transparent_reflective, the three river graphs, glow_plane_shader, m_world_transparency (about 121 of the 606 mesh uses). The expressions below come from `shader-alpha <graph>` (and `shader-dump ... vs` for the interpolants); `shader-alpha-verify` is still `VERIFY OK` on transparent_reflective, m_fake_light_volume, alpha_standard and pbr_voal (worst error 8.4e-7).

* **transparent_lit** (88 meshes; transparent_lit_vert has no mesh): `alpha = sat( G * sat( ReflectionPower * Lspec + min( Diffuse.a, Opacity ) ) )`, with `Lspec = 0.299 R + 0.587 G + 0.114 B` of the **specular lighting** the shader itself computes (it makes the glass more opaque where it reflects). With `Lspec = 0` it is `sat( G * min( Diffuse.a, Opacity ) )`, which is exactly the whole alpha of **transparent_lit_vert** (resolved fully; deps: `Opacity`, `Diffuse.a`, `G`).
  Instances: 161 (`Opacity` is a clamp on the diffuse alpha, not a gain).
* **m_fake_light_volume** (20 meshes): `t1 = sceneZ - viewZ` (viewZ = `TEXCOORD2.w`), `facing = sat( dot( normalize( camPos - worldPos ), objNormal ) )` (`objNormal` = `TEXCOORD2.xyz`, the **object-space** normal, `worldPos` = `TEXCOORD3.xyz`),
  `alpha = sat( sat( spreading_from0to1 * t1 ) * sat( pow( facing, 6 ) ) * ( 1 - sat( t1 * 0.01 ) ) * lerp( night_multiplier, day_multiplier, cb0[9].w ) * sat( ( dist - alpha_startdist ) / ( alpha_enddist - alpha_startdist ) ) * G )`. `cb0[9].w` is a day/night blend (**[inferred]**: 0 = night, 1 = day from the lerp order). Colour terms (`color`, `intensity`, `bg_blend_from_negative1to1`) not traced.
* **q402_fog_ground** (15 meshes; q402_fog_m is the same family): `alpha = sat( nearF2 * ( c - farF2 * c ) * G )` with `nearF2 = sat( ( dist - near_startdist ) / ( near_enddist - near_startdist ) )`, `farF2 = sat( ( dist - far_startdist ) / ( far_enddist - far_startdist ) )` and
  `c = fadeV * fadeU * sat( soft * sat( ( alpha_b - alpha_a ) * Sampler1.r( uvD ) + alpha_a ) * sat( pow( 1 - sqrt( sat( 1 - dot( N, V ) ) ), fresnel_power ) ) * alpha_multiply ) * volumeTerm`, where `soft = sat( soft_alpha * ( sceneZ - TEXCOORD3.z ) )` (viewZ), `uv = texture_coord * TEXCOORD3.xy * tex_coord_vector` (`TEXCOORD3.xy` = UV0), `uvD = uv + distort_amount * normal.rg( uv ) + time * texture_speed * tex_speed_vector`.
  `fadeU`, `fadeV` are smoothsteps of the UV (`TEXCOORD3.x`, `.y`) between constants **read from a structured buffer** (`dx.op.rawBufferLoad`, per-draw data, not material parameters: not recoverable; use 1) and `volumeTerm` is a fog-volume intersection term (`cb13[32..33]`, scene depth, switched by `cb12[67].w`); use 1. **[trace]** structure; the buffer-fed terms are not reproduced.
* **alpha_standard** (5 meshes): `A = nearF * pow( t13, alpcha_power )` (the parameter is spelled `alpcha_power`; `t13` = `diffuse.a` of a sub-UV flipbook cell (`subuvwidth` x `subuvheight`), frame `TEXCOORD1.x` with `frac( TEXCOORD1.x )` cross-fade between two cells, UV `TEXCOORD1.yz` displaced by two scrolling `distortion_texture` samples: `uv' = uv + ( tex.rg( size1 * uv + speed1 * time ) * tex.rg( size2 * uv + speed2 * time ) - distortion_scale ) * distortion_multiply`),
  `alpha = sat( G * sat( ( A - farF * A ) * TEXCOORD3.w * softZ( soft_transparency_value ) * alpha_value ) )` with the soft depth compared against `TEXCOORD1.w` (viewZ) and `TEXCOORD3.w` = vertex alpha. `interior_volume` lerps `t13` toward `t13 * volume` inside fog volumes (use 0).
* **pbr_voal** (fresnel glass; 4 bob + 3 ep1 meshes): `nd` = `normalize( normal_blend_base * detail.b2 * N_ts.xy + k * ( detail.rg - 0.5 ), detail.b2 * N_ts.z )` with `detail.b2 = 2 * ( detail.b - 0.5 )`, `k = sat( normal_blend_detail + ( 1 - dot( n_world_base, V ) )^2 ) * N_ts.z * 2` (detail sampled at `detail_tile * UV`), rotated to world with the usual frame;
  `fr = pow( F, fres_pow )` where `F = fres_multi * sat( 1 - abs( dot( nd_world, V ) ) )^2` (bob variant) or `F = pow( sat( 1 - abs( dot( nd_world, V ) ) ), fres_multi )` (ep1 variant), `alpha = sat( G * sat( ( op_max - op_min ) * sat( fr ) + op_min ) )` (ep1: additionally `* ( cb2[0].z + 1 )`, use `cb2[0].z = 0`). The two variants differ in the exact fresnel expression: read it with `shader-alpha` for the graph path in use.
* **hanging_lamp_light** (5): `alpha = sat( G * ( Diffuse.r( uv * ( 0.5, 1 ) ) * 0.5 + 0.5 ) )`. **alpha_additive_shader** (3): `alpha = sat( G * sat( bypass_custom0 * ( 1 - C0 ) + C0 ) )` with `C0 = cb2[0].x` (use `C0 = 1`). **burned_surface** (11): `alpha = sat( G * ( bypass_custom0 * ( x - C0 * x ) + C0 * x ) )` with `x = sat( alpha_multiplier * clamp( clamp( pow( ( 1 - ( v - 0.5 )^2 ) * ( 1 - ( u - 0.5 )^2 ), 10 ), 0, 1 ) * 2 + smoke.r( texture_coord * uv * 3 ) - 1, 0, 1 ) ) * TEXCOORD3.w * softZ( soft_alpha )` (`C0 = cb2[0].x`, use 1).
* **m_waterfall_mesh** (12 meshes): `alpha = sat( G * softZ( depth_alpha ) * sat( ( 1 - pow( sat( 1 - abs( dot( T5, V ) ) ), 0.5 ) ) * clamp( clamp( pow( 1 - ( u - 0.5 )^2, 8 ), 0, 1 ) - 1 + water.a( main_speed * time + main_coord * uv ) * 1.5 * water.a( second_speed * time + second_coord * uv ), 0, 1 ) ) )` (`T5` = `TEXCOORD5.xyz`, a world direction (normal), `viewZ` = `TEXCOORD2.z`, `worldPos` = `( TEXCOORD2.w, TEXCOORD4.w, TEXCOORD5.w )`).
  Colour: `rgb = lerp( shaded, fogRGB, fog ) * softZ * ... * G` where `shaded` is a desaturated, night/day-lit water colour (`shadow_night/day`, `light_multiplier`, `cb12[259].xyz`, the normal-map lighting term); not reproduced.
* **Additive graphs** (alpha 0; only the colour matters) - **lightshaft_mat / m_lightshafts / lightshaft_mesh** (6 meshes): `rgb_c = G * ( 1 - fog ) * cb2[2].c * pow( max( 0, softZ( soft_transparency_value ) * color_multiply_value * TEXCOORD3.w * color_multiply.c * ( t2 - farF * t2 ) * alpha_value * ( 1 - q * q ) ), 2.2 )`, `t2 = nearF * diffuse.c( uv )`, `q = sat( 1 - abs( dot( normalize( worldNormal ), V ) ) )`.
  **m_waterfall_mesh_2** (1): `rgb_c = G * cb2[2].c * ( 1 - fog ) * sat( ( clamp( pow( 1 - ( u - 0.5 )^2, 8 ), 0, 1 ) - 1 + normal_and_splash.a( uv * texture_coord + time * texture_speed ) ) * softZ( soft_alpha ) * alpha_multiplier ) * TEXCOORD2.c` (`TEXCOORD2.xyz` = per-vertex colour, **[inferred]**).
  **emisive / emissive** (10 + 8 meshes) and **ghost_over** (129 meshes): large noise / distortion colour expressions (ghost_over about 10,000 nodes, `scratch\alpha_sweep_full.txt`); the knobs are `cb2[2].xyz` (tint), `cb2[0].w` (appear/dissolve interpolation) and time. **Not reproduced.**

**Coverage (`shader-alpha-sweep`, 8 s):** 120 blended graphs are imported by meshes (606 mesh uses), all 120 trace without failure. With the formulas above the following mesh uses move from "guess" to "formula": transparent_lit 88, m_fake_light_volume 20, q402_fog_ground 15 (partial: 2 terms fixed at 1), m_waterfall_mesh 12, burned_surface 11, pbr_voal 7, alpha_standard 5, hanging_lamp_light 5, alpha_additive_shader 3 = **166 mesh uses in 9 graphs** (plus 7 additive graphs with decoded colour structure: lightshafts 6, waterfall_mesh_2 1). Together with the ~121 meshes already covered that is about 290 of 606. Not done: ghost_over (129), the emissive pair (18), and the ~60 rarer FX graphs of 1-4 meshes each (their expressions are in `scratch\alpha_sweep.txt`).

## 6. `cb2[2].w`, `cb0[0].x`, `t15`: verdict
* `cb2[2].w` (pixel stage `FrequentPixelConsts` row 2) = the draw's FX opacity multiplier, `cb2[2].xyz` = its colour multiplier: **[trace]** that they are *applied* exactly as written above; that the default is 1 is **[assumed]**.
* `cb0[0].x` = time in seconds **[trace]** (flipbook arithmetic and `speed * t` scrolling).
* `t15` = scene depth (hardware depth, sampled with `SV_Position * cb0[1].zw`), linearised with `cb12[21..22]`; the quantity compared with it is the VS view-space z **[trace]**.

## 7. LOD dither (all pbr / masked permutations; for completeness)
Cross-fade between LODs is a screen-door discard in tags x023: `ditherTex( pixel % 16 ) * fade.x + fade.y < 0`, `fadeTex( uv ) * fade.z + fade.w < 0` (`fade` = `TEXCOORD1`), plus a clip sphere. Not needed in s&box.

## 8. Terrain (`levels\<world>\terrain_material.w2mg`, tag 0x2105: hull + domain + pixel) **[trace]** (4-iteration loop unrolled by the tracer; **not** verified by the IR interpreter, which cannot run the loop / derivative instructions; the control-word layout and the `slopeThresholds` / `scales` arrays agree with the earlier decode)

Resources of the pixel shader: `t0` diffuse array, `t1` normal array (mip-major texture arrays), `t3` per-tile colour-map array, `t5` control map array (u32 per texel, slice `TEXCOORD1.x`), `t13` best-fit LUT, `cb6 = TerrainPixelConsts` (32 x `float2x4`: register `2 * i` = `val[i]`, `2 * i + 1` = `val2[i]`; `i` = texture id - 1, clamped to 31).
Interpolants (from the domain shader): `TEXCOORD0.xy` = control-map UV in the tile, `TEXCOORD0.zw` = colour-map UV, `TEXCOORD1.x` = tile slice in the control array, `TEXCOORD1.y` = colour-map slice, `TEXCOORD2` = `TEXCOORD3` = unit terrain normal (from the height field), `TEXCOORD4.xyz` = **world position (metres)**; its `z` is `( cb5[0].y - cb5[0].x ) * height.r + cb5[0].x` with `height` an R16_UNORM sample, i.e. `h / 65535`, matching the verified `lowestElevation + h / 65535 * ( highest - lowest )`.

Pixel shader, step by step (all four bilinear neighbours `k` of the control texel at `p * size - 0.5` with weights `w_k` = ( 1 - fx ) ( 1 - fy ) etc.; a "bilinear sum" below is `sum_k w_k * ( ... )`; `cw_k` = control word of neighbour k):
1. Decode `cw`: `base = ( cw & 31 ) - 1`, `overlay = ( ( cw >> 5 ) & 31 ) - 1`, `slopeIdx = ( cw >> 10 ) & 7` into `{ 0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.98 }`, `scaleIdx = ( cw >> 13 ) & 7` into `{ 0.333, 0.166, 0.05, 0.025, 0.0125, 0.007, 0.0035 }` (both arrays read from the shader: confirmed).
2. **Base layer**: planar `diffuse( base ).rgb` and `normal( base ).rgba` at `UV = worldPos.xy * 0.333` (constant 0.333, not the scale table), bilinear sum over the neighbours.
3. **Overlay layer** (per neighbour): triplanar with weights `a_y = max( |n.y| - 0.576, 0 )`, `a_x`, `a_z` likewise (`n` = terrain normal), normalised by their sum: plane XZ uses `( -x, -z ) * s`, plane XY uses `( x, y ) * s`, plane YZ uses `( -y, -z ) * s` (`s = scales[ scaleIdx ]`, world position in metres), sampled in slice `overlay` of both arrays; the normal's green channel is flipped (`1 - g`) for the YZ plane always and for the XZ plane when `n.y < 0`; bilinear sum over the neighbours.
4. **Normals**: `bn = normalize( bilinear( base normal.rgb - 0.5 ) )` and `on = normalize( bilinear( overlay normal.rgb - 0.5 ) )` are tangent-space vectors that are rotated into world space with the frame `T = normalize( ( 1 - n.x^2, -n.x n.y, -n.x n.z ) )`, `B = n x T`, `N = n` (terrain normal): `bw = bn.x T + bn.y B + bn.z N`, `ow` likewise.
   `m = bilinear( val.z[ overlay ] )` (normal blend), `c = bilinear( val.y[ overlay ] ) * n.z` (flatten), `(gx, gy) = lerp( ( ow.x / ow.z, ow.y / ow.z ), ( bw.x / bw.z, bw.y / bw.z ), m )`, **`N_blend = normalize( gx, gy, 1 )`** (world, z up).
5. **Slope weight** (the slope blend): `v = lerp( ow, ( 0, 0, 1 ), c )` (not normalised), `angle = acos( sat( v.z / |v| ) )`, `tanSat = sat( tan( angle ) )` (series `a + a^3 ( 1/3 + 2 a^2 / 15 )`), `st = bilinear( slopeThresholds[ slopeIdx ] )`, `soft = bilinear( val.x[ base ] )`, **`s = sat( ( tanSat - st ) / ( sat( soft + st ) - st ) )`**. (`val.x` of the BASE texture, as already used by `tw3_terrain`.)
6. **Final normal**: `N_final = lerp( N_blend, ow, s )` (per component, then normalised) -> RT1.xyz (best-fit encoded); back faces are reflected about `TEXCOORD3`.
7. **Gloss**: `RT1.w = lerp( bilinear( base normal.a ), bilinear( overlay triplanar normal.a ), s )`.
8. **Albedo**: `a = lerp( bilinear( base diffuse.rgb ), bilinear( overlay triplanar diffuse.rgb ), s )`; `m = colourMap.r( TEXCOORD0.zw, slice TEXCOORD1.y )` (all channels use `.r`); **`RT0.rgb = sat( rim + overlayBlend( a, m ) )`**, `overlayBlend( a, m ) = m < 0.5 ? 2 a m : 1 - 2 ( 1 - a ) ( 1 - m )` per channel (a is gamma-encoded, no pow). The rim term is `rim = pow( sat( 1 - dot( N_final, V ) ), 16 ) * lerp( bilinear( val2.w[ base ] ), bilinear( val2.w[ overlay ] ), s )` (`V` = unit vector to the camera, `N_final` not renormalised). `RT0.w = 0`.
9. **Specular**: `gloss' = lerp( base gloss, overlay gloss, s )` (same as RT1.w), `sc = lerp( bilinear( val2.x[ base ] ), bilinear( val2.x[ overlay ] ), s )`, `rb = lerp( val2.y base, val2.y overlay, s )`, `rs = lerp( val2.z base, val2.z overlay, s )` (each bilinear), `RT2.rgb = pow( sat( pow( sc, 2.2 ) * ( ( 1 - gloss' ) * rs + 3 * ( rb - 0.5 ) ) ), 1 / 2.2 )` (grey). This is exactly the pbr_std formula with **`SpecularColor = val2.x`, `RSpecScale = val2.z`, `RSpecBase = 3 * ( val2.y - 0.5 )`**. `RT2.w = 0`, `RT3 = ( 2, 2, 0, 0 )` (no velocity).

**Colour space of the terrain:** the diffuse array, the per-tile colour map `m` and the overlay blend of step 8 all live in the same **gamma-encoded** domain (raw samples, no `pow( x, 2.2 )` anywhere in the pixel shader except the specular colour of step 9; `RT0.rgb` is stored gamma-encoded like every other albedo). To reproduce the look in s&box either sample the arrays raw (no sRGB decode) and convert the final `RT0.rgb` once with `pow( x, 2.2 )`, or accept a slightly different overlay blend.

**Meaning of the 8 floats per ground texture (`textureParams`, `val` = Vector4 `x y z w`, `val2` = Vector4):**
| field | meaning | evidence |
|---|---|---|
| `val.x` | slope softness `p` of the BASE texture (denominator `sat( p + st ) - st`) | step 5 |
| `val.y` | "flatten": pulls the OVERLAY normal toward up in the slope test, scaled by `n.z` | step 5 |
| `val.z` | OVERLAY-vs-BASE normal-gradient blend `m` (0 = overlay normal, 1 = base normal) | step 4 |
| `val.w` | **not read** | no read of component 3 of an even register in any of the three terrain pixel permutations (tags 0x2105, 0x6105, 0x42105, checked by regex over the traced expressions) |
| `val2.x` | specular colour (grey, gamma) | step 9 |
| `val2.y` | `0.5 + RSpecBase / 3` | step 9 |
| `val2.z` | `RSpecScale` | step 9 |
| `val2.w` | strength of the `pow( 1 - N.V, 16 )` rim added to the albedo (blended base to overlay by `s`) | step 8 |
All of `val.x/y/z`, `val2.*` are read from the base id (`val.x`, `val2.w`, and the `base` side of `val2.x/y/z`) or the overlay id (`val.y`, `val.z`, and the overlay side of `val2.*`) as marked, each bilinearly weighted by the four control-texel neighbours, so a texture's constants show up smoothed across texel borders. The control map itself is a hard-switch tuple per texel; the smooth look is this bilinear blend of constants (and of the sampled colours) by hand.

## 9. What was verified by running code, and how (summary)
* Symbolic tracer output vs the IR interpreter (same instruction semantics, so it checks the tracer's folding, branches and phis, not the semantics of `sat`, `rsqrt`...): pbr_std 1.4e-7, tint_mask_det 2.0e-7, tint_mask_2det 1.2e-7, colorshift 1.1e-7 (`TW3_DUMP_VERIFY=1 shader-dump ...`); `shader-alpha-verify` on transparent_reflective, m_fake_light_volume, alpha_standard, pbr_voal: all `VERIFY OK`, worst 8.4e-7. The terrain dump (loop unrolled 4 times, constant-array and local-array memory modelled) and the domain / vertex dumps are **not** interpreter-verified.
* Counts: 678 `.w2mg` read; 3,634 scalar parameters (default = 1); 764 graphs with a 0x4023 pixel shader (87 distinct discard sets; 615 with only the LOD dither); 800 graph paths in the metadata; 940 static-cache shaders disassembled (`shader-static-scan`, 5 s).
* Structure names: `CameraShaderConsts`, `FrequentPixelConsts`, `ShaderSpecificConstants`, `TerrainPixelConsts`, `SharedPixelConsts`, `CSConstants`, `ShadingParams`, `LightParams`, `DimmerParams` appear as DXIL struct types (field names are stripped).

## 10. Re-running every check (from the repo; set `TW3_SCRATCH` to a scratch folder OUTSIDE the repo — the dumps quote shader expressions; `t.sh` in the original workstream was just a wrapper for `dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll`)
```
dotnet build Tw3.Tool -c Release
./t.sh shader-dump 'engine\materials\graphs\pbr_std.w2mg' 25 ps 5000 100            # RT0..RT3 of pbr_std (add TW3_DUMP_VERIFY=1 for the interpreter check)
./t.sh shader-dump 'engine\materials\graphs\pbr_std.w2mg' 25 vs 5000 100            # the vertex stage of the same record (interpolants)
./t.sh shader-dump 'levels\prolog_village\terrain_material.w2mg' 2105 ps 6000 100 4 # terrain pixel shader, loop unrolled 4 times (arg 6 = trip count)
./t.sh shader-dump 'levels\prolog_village\terrain_material.w2mg' 2105 ds 3000 100   # domain shader (hs / gs also work)
./t.sh shader-mask-sweep 4023                  # discard conditions (alpha test cutoffs) of every graph; writes scratch\mask_table.tsv
./t.sh shader-mask-flags                       # isMasked / canOverrideMasked / blend vs 0x23 and 0x4023 pixel shaders
./t.sh graph-scalar-defaults                   # the "omitted scalar = 1.0" evidence
./t.sh mat-param-stats 'graphs/pbr_std' 4 Normal,RSpecBase,...   # value ranges of chosen parameters on mesh instances; writes scratch\graph_instance_counts.tsv
./t.sh shader-static-scan "$(cygpath -w scratch/static_ll)"      # disassemble all 940 static-cache shaders and summarise them
./t.sh shader-paths [filter]                   # graph paths in the shader metadata with their pixel-shader tags
./t.sh shader-alpha 'fx\shaders\alpha_standard.w2mg'; ./t.sh shader-alpha-sweep; ./t.sh shader-alpha-verify <graph> ...   # pre-existing, still passing
```

Verifier notes for section 10: `TW3_DUMP_VERIFY=1 ./t.sh shader-dump <graph> <tag> ps ...` prints `verify: N output components, M comparisons against the IR interpreter, max rel err E` (only when no loop trip count is given; the interpreter cannot run the terrain loop, derivative or domain-shader instructions, so terrain, hull, domain output is trace-only). `./t.sh shader-alpha-verify <graph substring>...` prints `VERIFY OK` per graph. `./t.sh shader-meta-verify` re-checks the metadata region (438,220 records tile 110,779,292 bytes). A before/after comparison of `shader-alpha-sweep` on the unmodified tool and on this copy: both analyse 120 graphs, 0 failures, 46 reports with opaque leaves each; only 2 of the 120 expression strings differ (transparent_lit and one other, where a branch is now resolved as a select instead of an unresolved phi).

## 11. Files (merged into the repo) and the Program.cs dispatch lines (already applied to `Tw3.Tool\Program.cs`)

Private copy: `C:\Users\Rexami\AppData\Local\Temp\s3_work` (backup of the sources: `C:\Users\Rexami\AppData\Local\Temp\s3_backup`). Build: `dotnet build Tw3.Tool -c Release` (0 warnings, 0 errors).

| File | State | What |
|---|---|---|
| `Tw3.Tool\ShaderAlphaProbe.cs` | changed (owned) | `ParseIr` takes an entry name (`ps_main`, `vs_main`, `hs_main`, `ds_main`); instruction metadata suffixes (`, !dx.precise !N`) are stripped so precise FMad chains parse; tracer options (used by `shader-dump` only): memory model (global constant arrays become `arr:NAME( idx )`, local arrays take the single store to a constant index, dynamic constant-buffer rows become `cbNrow( reg, comp )`), loop unrolling (`SetupLoop( trip )`); new commands `Dump` (`shader-dump`, with discard conditions and the `TW3_DUMP_VERIFY=1` interpreter check) and `MaskSweep` (`shader-mask-sweep`) |
| `Tw3.Tool\ShaderCacheProbe.cs` | changed (owned) | adds `StaticScan` (`shader-static-scan`): disassembles all 940 shaders of `staticshaderDx12_0.cache` and prints a one-line summary each |
| `Tw3.Tool\ShaderMetaProbe.cs` | unchanged | |
| `Tw3.Tool\ShaderPathsProbe.cs` | new | `shader-paths [filter]`, `shader-mask-flags` |
| `Tw3.Tool\MatParamStatsProbe.cs` | new | `mat-param-stats [graph substring] [topN] [comma separated parameter names]` (resolves instance to `.w2mi` chains to the graph, per-parameter value ranges; writes `graph_instance_counts.tsv` into `TW3_SCRATCH`) |
| `Tw3.Tool\GraphScalarDefaultsProbe.cs` | new | `graph-scalar-defaults` |
| `docs\SHADER_FORMULAS.md` (this document; `S3_SHADER_FORMULAS.md` in the workstream copy) | new | this document |
| `Tw3.Tool\Program.cs` | the lead added the dispatch lines below | done at merge time |

Dispatch lines (already in `Tw3.Tool\Program.cs`):
```
if ( command == "shader-dump" ) return ShaderAlphaProbe.Dump( args[1], args[2], args[3], args.Length > 4 ? int.Parse( args[4] ) : 1500, args.Length > 5 ? int.Parse( args[5] ) : 60, args.Length > 6 ? int.Parse( args[6] ) : 0 );
if ( command == "shader-mask-sweep" ) return ShaderAlphaProbe.MaskSweep( args.Length > 1 ? args[1] : "4023" );
if ( command == "mat-param-stats" ) return MatParamStatsProbe.Run( args.Length > 1 ? args[1] : "", args.Length > 2 ? int.Parse( args[2] ) : 20, args.Length > 3 ? args[3].Split( (char)44 ) : null );
if ( command == "shader-static-scan" ) return ShaderCacheProbe.StaticScan( args[1] );
if ( command == "shader-paths" ) return ShaderPathsProbe.Run( args.Length > 1 ? args[1] : "" );
if ( command == "shader-mask-flags" ) return ShaderPathsProbe.MaskFlags();
if ( command == "graph-scalar-defaults" ) return GraphScalarDefaultsProbe.Run();
```
Suggested `docs\TOOLS.md` rows: `shader-dump <graph> <tagHex> <ps|vs|hs|ds|gs> [maxNodes] [inlineLimit] [loopTrip]` (every output component of one stage as an expression, plus discards; `TW3_DUMP_VERIFY=1` adds the interpreter check); `shader-mask-sweep [tagHex]` (alpha-test conditions of all graphs); `shader-mask-flags`; `shader-paths [filter]`; `shader-static-scan <outDir>`; `mat-param-stats`; `graph-scalar-defaults`.

**WARNING (rule 3 of the project):** the workstream's scratch dumps (`alpha_cache\*.ll`, `static_ll\*.ll`, `*.txt`) are `dxc -dumpbin` disassembly of the game's shaders and expressions derived from them. They must never be copied into the repository, the mount output or any shipped folder. Only this document (formulas in prose) and the C# probes live in the repo. (`TW3_SCRATCH` selects where the tool writes.)

Incident note: partway through the work the private copy lost all files that I had not modified (cause unknown; the original project was verified intact with `git status`). They were restored from the original with a copy that excludes existing files; my modified sources were never affected.

## 12. Open / assumed (honest list)
1. **Lighting pass not decoded**: how `RT1.w` (gloss) becomes a specular lobe or roughness, how `Translucency` and `RT2.rgb` are used, and the RT formats (8-bit vs sRGB views). The `pow 2.2` albedo decode was seen in one static-cache compute shader (47d9ef0d..., an ambient/probe pass) only. `roughness = 1 - gloss` for s&box is an assumption (decide by eye).
2. **Colour shift defaults**: the per-draw palette matrices (`cb2` rows 7-9, 11-13) are supplied by the entity; the identity assumption for plain meshes is unverified. `ColorShift_Enabled` defaults to 1 when a graph omits it.
3. **Masked permutation rule** (`enableMask` versus `isMasked` / `canOverrideMasked`) is inferred from counts; cutoffs (0.33 / 0.7 / 0.17 + MaskAdd / 0.2) are traced.
4. **`G = cb2[2].w` default 1**, `cb2[0].x` "custom parameter" default, and the meaning of `cb0[9].w` (day/night) are assumptions; their *use* is traced.
5. **Blended graphs**: not reproduced: ghost_over (129 meshes) and ghost_over_bob, emisive / emissive, about 60 rare FX graphs; q402_fog_ground has two buffer-fed terms fixed at 1; waterfall colour terms; pbr_voal exact fresnel differs between the bob and ep1 variants (formula given per variant, read the graph in use with `shader-alpha`).
6. **Terrain**: loop unrolling, memory modelling and the hull / domain dumps are trace-only (no interpreter check). The terrain `val.w` is unread in the three pixel permutations checked, but the other tags (0x46115, 0x62115, 0x42135 ...) were not compared. Only the White Orchard graph was dumped; other worlds' terrain graphs have the same struct type but were not diffed. Collision, streaming and the best-fit normal LUT are out of scope.
7. **pbr_std variants** `_pattern`, `_parallax`, `_animated`, `_cards`, `_ts`, `_no_wetness`: only their parameter lists and the deltas named in section 3.3 were looked at.
8. **TEXCOORD meanings** were traced for pbr_std (all 5 vertex permutations), the tint_mask graphs, lightshaft_mat, m_fake_light_volume, the terrain domain shader; other FX graphs have their own layout and must be read per graph with `shader-dump <graph> 21 vs`.
