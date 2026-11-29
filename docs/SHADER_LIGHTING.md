# How the game lights what the colour shaders output (agent B, phase P1)

Source: the compute and pixel shaders of `staticshaderDx12_0.cache` (940 entries: 339 VS, 334 PS, 222 CS, 24 LIB, 19 GS), disassembled with `dxc -dumpbin` and read / executed with `Tw3.Tool light-ir` and `light-ref-verify` (`LightingIr.cs`, `LightingReference.cs`, `LightingVerify.cs`).
No shader bytes or disassembly are reproduced here. Confidence tags: **[run]** = the formula is implemented in `LightingReference.cs` and agrees with the game's shader executed in the interpreter (120 random vectors, max relative error 1.2e-6 diffuse, 1.6e-6 specular); **[read]** = read from the IR by hand, not executed; **[assumed]** = inference.
Notation: `sat`, `pow` as in HLSL; `exp2` is DXIL's `Exp` (base 2; `Exp( Log( x ) * y )` is `x^y`); register names `cbN[row].c` are the shader's constant-buffer positions (no field names survive).

## 1. Where the lighting lives

* There is **no full-screen pixel-shader lighting pass for the main view.** Opaque lighting is a **tiled compute shader** (16 x 16 pixel tiles, group-shared tile light lists with 256 entries, `TileMinZ/TileMaxZ` from the depth buffer) that reads the G-buffer and writes linear HDR colour to a UAV. Static-cache keys of the family: `6650410c`, `3b699a43`, `b4db1b28`, `21656ed7` and siblings (permutations: with / without env probes, SSS, ...). Reference shader for everything below: **6650410c** **[run]**.
* Other compute shaders in the same cache (ray-hit shading `47d9ef0d` / `d680f994` / `c9961b92` with DDGI probe grids and `ShadingParams`, hybrid-RT reflection / GI) are the next-gen ray-traced path; they reuse the same constants but are not the raster lighting. **[read]**
* 2255 / 2277-instruction pixel shaders with `SV_Position, TEXCOORD, NORMAL, TANGENT, BINORMAL` inputs and 2 targets are forward-lit materials (the same light loop in a PS) **[read: structure only]**.
* Post: the colour-grade pass (`5a48a29c`, section 7) was found; the HDR tone-mapping curve pass was **not** located (section 9).

## 2. G-buffer layout (tiled lighting CS inputs) **[run for the fields used by the sun path]**

| Texture | Content |
|---|---|
| `t0` | depth (linearised with `cb12[21]`, `cb12[22]` as in SHADER_FORMULAS 0); sky if `d * cb12[22].x + cb12[22].y >= 1` |
| `t1` = RT0 | `rgb` albedo, **gamma encoded** (decoded `pow( x, 2.2 )`); `a` = translucency (>0 enables the back-light term) |
| `t2` = RT1 | `xyz` normal: `n = normalize( xyz - 0.5 )` (the best-fit scale in the stored vector is removed by the normalisation); **`a` = N.a = ROUGHNESS** |
| `t4` = RT2 | `rgb` specular colour F0, gamma encoded (`F0 = pow( x, 2.2 )`); `a * 255 + 0.5` = flag byte: bits 0-2 = shading class (1 = the "special" class that uses cb0 rows 6/7), bit 3 (8), bits 4-5 (16, 32), bit 6 (64) refine it |
| `t3` | integer flags, `.y`: bit 64 and bit 2 select two more material classes |
| `t16` | screen-space masks: `.y` = **sun shadow multiplier**, `.x` = ambient occlusion (SSAO), `.z`, `.w` further occlusion terms |
| `t43` | 2-D split-sum environment-BRDF LUT, sampled at `( roughness, N.V )` -> `( scale, bias )` for `E = F0 * scale + bias` |
| `t6 / t7 / t8`, `t9`, `t10`, `t42`, `t11` | probe atlases / env cube array / shadow atlases / normal-smoothing texture (not decoded in detail, section 5) |

**Roughness, not gloss (important correction):** the shader uses `RT1.a` as the roughness itself: Oren-Nayar sigma = `r^2`, GGX alpha = `r^2`, LUT x-axis = `r`, Fresnel damping `1 - r`. It agrees with SHADER_FORMULAS 2, where F0 is `RSpecBase + RSpecScale * ( 1 - N.a )` (rougher = less specular). `docs/SHADERGEN.md` currently emits `m.Roughness = 1 - gloss`; **that is inverted for this reading: use `m.Roughness = RT1.w`** **[run]** (the formula is what the real shader executes for the sun; which texture channel the generated graphs call `gloss` is the same `N.a`).
RT3 (motion vectors) is not read by lighting. The dark-albedo lift below is applied to the decoded albedo before every use.

## 3. Sun (directional light) **[run]**

