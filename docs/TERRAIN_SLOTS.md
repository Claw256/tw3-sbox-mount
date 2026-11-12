# Terrain ground-slot usage per tile

Question: how many distinct ground textures does one terrain tile really use, i.e. how many of the ground inputs of `tw3_terrain.shader` does a tile need? (The shader first had 31 diffuse + 31 normal inputs, 64 textures per material; it now has 15 + 15, see "Status" below.)

**Status (checked in code 2026-10-19):** the compaction below IS implemented with a budget of 15 ground slices per tile (`TerrainTileLoader.MaxTileGrounds = 15`, `TerrainLoader.cs`; `MeshMaterials.CreateTerrain` binds `g_tGround0..14` / `g_tNrm0..14`; 2 * 15 + control + macro = 32 textures). Ids beyond the budget are remapped to the kept id whose texel count is closest (ties: the more used one), so the 33 over-budget White Orchard tiles are lossy by the numbers below. The engine's per-draw slot table has a 64-bit mask, so the earlier 64 inputs crashed it. Live check 2026-10-19: the 15-slot tiles (5,7), (6,8)-(6,11), (7,5)-(7,12) drew without a crash (docs/TESTING.md); whether the remap picks visually right textures is unchecked.

Measured by `Tw3.Tool terrain-slot-usage [world folder prefix]` (`Tw3.Tool\TerrainSlotUsage.cs`), run on the real install (verified by running code, level-0 control map of every tile).
Control word as in docs\FORMATS.md / SHADER_FORMULAS.md section 8: base = (cw & 31) - 1, overlay = ((cw >> 5) & 31) - 1; value 0 = "no texture". "Distinct ids" below count values 1..31 (id 0 texels are reported separately).
The slope index and scale index (bits 10-15) select per-world constants, not ground textures, so they do not count.

## White Orchard (levels/prolog_village, 256 tiles)

| | max | median | p95 |
|---|---|---|---|
| base ids | 25 | 1 | 16 |
| overlay ids | 25 | 2 | 18 |
| base union overlay | **27** | 2 | 21 |

- World-wide distinct ids: 30 (of 31). 7 tiles contain texels with id 0.
- Union histogram (distinct ids : tiles): 1:11 2:124 3:18 4:14 5:10 6:12 7:8 8:4 9:6 10:4 11:3 12:1 13:3 14:4 15:1 16:4 17:4 18:3 19:4 20:4 21:3 22:6 23:1 24:2 25:1 27:1.
- Tiles with union > 8 / 12 / 15 / 16: **55 / 41 / 33 / 29**.
- **Not every tile fits a budget of 15**: 33 of 256 tiles need more (up to 27, which would be 2*27 + 2 = 56 textures). So the compaction below, with a budget of 15, is not lossless on White Orchard; it was first held back for that reason and then implemented anyway as a lossy remap (see Status).
  Most tiles are tiny: 135 of 256 use 1-2 ids, 203 use <= 12.
- Texel share of the ids that a budget of 15 would drop (the 15 most-used ids of the tile are kept, ranking = base + overlay mentions), over the 33 over-budget tiles: the dropped ids cover at most 2.05 % of a tile's base texels
  (worst tile: union 27, 12 dropped ids), then 1.75 % (union 22), 1.54 % (union 20), 1.45 % (union 22); most are below 0.5 %. The largest single dropped id in any tile is 0.65 % of the tile's mentions.
  (Winter variant levels/prolog_village_winter: 31 tiles over 15, max union 26, worst dropped share 2.9 %.) So a lossy fallback would be visually small, but it is a loss, not an equivalence.

## All worlds with terrain tiles (union of base and overlay ids)

| world | tiles | max | median | p95 | world ids | > 8 | > 12 | > 15 | > 16 |
|---|---|---|---|---|---|---|---|---|---|
| levels/prolog_village | 256 | 27 | 2 | 21 | 30 | 55 | 41 | 33 | 29 |
| levels/prolog_village_winter | 256 | 26 | 2 | 21 | 30 | 47 | 37 | 31 | 26 |
| levels/novigrad | 2116 | 31 | 2 | 20 | 31 | 401 | 314 | 240 | 215 |
| levels/skellige | 1024 | 29 | 3 | 23 | 31 | 269 | 194 | 150 | 134 |
| dlc/bob/data/levels/bob | 1024 | 30 | 2 | 24 | 31 | 135 | 115 | 106 | 102 |
| levels/the_spiral | 576 | 14 | 3 | 6 | 26 | 10 | 4 | 0 | 0 |
| levels/kaer_morhen | 256 | 20 | 2 | 6 | 20 | 9 | 9 | 9 | 6 |
| levels/wyzima_castle | 81 | 17 | 1 | 1 | 17 | 1 | 1 | 1 | 1 |
| levels/island_of_mist | 16 | 28 | 6 | 28 | 29 | 4 | 2 | 2 | 2 |
| engine/reference_level/world | 100 | 1 | 1 | 1 | 1 | 0 | 0 | 0 | 0 |

