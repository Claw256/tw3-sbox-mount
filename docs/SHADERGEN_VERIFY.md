# Numeric gate for generated shaders (`shader-gen-verify`)

Acceptance rule (project owner): a generated shader may replace a hand-written one only after `shader-gen-verify` reports a max relative error of at most **1e-5** between the generated expression (its `.expr.json`) and the game's IR interpreter, over the same random-input regime as `TW3_DUMP_VERIFY=1` (every output component x six seeded input vectors; error = `|a - b| / ( 1e-3 + |a| )`).

Files: `Tw3.Tool\ShaderGen\GenEval.cs` (expression parser and numeric evaluator), `Tw3.Tool\ShaderGen\GenVerify.cs` (the gate, a tracer-tree exporter for tests, the commands).

## Commands (dispatch lines for `Program.cs`)

```
if ( command == "shader-gen-verify" ) return GenVerify.Run( args[1], args[2], args.Length > 3 ? args[3] : null );
if ( command == "shader-gen-verify-all" ) return GenVerify.RunAll( args[1] );
if ( command == "shader-gen-export" ) return GenVerify.Export( args[1], args[2], args[3] );
```

* `shader-gen-verify <graph path or substring> <tagHex> [expr.json]` - without a file the tracer's own tree is exported, re-parsed and compared (end-to-end self test of the gate). Prints per-output-component max relative error and `PASS`/`FAIL` (exit code 0/1).
* `shader-gen-verify-all <dir>` - every `*.expr.json` in the directory. Graph and tag come from the file's top-level `"graph"` / `"tag"` fields, else from the name `tw3_gen_<slug>_<taghex>.expr.json` (slug of the graph path with or without the `.w2mg` extension).
* `shader-gen-export <graph> <tagHex> <out.expr.json>` - the tracer's tree in this serialization (test fixture; keep it under the scratchpad, it is derived from shader disassembly).
* Environment: `TW3_GEN_MODEL_MEMORY=0` selects the tracer regime of `shader-alpha-verify` (no constant-array / local-array modelling); default is the `shader-dump` regime. `TW3_GEN_DEBUG=1` prints the failing seeds; `=2` additionally lists the smallest sub-expressions that evaluate differently from the tracer's own DAG evaluator.

ShaderAlphaProbe keeps its interpreter private, so the gate reaches `Interpret`, `Env`, `Tracer`, `ReadGraph`... by reflection (no edit of that file). Making `ShaderAlphaProbe` `static partial` would remove the reflection.

## Document format read by the gate

Nodes are exactly the spec's: `{"const": n}`, `{"ref": {"kind","name","comp"}, "children": [...]}`, `{"op": name, "children": [...]}`. The gate collects the outputs from the document as:

```
{ "graph": "...", "tag": 37, "outputs": { "SV_Target0.x": <node>, "SV_Target0.y": <node>, ... } }
```
(also accepted: the `outputs` object directly, nested `{"SV_Target0": {"x": node}}`, or an array of `{"name": "SV_Target0.x", "expr": node}`). Keys are `<output name+index>.<component>`; the name is the pixel shader's output element (`SV_Target0`...) or `out<row>`. **The spec did not fix this top level; the generator must emit one of these forms.** Every stored component must have an expression and every expression must be a stored component, otherwise FAIL.

### Refs, resolved against the interpreter's injected input vector

| kind | name accepted | comp |
|---|---|---|
| `param` | the game parameter name (also with the `g_fl_` / `g_v_` / `g_t_` prefix or non-alphanumerics replaced by `_`), or `cb4[row]` | one component `xyzw` or `rgba`; empty = x |
| `global` | `g_vFxTint` (cb2[2]), `g_vFxParams` (cb2[0]), `g_flDayNight` (cb0[9], default comp w), `g_flTime` (cb0[0].x), or `cb<N>[<row>]` | as above |
| `interp` | the input signature element (`TEXCOORD3`, `SV_Position0`, optionally `in.` prefixed) or `in<row>` | one component |
| `tex` | the texture parameter name, `t<N>` (t15 = scene depth), or a name containing `depth` (= t15) | one component; children = the sample arguments in the tracer's order (coordinates, then bias / lod / ... exactly the tracer's `tex` node children) |

A scalar node reads exactly one component; a multi-component swizzle is an error. Optional `"t":"i"|"f"` on a ref says it is read as a 32-bit integer / float (the exporter writes it; otherwise the lane type is taken from the IR).

### Sharing extension (needed)
A plain tree of the tracer's DAG explodes (transparent_reflective: 1.1e10 tree nodes, pbr_voal: 1.5e12), so `GenEval` also accepts a node with `"id": k` (defines k) and `{"use": k}` (refers to it); the definition comes first in document order. Nodes without these fields behave exactly as in the spec. A generator that emits plain trees only will hit the same blow-up on those graphs.

### Gate-only extensions (the interpreter-regime of the tracer)
The tracer sometimes keeps what it could not resolve: `{"op":"phi","ssa":n,"blocks":[...],"children":[...]}` (value of the operand the interpreter's run came through) and `{"ref":{"kind":"leaf","name":..,"ssa":n,"comp":..}}` (the interpreter's value of an opaque IR value: buffer loads, loops). They exist so the gate can verify the rest of such expressions (the printout counts them: `note: N opaque leaf refs and M phi nodes ...`). They cannot become shader code; a generator should reject a graph that needs them.