Inputs: `n` (above), `L` = unit vector to the sun (`cb13[0].xyz`), `V` = unit vector to the camera, `r = RT1.a`, `s = r^2`, `A` = lifted linear albedo, `F0`, `mdl = int( cb0[0].x )`, `NL = n.L` (raw), `nl = sat( NL )`, `NV = n.V`.

1. **Albedo lift.** `A0 = pow( RT0.rgb, 2.2 )`, `lum = dot( A0, ( 0.2126, 0.7152, 0.0722 ) )`. `T = sRGBtoLinear( cb12[225].z )`. If `lum <= 0`: `A = 0`; if `lum >= T` (or `T <= 0`): `A = A0`; otherwise `t = lum / T`, `u = t^( 1 / ( max( cb12[225].y, 0 ) + 1 ) )`, `sm = smoothstep( t )`, `A = A0 * min( ( ( 1 - sm ) * ( u - t ) + t ) * T / lum, 1 / max( A0 ) )`. Dark albedos are brightened so that nothing is pitch black.
2. **Gate.** Nothing from the sun if `wrapB + translucency + nl <= 0`, with `wrapA, wrapB = ( cb13[2].x, cb13[2].y )` only when `( flags & 71 ) == 65`, else `( 1, 0 )`.
3. **Diffuse by `mdl`** (`mdl` is the per-pass diffuse model in `cb0[0].x`):
   * `0`: scalar `sat( nl * wrapA + wrapB )`.
   * `2`: `A * sat( L.V + 0.5 ) * |NL|^cb12[37].y` (view-dependent, foliage-like).
   * otherwise (1, 3): **improved Oren-Nayar with inter-reflection** (Fujii form). With `cosd = L.V - NL * NV`, `term = cosd > 0 ? cosd / max( NL, NV ) : cosd`, `A1 = 1 / ( 1 + 0.2877934 s )`, `single = ( 1 + s * term ) * A1 / pi`, `P( x ) = ( ( 0.071443 x - 0.33218145 ) x + 0.49188188 ) x + 0.05710853`, `ErV = ( 1 + ( 1 - NV ) s P( 1 - NV ) ) / ( 1 + 0.2877934 s )`, `ErL` likewise with `NL`, `avg = A1 * ( 1 + 0.07248825 s )`, `pref = max( 1e-7, 1 - ErV ) * max( 1e-7, 1 - ErL ) / pi`, per channel `fms = A^2 * avg / ( 1 - ( 1 - avg ) A )`, `diffuse = nl * ( pref * fms / max( 1e-7, 1 - avg ) + single * A )`. (This replaces Lambert; at `s = 0` it is `A / pi * nl`.)
4. **Specular takes its share away:** `diffuse *= ( 1 - Fd )` per channel. If `cb12[221].x > 0`: `E = F0 * lut.x + lut.y`, `Favg = F0 + ( 1 - F0 ) / 21`, `Fd = min( E / max( 1 - ( 1 - E ) * Favg, 0.001 ), 1 )`; else Schlick-like `Fd = F0 + max( 0, 1 - F0 ) * x^5 * cb13[66].x / ( cb13[66].z + 1 - cb13[66].z * ( 1 - r ) )`, `x = sat( 1 - |H.V| )`, `H = normalize( L + V )`. For `mdl` 0 and 2 the result is also divided by pi.
5. **Translucency / back-light** when `transl > 0` (`transl = RT0.a`, zeroed for one class when `cb0[1].w != 0`): two modes by `cb12[37].z`:
   * non-zero: `diffuse += tint * transl / pi * |NL|^cb12[36].z * ( 2^( -1.442695 ( L.V + cb12[36].x ) ) + 2^( -4.328085 ( L.V + cb12[36].y ) ) )` with `tint = sat( ( A - lum ) * cb12[36].w + lum )` (1 for `mdl 0`; `lum` here uses 0.2125, 0.7154, 0.0721). Note the exponentials are `e^-x` (the constants are `1/ln 2`-scaled for exp2).
   * zero: wrap/back lighting: `w1 = ( NL + 1 ) / 2`, `w2 = ( L.( -V ) + 1 ) / 2`, `w3 = n.( -V ) + 1`, `bl = ( w2^4 - w1 ) * cb12[36].x + w1`, `al = mdl == 0 ? 1 : A`, `mix = diffuse + ( al * ( 1 - F0 ) * cb12[36].z - diffuse ) * cb12[36].y * transl`, `diffuse = mix + al * transl * 0.5 * cb12[36].w * w3 * bl`.
