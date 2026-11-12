# Shader generator wiring notes

Edits: `ShaderAlphaProbe` made `static partial`; seven `shader-gen*` dispatch lines in `Program.cs`; `GenEval.cs` accepts the generator's schema (`defs` list, `{"ref":{"kind":"def"}}`, `{"ref":{"kind":"opaque","ssa","idx"}}`, top-level `targets`; `discards`/`features`/`unmapped`/`approximations` are ignored as outputs). `id`/`use`, `phi`, `leaf` still work. An `opaque` ref is evaluated exactly like the gate-only `leaf` (interpreter value of IR value `ssa`, component `idx`), so it is counted in the existing "opaque leaf refs" note.
Use the `.w2mg` path with `shader-gen-verify` (a bare substring such as `pbr_std` picks another graph).

Results: pbr_std 0x25 generator -> gate PASS, max rel err 1.40e-7. Sweep + verify-all: 121 files (120 sweep graphs + pbr_std), 119 PASS, 2 FAIL:
`ice_character_m` (`ddx` is not evaluable, the gate cannot compare it) and `keira_portal_m` (1.30e-4; the tracer's own exported tree fails the same way, so it is a tracer-vs-interpreter difference, not the schema).
A PASS with opaque/phi nodes does not test those subtrees (their values come from the interpreter); 69 of the sweep files contain them.

Re-run (`set TW3_SCRATCH=<scratch>`):
    Tw3.Tool shader-gen "engine\materials\graphs\pbr_std" 25
    Tw3.Tool shader-gen-verify "engine\materials\graphs\pbr_std.w2mg" 25 %TW3_SCRATCH%\shadergen\tw3_gen_engine_materials_graphs_pbr_std_25.expr.json
    Tw3.Tool shader-gen-sweep
    Tw3.Tool shader-gen-verify-all %TW3_SCRATCH%\shadergen
    Tw3.Tool shader-gen-worklist

## Mount wiring: registry selection and input binding (`MeshLoader.cs`, 2026-10-19)

`MeshMaterials.Create` selects a generated shader per material use and binds every declared input of it. The registry artifact (`docs\SHADERGEN_REGISTRY.md`, `Tw3.Tool shader-gen-registry`)
is consumed as-is; the mount does not parse `.shader` files. The whole tw3_standard knob block (cutoff table, `ApplyOpacity`, detail normal, variance, solid colours; the water block was removed in 2026-11) is skipped for a
material on a generated shader; those expressions are baked into the generated shader instead.

**Selection.** On first use the registry is read from `shaders/tw3_gen_registry.txt` in the engine's mounted content (`Assets/shaders` of the open project or of the mount), falling back to
the copy the csproj deploys beside the mount's DLL (`sbox\mount\witcher3\Assets\shaders\tw3_gen_registry.txt`). A missing or unreadable file leaves the map empty: every material stays on
`shaders/tw3_standard.shader` (then `shaders/complex.shader`) exactly as before, with one console warning. The lookup key is `( BundleIndex.NormalizePath( graphPath ).ToLowerInvariant(), flags )`
with the registry's four flag characters `A` F_ALPHA_TEST (`graph.Masked || ( canOverrideMasked && enableMask )`), `T` F_TRANSLUCENT (`blendMode` RBM_AlphaBlend or RBM_Addtive),
`D` F_ADDITIVE_BLEND (RBM_Addtive), `B` F_RENDER_BACKFACES (`isTwoSided`); the `maskShader` column is not read (the mask expression is folded into the colour shader behind F_ALPHA_TEST).
The debug switches `stockshader` and `nogen` disable the selection (the `notex` / `nodiffuse` / `nonormal` family applies to the tw3_standard path only). The material is created with
`CreateMaterial( name, $"shaders/{shader}.shader" )`; a registry miss, a shader that did not compile or a null material falls through to tw3_standard unchanged. The same four flags are set
as `SetFeature` on the generated material (F_ALPHA_TEST, F_TRANSLUCENT, F_ADDITIVE_BLEND, F_RENDER_BACKFACES).

**Input binding** (`BindGeneratedInputs`). Declared input names are `g_fl_` / `g_v_` / `g_t_` + the parameter name sanitised by `Regex.Replace( name, "[^A-Za-z0-9]", "_" )`, the generator's
rule (`GenSanitize`). Globals (`g_vFxTint`, `g_vFxParams`, `g_flDayNight`, `g_vTw3_*`) are not set per material and keep their shader defaults. Bind order, later wins:

1. **Graph parameter defaults** (`GraphFlags.Inputs`, every `CMaterialParameterScalar` / `Vector` / `Color` / `Texture` of the graph): scalar -> `g_fl_`, vector and colour -> `g_v_`,
   texture -> `g_t_`. Values are exactly what the generator bakes into the shader's `Default(...)`: **an omitted scalar is 1.0, not 0** (`docs\SHADER_FORMULAS.md` section 11), a vector
   with no written value is (0,0,0,0), a colour is raw bytes / 255 (no sRGB conversion; the game's shaders decode with `pow( x, 2.2 )` themselves).
2. **Instance values** (`Traits`: Scalars -> `g_fl_`, Vectors and Colors -> `g_v_`, Textures -> `g_t_`; a child's value wins over its base material's in `.w2mi` chains). Textures that do
   not load fall back to the generator's declared default texture: grey, or a flat normal map for names containing `normal`.
3. **`g_t_Diffuse` and `g_t_Normal`** (the two texture inputs every generated shader declares) are always bound this way, even when the chain has no such parameter, so no declared
   texture input is left unbound (an unbound one draws the engine's error checkerboard).

`Traits.Textures` holds every `handle:` parameter of the chain (name -> depot path). Setting a name a shader does not declare is harmless, so no per-shader parameter list is needed
(`cb4_row<N>` inputs of a shader take their baked defaults). `Tw3Probe`'s `tw3_shaderdemo` binds its two textures under both families (`g_tColor`/`g_tNormal` and `g_t_Diffuse`/`g_t_Normal`)
so the generated-vs-hand-written comparison renders whatever shader is passed.