Only the_spiral and the reference level fit 15 everywhere. Base-only and overlay-only numbers per world are printed by the tool.

## Per-tile compaction design (implemented with B = 15, see Status; the text below is the original design)

The median tile needs 2 ids, so compaction cuts texture bindings from 64 to far fewer for most tiles, but a *fixed* shader still has to declare K slots for every tile, and 27 would be needed for exactness on White Orchard.

1. **Tile load, `TerrainTileLoader.ReadControl` (TerrainLoader.cs)**: after `ReadU16Map`, scan the words once, build `used` = sorted distinct values of `w & 31` and `(w >> 5) & 31` with value >= 1 (id = value - 1).
   Map `id -> compact k` (0..K-1) in order of descending use. Rewrite every word: `base' = remap[base] + 1`, `overlay' = remap[overlay] + 1`, keep bits 10-15 unchanged (value 0 stays 0). Return `used` (the id list, length K) as a second `out` value, next to `resolution`.
2. **`TerrainTileLoader.Load`** passes `used` into `MeshMaterials.CreateTerrain`.
3. **`MeshMaterials.CreateTerrain` (MeshLoader.cs)**: replace the `for slot < 31` loops by `for k < K`: `p = textureParams[used[k]]` -> `g_vVal{k}` / `g_vValB{k}` (same vectors as today); `g_tGround{k}` = `Load( $"{groundArray}.slice{used[k]}" )`, `g_tNrm{k}` likewise.
   The material then binds 2K + 2 textures (control, macro) and 2K float4 pairs (+ the scalar g_flControlRes). With K <= 15: <= 32 textures, <= 30 float4 constants (the old working shader: 33 textures, 8 float4).
   Material instances need K as a **compile-time** property of the shader (a static combo, below), so the material must be created from a shader variant per K, or K is fixed to the budget and unused slots are left unbound.
4. **`tw3_terrain.shader`**: declare only `Ground0..Ground{B-1}`, `Nrm0..Nrm{B-1}`, `g_vVal0..B-1`, `g_vValB0..B-1` (B = budget) and shrink the `Ground(i)`, `Nrm(i)` and `Val(i)`/`ValB(i)` switch blocks to `case 0..B-1`. Everything in section 8 (slope weight, flatten, normal blend, scale index, slope index) stays unchanged: the shader only ever sees compact ids, the per-slot constants are looked up with the compact id. Generate the switch blocks mechanically.
   A variant with the number K as a static combo (`StaticCombo( S_SLOTS, 1..B )`) would cut texture inputs on the common 1-2 id tile, but compiles B variants; unverified whether s&box accepts that for a mount shader.
5. **Tiles over the budget** (33 of 256 on White Orchard at B = 15): options, none measured visually:
   (a) drop the least-used ids, remapping their texels to the most similar kept id (or to the tile's most used id): at most 2.05 % of base texels on White Orchard (see above), but up to 12 ids dropped on the worst tile.
   (b) raise B to 27 (2*27 + 2 = 56 textures, likely too many given the crash story; unknown limit).
   (c) split an over-budget tile into several meshes (sub-grids), each with its own material, each sub-region needing fewer ids (K per region not measured here; would need a per-quadrant run of the tool).
   (d) draw the tile in two passes with two disjoint id sets (not supported by a single material in the mount as it stands).

## What is unknown

- The crash cause is not established. The numbers say nothing about whether 64 textures, 62 float4 constants or the RGBA8888/SrgbRead(false) input format (old shader: DXT1/SrgbRead true) caused the access violation; compaction only reduces the first two.
- Ids used by only a handful of texels with tiny blend weight (the control word's top bits carry the blend/slope data) were counted as used; a threshold on weight would reduce K further but was not measured.
- This note's numbers are offline decodes; the engine run is in docs/TESTING.md.