6. **Specular, GGX**, only when `NL > 0`: `a4 = r^4`, `D = a4 / ( pi' * ( nh^2 ( a4 - 1 ) + 1 )^2 )` with **`pi' = 3.14152`** (the game's constant), `nh = sat( n.H )`.
   * Visibility: if `cb12[221].z > 0` Hammon's approximation `0.5 / ( 2 NL nv' + s ( NL + nv' - 2 NL nv' ) )` with `nv' = sat( NV )`; else the exact Smith-joint `0.5 / ( NL sqrt( NV^2 ( 1 - a4 ) + a4 ) + |NV| sqrt( NL^2 ( 1 - a4 ) + a4 ) + 0.0001 )`.
   * Fresnel: `F = F0 + max( 0, F90 - F0 ) * ( 1 - |H.V| )^5 * cb13[66].x / ( cb13[66].z + 1 - cb13[66].z ( 1 - r ) )`. `F90` = `cb0[4].x` for class 509-bit-3 materials, else `cb0[4].y` for the 48-bit class, else a distance blend `lerp( max( floor, F0 ), max( cb0[3].w, F0 ), sat( ( dist - cb0[3].x ) / ( cb0[3].y - cb0[3].x ) ) )` with `floor = cb0[3].z` (or `cb0[4].z` for the `t3.y` bit-64 class). The **minimum F0 floor** and F90 are therefore per-frame constants (`cb0[3..4]`, CPU-set, unknown here).
   * `spec = D * V * F * NL`; if `cb12[221].y > 0` it is multiplied by `Fm / max( E, 1e-4 )` (multi-scatter compensation; the LUT coordinate used is `dot( n, ( V, V, V ) )` with `V` the visibility value: a game quirk).
7. **Rim light** (when `int( cb0[1].x ) != 0`, or the `t3.y` bit-64 class and `cb0[1].y == 1`): `tint_c = sat( ( 1 - ( 1.001 - lum - ( A_c - lum ) * rimK )^cb12[223].x ) * cb12[223].y )`, `spec += sat( n.L ) * ( 1 - sat( n.V ) )^5 * rimP * tint`. `( rimP, rimK )` come from cb0[6], cb0[7], cb12[224] by material class.
8. **Light colour and shadow:** `lc = lerp( cb13[1].rgb, lerp( cb13[62].rgb, cb13[61].rgb, sat( cb12[219].z * worldZ + cb12[219].w ) ), sat( cb12[219].x * planarDist + cb12[219].y ) ) * t16.y`. So the sun colour fades between three colours with distance from the camera (planar) and with height; `cb13[1]` is the near colour. The sun adds `lc * diffuse` and `lc * spec`.

## 4. Local lights, SSS, special classes **[read]**
A loop over the tile's light list (`cb13[68 + 10 i]`: bounding sphere / cone data, `cb13[71 + 10 i]` type flag at `.w`, ten float4 rows per light in a 256-entry array), point lights pick a cube face by the dominant axis of the light-to-pixel vector and compare against a shadow atlas with hardware comparison sampling (`SampleCmpLevelZero`, 2 comparisons in the larger variants), spot lights use a similar single face. They use the same Oren-Nayar / GGX functions as the sun. Not reproduced numerically.

## 5. Ambient / probes **[read]**
* Ambient diffuse and specular come from a **probe blend**: up to 7 probe volumes (env probes in `t7` / `t6` / `t8` octahedral-style atlas arrays; one-face-per-sixth packing), each weighted, weights summed and divided out. Diffuse irradiance is sampled with the surface normal, specular from a mip chosen by roughness (`lod` argument), both from textures the game bakes or captures at runtime (not in the install as data).
* Ambient colour is scaled by the sun-lit amount: `lerp( cb13[64].y, cb13[64].x, litAmount )` for diffuse and `lerp( cb13[64].w, cb13[64].z, litAmount )` for specular, with `litAmount = min( sunDiffuseFactor, t16.y )` (so ambient is tinted differently in shadow).
* Ambient diffuse = `( 1 - Fa ) * probeDiffuse * A` (or the Oren-Nayar albedo form when `cb0[9].y > 0`), ambient specular = `probeSpec * Fresnel-with-roughness( F0, N.V )`, `Fa = ( 1 - F0 ) * ( 1 - |N.V| )^5 * min( flag, cb13[66].y ) / ( cb13[66].w + 1 - cb13[66].w ( 1 - r ) )`.
* **AO:** `ao = ( cb12[69].z - 1 ) * transl + 1`-blended `sat( cb12[187].x * t16.x + cb12[188].x )`; ambient diffuse and specular are multiplied by powers of it (`cb12[288].x / .y`), direct light diffuse / specular by `( ao * cb12[69].x + cb12[69].y )^( cb12[288].z / .w )` times `cb12[184].z / .w`.

