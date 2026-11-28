# World visuals: foliage, SpeedTree, environments, sky and water (S4)

The remaining visual systems of the world import (phase 6): `.flyr` foliage cells, `.srt` SpeedTree trees,
`.vbrush` vegetation brushes, `.env` environment/sky definitions and the water surfaces. Everything here is
backed by a sweep over every file of that type in the bundles (`Tw3.Tool foliage-sweep / srt-sweep / env-sweep / water-sweep`);
numbers are reproducible by re-running those. **Verified** below means the probe checked it on every file;
**assumed** means it is a reading of the data the probes cannot decide.

## Foliage cells (.flyr) — `Formats/W2Layer.cs` (`W2FoliageCell`), `Tw3.Tool foliage-sweep`
A CR2W `CFoliageResource`, one 64 m cell named after its minimum corner (`foliage_{x}_{y}.flyr`). Properties:
`bbox`, `gridbbox` (the cell rectangle), `version` (3 in all 16,616). The chunk trailer is two sections of the same
shape — trees first, then grass — each: compressed int T (types), T x { `i32` import reference (negative n = import n,
a `.srt`), compressed int count, count x 24 bytes (`x, y, z, scale, cos yaw, sin yaw` as floats) }.

Verified on all 16,616 files (0 failures): 21,054,060 instances (2,032,555 tree, 19,021,505 grass), every referenced
`.srt` exists (476 distinct, 194,738 type records), every instance lies inside its cell rectangle, cos^2+sin^2 = 1 to
3.6e-7, scale 0..12.6, z -77..938.5. Per world: novigrad 13.47M, skellige 3.80M, bob 1.15M, kaer_morhen 1.05M,
**prolog_village 836 cells / 769,833 instances**, prolog_village_winter 307,816, the_spiral 186,865, island_of_mist
139,120, reference_level 165,695, wyzima_castle 5,926.

Quirks: `bbox` bounds the tree section only (4 tree instances outside, 1,420,190 grass instances outside); 200 cells
have a file name that disagrees with `gridbbox` (unexplained). Yaw sign is **assumed** (same positive direction as an
EngineTransform Z rotation); an instance is placed at (x, y, z) with uniform `scale` and rotation `atan2( sin, cos )`
about world Z.

## SpeedTree resources (.srt) — `Formats/W2Vegetation.cs` (`SrtTree`), `Tw3.Tool foliage srt-sweep`
A CR2W file with exactly one `CSRTBaseTree` chunk and **no imports**. The chunk has no properties in 528 of 546 files;
the other 18 (environment\vegetation\debris\rocks\...) carry `isGrassDebris : Bool`. Everything else is the chunk
trailer: `u32 blobSize`, then the SpeedTree RT blob:

```
0x00 char[20] signature, nul padded   "SRT 07.0.0" (545 files), "SRT 06.0.0" (1: dlc\bob\...\orange_tree_fruits.srt)
0x14 float3 bounds min                 \
0x20 float3 bounds max                  > read as the tree's bounding box (assumed; values are finite, min <= max in all 546)
0x2C u32   = 1                         meaning unknown (1 in all 546)
0x30 ...   SpeedTree RT data           NOT decoded
```

Verified on all 546 (0 failures): blobSize equals the bytes after the u32 in every file, the signature and the bounds
invariants hold everywhere, blob sizes 5,116..5,013,356 bytes. The bounds read is **assumed** (their values look like
tree extents: largest 108 x 99 x 69 m). The rest of the blob (strings, billboards, render states with texture names and vertex
declarations, LODs, draw calls, vertices, indices) is decoded by `Formats/SrtGeometry.cs`: 546 of 546 files parse to the last
byte (`Tw3.Tool srt-sweep`); layout and checks in [SPEEDTREE.md](SPEEDTREE.md).

## Vegetation brushes (.vbrush) — `Formats/W2World.cs` (`W2VegetationBrush`), `Tw3.Tool foliage-sweep`
A CR2W `CVegetationBrush`: a list of `CVegetationBrushEntry` chunks (resource handle to a `.srt`, `size`, `sizeVar`,
`radiusScale`). Verified on all 148 (0 failures): 892 entries over 288 distinct `.srt`, all present; size 0..3,
sizeVar 0..2, radiusScale 0..140. The world's `CClipMap.grassBrushes` picks one brush per terrain texture slot
(seen on 6 of 31 slots in White Orchard), so brushes drive grass placement on painted ground.

## Environments and sky (.env) — `Formats/W2Env.cs` (`W2Environment`), `Tw3.Tool env env-sweep / env-dump`
A CR2W `CEnvironmentDefinition` whose one property `envParams` (CAreaEnvironmentParams) is a tree of named parameter
groups. Flattened names look like `envParams.m_sky.skyColor`. Verified on all 752 (0 failures): 250,439 parameters —
229,271 `SSimpleCurve` day-cycle curves, 19,160 bools, 871 numbers, 1,137 texture handles (all `CBitmapTexture`, all
present in the bundles). Groups (parameter counts): m_colorGroups 35,583, m_globalLight 30,633, m_speedTree 21,335,
m_globalFog 20,019, m_flareColorGroups 17,405, m_cameraLightsSetup 15,836, m_finalColorBalance 15,418,
m_sunAndMoonParams 13,800, m_toneMapping 12,649, **m_sky 10,727**, m_colorModTransparency 9,522, m_ssaoNV 7,880,
**m_water 7,694**, m_bloomNew 5,959, m_depthOfField 5,593, m_shadows 4,851, ... (31 groups in total).

