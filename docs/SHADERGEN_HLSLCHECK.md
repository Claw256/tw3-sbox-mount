# Offline HLSL compile gate (`shader-gen-hlsl-check`)

`Tw3.Tool shader-gen-hlsl-check <dir> [--keep <outdir>]` compiles every `*.shader` in `<dir>` with the Windows SDK's `dxc.exe`
(`-T ps_6_0 -E MainPs -HV 2021`), with no s&box editor. dxc is the newest `C:\Program Files (x86)\Windows Kits\10\bin\<version>\x64\dxc.exe`; env `TW3_DXC` overrides.
Source: `Tw3.Tool\ShaderGen\HlslCheck.cs`.
Exit codes: 0 all pass; 1 any FAIL, or no `*.shader` in the directory; 2 usage error (including `--keep` without an argument), missing directory or no dxc.

## What it does
1. Extracts the `PS { ... }` block; drops `StaticCombo`, `CreateInputTexture2D`, `RenderState` and `#include` lines; turns attribute-annotated globals
   (`Texture2D g_t_X < Channel(...) ... >;`, `float g_fl_X < Default(...) >;`) into plain declarations.
2. Counts `Texture2D` / `Texture2DArray` / `TextureCube` declarations: more than 32 is a FAIL (see the limits below).
3. Prepends a generic stub prelude with signatures copied from the real s&box headers (`pixelinput.hlsl`, `material.hlsl`, `Depth.hlsl`, `descriptor_set_support.fxc`):
   - `PixelInput` with the real pixel-stage fields and types (`vPositionWithOffsetWs`, `vNormalWs`, `vTextureCoords`, `vVertexColor`, `vTangentUWs/VWs`, `flSSSCurvature`, `vLightmapUV`, `vPositionSs`, `face`).
     It is an allow-list: any other `i.<field>` read is a FAIL, `unknown PixelInput field i.X`. The tangent, curvature and `face` fields exist in the real struct only under defines; they are allowed unconditionally.
   - `Material` with all real fields and types (`float3 Transmission`, `WorldPosition`, `ScreenPosition`, `GeometricNormal`, ...) and both `Material::Init` overloads.
   - `Depth::Get/Normalize/GetNormalized/Linearize( depth, screenPosition = -1 )/GetLinear/WorldPosition/GetWorldPosition`, `ShadingModelStandard::Shade`.
   - `Tex2DS( t, s, uv )` as `t.Sample( s, ( uv ).xy )`, like the real macro. A `Texture2DArray` or `TextureCube` sampled through it still fails in dxc (2-component coordinate), as it would in s&box. `Tex3DS`, `TexCubeS`, `Tex2DLevelS` are not stubbed.
   - the globals `g_vCameraPositionWs`, `g_flTime`, `g_vInvViewportSize`.
4. Compiles once per combination of the features the body mentions (`F_ALPHA_TEST`, `F_TRANSLUCENT`, `F_ADDITIVE_BLEND`, each 0/1). `S_TRANSLUCENT` and `S_ADDITIVE_BLEND` are defined equal to their F_ define, as the
   `StaticCombo` lines declare, so there are at most 8 compiles per shader.
5. Prints one line per shader (`PASS|FAIL tex=<n> combos=<n>(<defines>) <name>` plus the first dxc error), a summary, exit code 1 on any FAIL. `--keep` writes the test `.hlsl` files to the given scratch dir. The temp dir is always removed.

## What it cannot do
It is dxc's front end with stubs, **not** s&box's compiler. It does not validate the texture/sampler attribute syntax (`Channel`, `OutputFormat`, `SrgbRead`, `Filter`, `Default4`), `CreateInputTexture2D` arguments,
or any s&box-only global beyond the three stubbed. Only the first error per shader is reported. dxc is lenient about some int/bool/float mixing that s&box's compiler may not be.
- The 32-texture limit is a **project heuristic**, not a documented engine limit: it comes from our observation that a 64-slot terrain shader with 33 textures crashed or failed (`docs\TERRAIN_SLOTS.md` mentions "33 textures").
  Textures the engine declares itself (such as `g_tDepthChain` from `Depth.hlsl`) are not counted.
- The `Depth()` render mode is not compiled, and defines such as `S_RENDER_BACKFACES` are not modelled (`F_RENDER_BACKFACES` only appears in a stripped `RenderState` line).
- The attribute-stripping regex handles single-line declarations of `float1-4`, `int`, `uint`, `bool` only.

## Results (wave2, 150 shaders, 2026-10)
`hlsl-check: 150 PASS / 0 FAIL of 150, 0 with more than 32 textures` (after the allow-list, `Transmission` type and derived-define changes; no shader used an unknown PixelInput field).

Harness gaps found and fixed in the prelude (no generator bug found): PixelInput fields need semantics (3 shaders first failed with "Semantic must be defined");
undeclared s&box globals `g_vCameraPositionWs`, `g_flTime` (91 shaders), `g_vInvViewportSize` (5). Other `g_vTw3_*`, `g_vFxParams`, `g_vFxTint`, `g_flDayNight` are declared by the shaders themselves.

Gate sanity (broken copies of a wave2 shader, all FAIL as expected): undeclared identifier, `i.vColor` (`unknown PixelInput field`), 33 declared textures, empty directory (exit 1), missing directory (exit 2), `--keep` without argument (exit 2).