## 6. Final composition of the lighting CS **[read]**
`out = max( 0, ambSpec + directSpec ) + max( 0, ambDiffuse ) + max( 0, directDiffuse )`, with `0.72` multiplying `directDiffuse` for diffuse model 0 and `ambDiffuse` when `cb0[9].x == 0`. Output is **linear HDR**; sky pixels (depth test fails) take a sky-texture sample times `cb12[...]` constants. A second UAV write with `cb0[10..11]` blends two colours by `t16.z` for one class (class 3 + flag bit 8). No tone mapping and no fog in this shader.

## 7. Colour grade / display pass (`5a48a29c`) **[read]**
Per pixel from the HDR scene colour `c`: `c = |c|^cb3[8].x`; `c = max( 0, c * cb3[14].x + cb3[14].y )^cb3[14].z`; luminance masks `sat( ( lum - cb3[10].x ) * cb3[10].y )` and `sat( ( lum - cb3[10].z ) * cb3[10].w )` select between three colour-balance vectors (`cb3[11..13]`, blended shadows -> mids -> highlights); saturation via a `lerp` from the 2.2-decoded luminance; the result is multiplied, `^( 1 / 2.2 )`, and scaled/offset by `cb3[9]` and `cb3[15]`. All of `cb3[8..15]` is CPU-set from the world's colour-grading environment (`m_toneMapping` etc., see S4_WORLD) and not knowable from the shader.

## 8. What an s&box material can express

| Game quantity | s&box input | Verdict |
|---|---|---|
| `A = pow( RT0.rgb, 2.2 )` (+ dark-albedo lift) | `m.Albedo` | **Yes.** The lift (section 3.1, needs `cb12[225]`, unknown at runtime; try `T = 0.1`-ish by eye) is optional. |
| normal | `m.Normal` | Yes. |
| `RT1.w` (roughness) | `m.Roughness = RT1.w` | **Yes, directly** by convention (the shader's GGX alpha is `r^2`; that s&box also squares `Roughness` was not checked here). Current `1 - gloss` mapping is inverted. |
| F0 = `pow( RT2.rgb, 2.2 )` (typically 0.003-0.02 for `SpecularColor` 35/255, `RSpecScale` 1) | `m.Metalness` + metallic `m.Albedo` | **Approximated (`tw3gen-v4`).** s&box has no independent dielectric F0, so `ShaderTextWriter` now derives `m.Metalness` and metallic `m.Albedo` directly from `SV_Target2` F0 (preserving metals and coloured speculars while keeping dielectrics near s&box's 0.04 F0). |
| Translucency `RT0.a` | `m.Transmission` | **Wired (`tw3gen-v4`).** `SV_Target0.w` is emitted to `m.Transmission` (approximate vs. the game's view-dependent back-light term, section 3.5). |
| Oren-Nayar diffuse | none (Lambert) | **No**: only via a custom shader. Visible difference at grazing angles of rough surfaces. |
| AO | `m.AmbientOcclusion` | The game's AO also darkens **direct** light (powers of `t16.x`), s&box only ambient. |
| shadows, ambient probes, local lights, fog, tone map | scene / camera | Not material properties: the s&box scene lighting (`DirectionalLight` / env probe / post-processing) must be set from the world environment (`m_sunAndMoonParams`, `m_toneMapping`, sky/ambient probes) by the mount. |
| emissive (`pbr_plus_emissive`) | `m.Emission` | The raster lighting CS has no emissive input; emissive graphs presumably write elsewhere **[assumed]**. |

**Current `tw3gen-v4` mapping (implemented in `ShaderTextWriter`):** `Albedo = pow( RT0, 2.2 )` (blended with metallic F0 when conductive), `Normal` with real `SV_IsFrontFace` (`i.face` under `S_RENDER_BACKFACES`), `Roughness = RT1.w`, `SV_Target2` F0 -> `m.Metalness` + metallic `m.Albedo`, and `SV_Target0.w` -> `m.Transmission`. Forward/translucent graphs with unresolved lighting loops use `alphaFallback`. A custom forward lighting model reproducing sections 3.1-3.8 (`LightingReference.cs` as oracle) remains the only route to exact Oren-Nayar and dielectric F0 < 0.04.

## 9. Not done / open
* Tone-mapping curve: not located in the static cache (only the colour-grade pass above and a DOF-style shader were identified); it may be in `shaderdx12_0.cache` under non-material entries or in the PSO cache.
* Local light loop, probe sampling and ambient formulas are read but not run against a reference.
* Runtime values of `cb0[3..9]`, `cb12[36/37/69/184/219/221/223-225/288]`, `cb13[1/2/61/62/64/66]` are set by the engine from the world's environment; the shader cannot show them. A frame capture (RenderDoc) or the env-parameter decode (`m_sunAndMoonParams`, `m_toneMapping`, `m_sky`) is needed.
* `LightingIr.cs` interpreter validated only through the agreement above (and against its own use on the sun path); loops with many unseen branches (probe blend) not exercised.
