# Shader generation: worklist and registry

Owner: `Tw3.Tool\ShaderGen\RegistryGen.cs`. Commands (output goes to the first argument, else `TW3_SCRATCH`, else `%TEMP%\tw3_shadergen`; never the repo):

```
Tw3.Tool shader-gen-worklist [outDir]                      -> shader_gen_worklist.tsv   (3.7 s)
Tw3.Tool shader-gen-registry [shaderDir] [outDir] [all]    -> tw3_gen_registry.txt
```

`shader-gen-registry` without `all` writes only the variants whose `<shaderDir>\<shader>.shader` exists (a generated shader the lead accepted); with `all` it writes every variant (253 lines).

## 1. What a "material use" is (verified by running code)

One use = one entry of a mesh's material list (`W2Mesh.Materials`, mesh x material index), resolved exactly like `MeshLoader.Resolve` (first graph reached, first `enableMask`, `.w2mi` chains, depth limit 4, in-file base chunk references not followed), then the graph's flags (`isMasked`, `canOverrideMasked`, `isTwoSided`, `blendMode`) as `MeshLoader.ReadGraph` reads them.

* `alphaTest = isMasked || ( canOverrideMasked && enableMask == true )` (the mount's rule) = F_ALPHA_TEST.
* family: `RBM_AlphaBlend` = blended (F_TRANSLUCENT), `RBM_Addtive` = additive (F_TRANSLUCENT + F_ADDITIVE_BLEND), else opaque. F_RENDER_BACKFACES = `isTwoSided`.
* Scan result: 26,404 meshes parsed (92 unparsable by `W2Mesh.Parse`), 53,715 material uses, 249 with no resolvable graph (not drawn by the mount either), 0 with an unreadable graph.

## 2. Worklist numbers (run on the real install)

Tag choice per (graph, family): **colour shader** = tag 0x25 (GBuffer) for opaque graphs; tag 0x21 (forward; 0x28 / 0x29 as fallback) for blended and additive graphs and for the opaque graphs that have no GBuffer pass (ghost_under x3, pbr_skin_simple x2, keira_illusion_m_deferred, water_shader_flow, bath_water, volume). **Mask shader** = tag 0x4023, listed for every graph that has alpha-tested uses.

| Family | graphs | mesh uses | alpha-tested uses | no pixel shader at the colour tag |
|---|---:|---:|---:|---|
| opaque | 116 | 52,654 | (see pbr_std) | 0 (with the 0x21 fallback; 9 graphs / 674 uses use it) |
| blended | 58 | 540 | | 0 |
| additive | 65 | 272 | | 0 |
| **blended + additive** | **123** | **812** | | |

**Reconciliation with the older "120 blended graphs, 606 meshes"** (`shader-alpha-sweep`: meshes whose file *imports* a blended graph directly): counted that way the tool gives **120 graphs, 606 meshes exactly**. Resolving `.w2mi` chains as the mount does adds **3 graphs** that are only reached through instance chains, and counting material uses (not meshes) gives 812. Use these numbers: **123 graphs / 812 uses** for what the mount can actually draw.

pbr_std and tint_mask families (opaque graphs whose path contains the substring):

* `pbr_std`: 23 graphs, 34,727 uses, 33,996 alpha-tested. `engine\materials\graphs\pbr_std.w2mg` alone: **27,369 uses in 12,291 meshes**, all alpha-tested (that graph has `isMasked=true`; 99 graphs are isMasked + opaque, see `shader-mask-flags`), 0 two-sided.
* `tint_mask`: 15 graphs, 6,015 uses, all alpha-tested. Largest: `pbr_std_tint_mask_det` 2,363, `pbr_std_tint_mask_2det` 1,995, `pbr_spec_tint_mask_det` 974 (the remaining graphs have 233 uses or fewer, no instance count above that).
* Because every pbr_std / tint_mask use is alpha tested, the mask pass (0x4023) is needed for essentially every opaque mesh in the first wave: 106 mask rows in total, 105 with a 0x4023 pixel shader and 1 marked `NO` in the `available` column (an isMasked graph with no pixel shaders at all).
* **Wave 1** (the pbr_std / tint_mask opaque graphs plus all blended and additive graphs): **150 colour graphs, 36,524 uses** (wave column = 1 in the TSV).
* The shader name rule (section 4) produced **0 name collisions** over the 345 rows (239 colour, 106 mask).

TSV columns: `graph` (lowercase, `/` separators), `tag` (hex), `role` (colour / mask), `family`, `wave` (1 / 2), `shader` (generated name), `mesh_uses`, `meshes` (distinct), `available` (the metadata table has a pixel shader at that tag), `F_ALPHA_TEST_uses`, `F_TRANSLUCENT_uses`, `F_ADDITIVE_BLEND_uses`, `F_RENDER_BACKFACES_uses` (how many of the uses carry that feature). Rows sorted by wave, then uses descending.

## 3. Registry file

`tw3_gen_registry.txt` (generated into the output dir, shipped by the lead next to the shaders as `Assets/shaders/tw3_gen_registry.txt`). Tab separated, `#` lines are comments:

```
graphKey <TAB> flags <TAB> shader <TAB> maskShader
engine/materials/graphs/pbr_std.w2mg   A---   tw3_gen_engine_materials_graphs_pbr_std_25   tw3_gen_engine_materials_graphs_pbr_std_4023
```

* `graphKey`: the graph path lowercased, `\` replaced by `/`, with `.w2mg` (the same string as `BundleIndex.NormalizePath( path ).ToLowerInvariant()`).
* `flags`: four characters in the order A T D B (`A` F_ALPHA_TEST, `T` F_TRANSLUCENT, `D` F_ADDITIVE_BLEND, `B` F_RENDER_BACKFACES), `-` when off. One line per distinct combination the game uses (253 lines with `all`).
* `shader`: the colour shader name without `.shader` (the file is `shaders/<name>.shader`). `maskShader`: the 0x4023 shader or `-` (see open question 1).
* **What to ship:** a registry produced WITHOUT `all` (`shader-gen-registry <shaderDir> <outDir>`) from the directory of shaders that passed the gate. The `all` registry (253 lines) lists variants that have no shader and the two gate failures. The mount reads the file lazily on the first material creation (`MeshMaterials.GeneratedRegistry`) and retries every 15 s while it is missing or unreadable (one warning per process), so deploy order no longer matters; a changed DLL still needs an editor restart.

## 4. Mount-side selection (spec for the lead; not implemented here)

In `MeshMaterials` (`MeshLoader.Create`), after `traits`, `graph` and the flags are computed and before the `tw3_standard` material is created:

```csharp
// once, lazily: Dictionary<(string Graph, string Flags), (string Shader, string Mask)>, read from "shaders/tw3_gen_registry.txt" via the mount's file access
var key = ( traits.GraphPath.Replace( '\\', '/' ).ToLowerInvariant(), Flags( alphaTest, blended, additive, graph.TwoSided ) );   // "A---" etc.
if ( !Witcher3Mount.Switch( "stockshader" ) && !Witcher3Mount.Switch( "nogen" ) && registry.TryGetValue( key, out var gen ) )
	material = CreateMaterial( name, $"shaders/{gen.Shader}.shader" );   // null if the shader did not compile / load
// then the existing fallback: material ??= CreateMaterial( name, "shaders/tw3_standard.shader" ) ; ??= complex
```

* `blended` / `additive` are exactly the existing `graph.BlendMode is "RBM_AlphaBlend" or "RBM_Addtive"` and `== "RBM_Addtive"`; `Flags` builds the 4-character string as in section 3.
* Selected: `custom` stays false-like for the tw3_standard-only code paths: when a generated shader is chosen skip the whole tw3_standard knob block (g_tColor, g_tNormal defaults, cutoff, `ApplyOpacity`, GuessOpacity, solid colour). Water (`engine\materials\graphs\transparent_reflective.w2mg`, flags `-T--`) is generated and in the registry, so the hand-written water block (ripples, roughness 0.45, mud colour, shadow debug) was removed from `MeshLoader.cs` in 2026-11: water now only reaches the hand-written path if its generated shader cannot be created, and then it is plain tw3_standard. Flow water (`fx\environment\rivers\water_shader_flow.w2mg`) is excluded from the generated path on purpose and keeps its hand-written path. A graph the lead does not want to switch is simply left out of the registry.
* **Features**: set as today, by the same flags, on the generated material: `SetFeature( "F_ALPHA_TEST", 1 )` when `A`, `F_TRANSLUCENT` when `T`, `F_ADDITIVE_BLEND` when `D`, `F_RENDER_BACKFACES` when `B`. Generated shaders must declare these four features. The alpha cutoff is **not** a knob any more: the mask expression of 0x4023 (the discard conditions) is generated into the shader, which is why the cutoff table (0.33 / 0.7 / hair_simple / ghost_under) disappears.
* **Instance parameters**: extend `Traits` (the mount reads only Diffuse / Normal / DetailNormal textures today) with `Textures` ( name -> depot path, every `handle:` parameter, first/child wins like the scalars). Then for every parameter name `n` with sanitised name `s = Regex.Replace( n, "[^A-Za-z0-9]", "_" )` (so `ColorShift_ KeepGray` -> `ColorShift__KeepGray`):
  * scalar (`traits.Scalars`) -> `material.Set( "g_fl_" + s, (float)value )`;
  * vector (`traits.Vectors`) -> `material.Set( "g_v_" + s, new Vector4( X, Y, Z, W ) )`;
  * colour (`traits.Colors`) -> `material.Set( "g_v_" + s, new Vector4( R, G, B, A ) / 255f )` (raw bytes / 255, no sRGB conversion: the game's shaders decode with `pow( x, 2.2 )` themselves);
  * texture -> `material.Set( "g_t_" + s, Load( path ) )`, falling back to the generator's declared default texture (white; flat normal for `Normal`-like names) when the file does not load.
  Setting a name the shader does not declare is harmless (an input the graph does not use is simply absent), so no per-shader parameter list is needed in the registry.
* **Defaults** not set by the instance: the graph's own defaults. `ReadGraph` already collects scalar (`Defaults`) and colour (`Colors`) defaults; apply them under the same names before the instance values (omitted scalar default = 0, an open point in docs/SHADER_FORMULAS.md section 11 says "default 1"; the generator should bake the graph default into the input's `Default(...)` attribute so the mount does not have to).
* **Globals** are not set per material: `g_vFxTint` (default 1,1,1,1), `g_vFxParams` (default 0), `g_flDayNight` (default 1) keep their defaults; the lead may set them globally later.
* Unresolvable graph, graph missing from the registry, shader not compiled or `CreateMaterial` returning null: fall back to tw3_standard unchanged.

## 5. Open questions

1. **Mask pass as a second shader or folded in.** **Decided in wave 1: folded in.** A s&box material can only use one shader, the mask-flag evidence (`shader-mask-flags`: every graph with a 0x23 depth pixel shader also has one at 0x4023; non-masked uses get the empty depth shader) says the 0x4023 discard is exactly the material alpha test of the uses the mount flags `alphaTest`, and the mount sets `F_ALPHA_TEST` by that same rule. The generator traces the graph's 0x4023 record and emits its material discards into the colour shader under `#if ( F_ALPHA_TEST )` (`docs/SHADERGEN.md` section 4); the `maskShader` column now documents the source pair only - the mount must not load it. The cutoff table is gone: the cutoff is inside the traced discard (pbr_std 0.33, tint_mask / colorshift 0.7, hair_simple `sat( Diffuse.a + MaskAdd ) < 0.17`, ghost_under 0.2).
2. Every pbr_std use is alpha tested, so F_ALPHA_TEST=1 is the common path, not the exception; the generated 0x25 shader with F_ALPHA_TEST off is practically unused (it only occurs in other families).
3. Forward-lit opaque graphs (ghost_under, pbr_skin_simple, ... 674 uses) get a tag 0x21 shader as colour shader; whether the 0x21 expression is the right one for an opaque material (it carries fog / soft-depth terms) is untested.
4. 92 meshes do not parse in `W2Mesh.Parse` and are absent from all counts (the mount cannot draw them either).
5. 249 material uses have no resolvable graph (chains deeper than 4, in-file base references); same as the mount.