A curve point (`SCurveDataEntry`) has 2-5 fields: `time` (Float), `controlPoint` (Vector X,Y,Z,W), `value` (Float) and
`curveTypeL`/`curveTypeR` (Uint16). Colour curves (SCT_Color, SCT_ColorScaled) carry their colour in `controlPoint`
and omit `value`; 23,640 points omit `controlPoint`; the curve type tag is absent in 146,990 of 229,271 curves
(the rest: SCT_ColorScaled 71,078, SCT_Color 10,982, SCT_Vector 221). Times run 0.02..0.98 and are monotonic in
every curve (**assumed** to be the fraction of the game day; the
curveType interpolation codes are not established). The name table of `.env` files truncates the SCurveDataEntry field
names to "me", "ntrolPoint", "lue", "rveTypeL", "rveTypeR", so the decoder matches them by suffix.

Sky in particular comes from two places: the world's `SWorldEnvironmentParameters` in the `.w2w`
(see `Formats/W2World.cs`: sun/moon/skybox mesh and material references — present in all 10 worlds — plus
`CGlobalLightingTrajectory` with `sunHeight`/`moonHeight`/`skyDayAmount` curves and `sunCurveShiftFactor`;
seen in prolog_village.w2w, not swept) and the env's `m_sky` curves: `skyColor`, `skyColorHorizon`,
`sunColorSky(+Brightness)`, `sunColorHorizon`, `sunBackHorizonColor`, `moonColorSky`, `moonColorHorizon`,
`moonBackHorizonColor`, `globalSkyBrightness`, `horizonVerticalAttenuation`, `sunAreaSkySize`, `moonAreaSkySize`,
`sunInfluence`, `moonInfluence`. A sky renderer would evaluate these at time-of-day t and feed the skybox material.

## Water — `Formats/W2Water.cs`, `Tw3.Tool water water-sweep`
Two mechanisms, both swept:

1. **Standing water** is a per-terrain-tile number in the `.w2w` `CClipMap.minWaterHeight` array (one float per tile,
   index = row * numTilesPerEdge + col, the tile list order). Tiles with a non-zero value: prolog_village 87/256
   (all exactly -37.00 = the world's lowestElevation), prolog_winter 16, novigrad 270/2116 (values -91.86..-0.02,
   17 distinct), skellige 29/1024, bob 50/1024, the_spiral 11, kaer_morhen 1, island_of_mist 1, and none in
   wyzima_castle and the reference level. **The meaning is not established:** White Orchard's river surface is near
   z = +2 while every value is -37.00, so this is probably a minimum/depth hint rather than the surface height.
   `disableWaterShaders` (SWorldEnvironmentParameters) is false in 9 worlds and true in wyzima_castle.
2. **Flowing and falling water are ordinary `.w2mesh`** surfaces placed like any other mesh, distinguished by their
   material graph (each material resolved through CMaterialInstance `baseMaterial` chains to a `.w2mg`):
   still water `engine\materials\graphs\transparent_reflective.w2mg` (42 meshes), rivers the
   `m_river_vertex_offset` family (`fx\environment\rivers\m_river_vertex_offset.w2mg` 13, `..._bob.w2mg` 20,
   `dlc\bob\...\m_river_vertex_offset.w2mg` 34, `water_shader_flow.w2mg` 3; 69 meshes), waterfalls
   `m_waterfall_mesh.w2mg` 12, `waterfall_strips.w2mg` 10, `m_waterfall_mesh_2.w2mg` 1 (23 meshes).
   Of 26,496 .w2mesh, 26,404 parse (the same 92 without geometry as the mesh sweep) and 264 are water-ish by graph
   or name. **White Orchard's surface is `environment\water\rivers\prolog_river.w2mesh`** (its `local_water_flow.w2l`
   places exactly that one mesh). The `water.w2l` layers are physical-material areas (CStandPhysicalMaterialAreaComponent),
   not surfaces. Colour and fog of water come from the env's `m_water` curves (`waterColor`, `waterFlowIntensity`,
   `underwaterBrightness`, `underWaterFogIntensity`, `underWaterColor`). The global ocean textures live in
   `environment\water\global_ocean\` (4 .xbm, 2 .texarray incl. `surface_flow.texarray`).

## What an engine loader needs next
- **Trees:** geometry is decoded offline (`SrtGeometry`, see SPEEDTREE.md); the mount Model loader is the next step
  (textures come from `texture.cache` as `<srt folder>\<name>.dds`; leaf cards and wind are not reproduced yet). Instance transform is translation (x,y,z), uniform scale, yaw from the cos/sin pair.
- **Grass:** `.flyr` grass instances (19 M) are too many to instance as meshes; use the world's grass masks
  (`CGrassOccurrenceMap`, per species, and the generic `prolog_village.grassmask`) plus the `.vbrush` per-texture-slot
  brushes to scatter near the camera.
- **Sky:** evaluate the `.w2w` trajectory curves for sun/moon direction and the env `m_sky` curves for colours at
  time-of-day t, then drive the skybox mesh/material (already referenced by every world).
- **Water:** place the river/waterfall meshes with the existing placement rows and the known shader formulas
  (docs/FORMATS.md, `transparent_reflective` and `m_river_vertex_offset`); the standing-water height still needs a
  decision once `minWaterHeight` is understood (do not render planes at -37 m in White Orchard).

## Open items
Yaw sign of foliage instances; the SRT open items listed in SPEEDTREE.md (render-state flags, leaf-card expansion, wind); `minWaterHeight` meaning; the 200 `.flyr` file-name/gridbbox mismatches; curve interpolation
semantics; the world `CGlobalLightingTrajectory` not swept across all 10 worlds (only dumped on prolog_village.w2w).