## Operator semantics (`GenEval.Apply`)

Every value is a double that holds an exact float (or int), and every float op rounds to float, like `ShaderAlphaProbe.Sem`, so the evaluator and the interpreter use the same instruction semantics (the gate therefore checks the expression's structure, naming and input mapping, not `sat`/`rsqrt` against HLSL).

Tracer names: `fadd fsub fmul fdiv frem neg pow sat abs sqrt rsqrt exp2 log2 frac floor ceil ftrunc round sin cos tan asin acos atan sinh cosh tanh max min fmad fma dot2 dot3 dot4 select`, compares `olt ogt oge ole oeq one ord uno ult ugt uge ule ueq une` and `i:eq i:ne i:slt i:sle i:sgt i:sge i:ult i:ule i:ugt i:uge`, integer ops `add sub mul sdiv udiv srem urem and or xor shl lshr ashr imax imin umax umin imad umad countbits...`, casts `uitofp sitofp fptosi fptoui f2bits bits2f zext sext trunc mov`, and `cb<N>row(index, comp)` (dynamic constant-buffer row). Semantics chosen where the spec was open:

* `sat` = clamp 0..1 with NaN -> 0; `frac` = `x - floor(x)`; `max`/`min` return the other operand when one is NaN; `select(c, a, b)` = `c != 0 ? a : b` and evaluates only the taken side.
* **`add`, `sub`, `mul` are the tracer's 32-bit integer ops** (operands truncated); the float ones are `fadd fsub fmul`. A first version guessed by operand value and was wrong (a non-integral value feeding an int op); it is removed. The generator must not write float `add` as `add`.
* Aliases accepted (not in the tracer): `div`=fdiv, `frc`=frac, `saturate`=sat, `mad`=fmad, `lt gt le ge eq` = the ordered compares (false on NaN), `ne` = `une` (true on NaN, like HLSL `!=`), `cmp` = the op named by a `"pred"` field.
* Unknown ops (`ddx`, `ddy`, `arr:NAME`, ...) throw and FAIL the file; they cannot be compared (the tracer's own DAG evaluator returns NaN for them).
* Constants: integral values below 2^31 stay exact (int constants), others are rounded to float; `"nan"`, `"inf"`, `"-inf"` strings are accepted.

## Verified results (offline, this machine)

Self test (tracer tree -> JSON -> `GenEval` vs interpreter, 6 seeds):

| graph (tag) | components | max rel err | existing figure | note |
|---|---|---|---|---|
| pbr_std (0x25) | 16 | 1.40e-7 | 1.4e-7 | no phi, no leaf |
| pbr_std_tint_mask_det (0x25) | 16 | 2.02e-7 | 2.0e-7 | 12 phi nodes |
| pbr_std_tint_mask_2det (0x25) | 16 | 1.19e-7 | 1.2e-7 | 12 phi |
| pbr_std_colorshift (0x25; the graph is `pbr_std_colorshift`, not `..._tint_mask_colorshift`) | 16 | 1.09e-7 | 1.1e-7 | 12 phi |
| transparent_reflective (0x21) | 8 | 2.14e-7 | | 31 leaves, 25 phi |
| m_fake_light_volume (0x21) | 4 | 3.5e-9 | | |
| alpha_standard (0x21) | 4 | 0 | | 2 phi |
| pbr_voal (`dlc\bob\...`, 0x21) | 4 | 5.84e-8 | | 25 leaves, 39 phi |

The same results hold with `TW3_GEN_MODEL_MEMORY=0` (pbr_voal checked in both regimes; the `shader-dump` regime alone reported 1.4e-3 on pbr_voal in the existing `TW3_DUMP_VERIFY` check, the exported-tree check passes).
Negative test: changing one constant (1.5 -> 1.5015) in the exported pbr_std tree makes `SV_Target0.x` FAIL at 1.49e-4 (exit code 1).
Not covered by these numbers: the HLSL text a generator writes from the expression (op -> HLSL mapping) and everything the interpreter cannot run (derivatives, constant arrays, loops).

**Wave 1 (150 generated colour shaders, `shader-gen-verify-all`):** 148 PASS, 2 FAIL, 5,544 comparisons, worst PASSing max rel err **5.59e-7**. The FAILs are the known gaps and stay hand-written: `keira_portal_m` (1.30e-4, tracer-vs-interpreter) and `ice_character_m` (`ddx`/`ddy` not evaluable, nothing compared). The generator's own self-check additionally gates the kept **discard conditions** (colour tag and the folded 0x4023 mask pass) against the IR interpreter's value of the same condition SSA (6 seeds; wave 1: max rel err 0).

## Re-run

```
set TW3_SCRATCH=<scratchpad>
Tw3.Tool shader-gen-verify "engine\materials\graphs\pbr_std.w2mg" 25
Tw3.Tool shader-gen-verify "engine\materials\graphs\pbr_std_tint_mask_det.w2mg" 25
Tw3.Tool shader-gen-verify "fx\shaders\alpha_standard.w2mg" 21
Tw3.Tool shader-gen-export "engine\materials\graphs\pbr_std.w2mg" 25 %TW3_SCRATCH%\fixtures\tw3_gen_engine_materials_graphs_pbr_std_25.expr.json
Tw3.Tool shader-gen-verify-all %TW3_SCRATCH%\fixtures
```
