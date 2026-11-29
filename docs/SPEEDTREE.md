# SpeedTree resources (.srt): geometry and materials

`Formats/SrtGeometry.cs` (`SrtGeometry`, reached through `SrtTree.ReadGeometry()`), `Tw3.Tool srt-sweep` and `srt-mesh`; the mount's tree models and foliage prefabs in "Mount loader" below.
The CR2W wrapper (one `CSRTBaseTree` chunk, `u32 blobSize`, the blob) is in [S4_WORLD.md](S4_WORLD.md). This page is about the
blob: a SpeedTree 7 RT memory image whose pointer slots are written as zero and whose strings are indices into a table.
The layout was derived from hex dumps of grass (`grass_common/low_flowering`), a creeper (`hedera_dry_hor`), a bush
(`dry_forest/dry_bush_low`), two trees (`abies_common_lowest`, `pinus_dead_low`) and the one v6 file, then checked over every
`.srt` in the install. No SpeedTree SDK or third-party code was used.

**Verified** means `srt-sweep` checks it on all 546 files. **Assumed** means it is a reading of values that the sweep cannot decide.

## Sweep result (2026-11-12)
`Tw3.Tool srt-sweep`: **546 files, 0 failures** (545 "SRT 07.0.0", 1 "SRT 06.0.0"). 4,044 draw calls, 2,334,827 vertices,
2,074,084 triangles, 9,180 render states. LODs per tree: 1 (148 files), 2 (132), 3 (266). Draw calls per LOD 1..12.

Hard checks, each 0 failures: every string reference has a zero high word and an index inside the table; string-table spacer
words are 0; collision, billboard and cut-out counts in range; billboard rotation flags are 0/1; cut-out indices below the
cut-out vertex count; render-state count word is followed by 0; LOD records have 20 zero bytes after the draw-call count;
draw-call pointer slots are 0; the 32-bit-index flag is 0/1 (it is 0 everywhere: all indices are u16); every draw call's render
state is a main-pass state; **the vertex and index data of the last draw call ends exactly at the end of the blob** in every
file. Soft statistics: no index is >= its draw call's vertex count; every index count is a multiple of 3; the vertex
declaration of every main-pass state is internally consistent (attribute table and property table point at each other with the
same format, component and byte offset, all inside the vertex); no position lies outside the header bounds (max overshoot 0).

## Blob layout (offsets relative to the "SRT" signature)

| Offset | Size | Field |
|---|---|---|
| 0x000 | 20 | signature, nul padded: `SRT 07.0.0` (545), `SRT 06.0.0` (1: `dlc\bob\...\orange_tree_fruits.srt`) |
| 0x014 | 24 | bounds: float3 min, float3 max (all positions lie inside; verified) |
| 0x02C | 4 | u32 = 1 in all files; read as "LOD enabled" (assumed) |
| 0x030 | 16 | 4 floats, non-decreasing in all files: high-detail 3D, low-detail 3D, billboard start, billboard end distance (names assumed; e.g. 4.6/48.8/54.9/61.0 for grass, 35/70/125/135 for a big chestnut) |
| 0x040 | 0x560 (v7), 0x54C (v6) | wind parameters: mostly 10-point float curves; not decoded, kept as `WindRaw` |
| 0x5A0 (v7), 0x58C (v6) | | **string table**: u32 n; n x (u32 0, u32 byteLength); then the n strings, each nul-terminated and zero-padded to its byteLength (a multiple of 4) |
| | | **collision objects**: u32 n (0..4); n x 36 bytes: string ref (8), float3 centre 1, float3 centre 2, float radius (capsule or sphere when the centres coincide; reading assumed from values, e.g. a 0.25 m trunk capsule from z -0.05 to 1.85) |
| | | **vertical billboards**: float width, top, bottom; u32 n (0..12); n x float4 (u, v, du, dv) atlas rectangles (du/dv can be negative); n x u8 rotated flag, padded to 4; u32 cut-out vertex count, u32 cut-out index count, float2 vertices (0..1 billboard space), u16 indices, padded to 4 |
| | 84 | **horizontal billboard**: u32 present (0 in every file), float2[4] texcoords, float3[4] positions |
| | 20 | **user strings**: 5 x u32 string index (seen: BillboardRandomTrees/Off/Branch/Grass, TerrainNormalsOn, PigmentFloodOff, EnvMaterialSettingsOff, RandomOff, InteractiveOn) |
| | 8 | u32 n3d (number of 3D render states per pass), u32 0 |
| | (2 n3d + 2) x 720 (v7) / 680 (v6) | **render states**: n3d main-pass states, n3d depth/shadow-pass states (same order, diffuse texture only), then the billboard state of each pass |
| | 8 | string ref, the empty string in all files (meaning unknown) |
| | 4 + 24 L | u32 L (LOD count); L x (u32 draw-call count, 20 zero bytes) |
| | 40 D | **draw calls** (D = sum of the LOD counts, LOD 0 first): u64 0, u32 render state, u32 vertex count, u64 0, u32 index count, u8 32-bit indices (0 everywhere), 3 bytes uninitialised, u64 0 |
| | | per draw call, in order: vertexCount x vertexSize bytes of vertices, then the indices (u16), padded to 4 bytes |

A string reference is 8 bytes: u32 index into the string table, u32 0 (a 64-bit pointer slot written as an index).

### Render state (720 bytes in v7, offsets inside the state)

| Offset | Field |
|---|---|
| 0x000 | two u32. In the first state: (string index, shader path index), e.g. ("", "../../../../../bin/shaders/speedtree") or (BillboardRandomTrees, path); in every other state (empty-string index, 0). Meaning of the first word not established. |
| 0x008 | 8 string refs: texture file names by layer: 0 diffuse, 1 normal, 2 detail, 3 detail normal, 4 specular, 5 transmission, 6/7 unused in all files. Layer names assumed from the file names (`*_n`, `*_s`, `*_det`, `*_det_n`); 4 and 5 always name the same `*_s` file. |
| 0x048 | 165 bytes not decoded (colours such as 0.749/0.753/0.753, flags, lighting and wind switches); `srt-mesh ... raw` prints them |
| 0x0ED | 16 vertex attribute slots x 14 bytes: u8 stream (0), u8 format, u8[4] property per component, u8[4] component of that property, u8[4] byte offset in the vertex. Format 0xFF = unused slot; property 19 (= property count) = padding component |
| 0x1CD | 19 vertex properties x 13 bytes: u8 format, u8[4] attribute slot per component (0xFF = absent), u8[4] component in that slot, u8[4] byte offset |
| 0x2C4 | u8 vertex size in bytes (24..56), then 3 zero bytes (uninitialised in billboard states of trees without billboards) |
| 0x2C8 | string ref: description / material name ("Atlas" for leaf states, "bark", "Bark_big", "castanea_stem", ...; "" for billboard states) |

In v6 the state is 680 bytes: 6 texture layers (0x008..0x038), attributes at 0x0D5, 18 properties at 0x1B5, vertex size at 0x29F,
description at 0x2A0. The v6 property numbering differs from v7.

Formats: 1 = half float, 2 = unsigned byte. Format 0 (assumed float32) does not occur.

### Vertex properties (v7 numbering)

All of the following are read through the declaration; the decoder never assumes a fixed vertex layout. Counts are main-pass states.

| # | Name (assumed) | Format, components | Seen in | Notes |
|---|---|---|---|---|
| 0 | Position | half x3 | 4,044 | tree space, metres, Z up; inside the header bounds in every file (verified) |
| 1 | DiffuseTexCoords | half x2 | 4,044 | -34.5..17.3 overall (tiling bark), 0..1 on leaves |
| 2 | Normal | byte x3 | 4,044 | b / 255 * 2 - 1: mean abs(length - 1) = 0.0042; 36,357 of 2.33 M vertices off by > 0.05 (verified as unit vectors) |
| 3 | LodPosition | half x3 | 3,641 | same as Position in 2,183 draw calls, differs in 1,458 (position the vertex morphs to at the next LOD; assumed) |
| 4 | GeometryTypeHint | half x1 | 3,228 | 0 (888,863 vertices) or 1 (1,000,486); 0 on bark, 1 on leaf/frond geometry in the samples (assumed: 0 branch, 1 leaf/frond) |
| 5 | LeafCardCorner | half x3 | 563 | non-zero in 400 draw calls (up to 1.88): camera-facing leaf cards whose Position is the card centre. Applied in `srt-mesh` as (0, -x, y) for a static stand-in; the real expansion (camera right/up, use of z) is **not** established |
| 6 | LeafCardLodScalar | half x1 | 563 | 1..1.14 |
| 8 | WindBranchData | half x4 | 4,042 | |
| 9 | WindExtraData | half x3 | 2,628 | |
| 10 | WindFlags | half x1 | 806 | |
| 11 | LeafAnchorPoint | half x3 | 569 | |
| 13 | BranchSeamDiffuse | half x3 | 1,406 | |
| 14 | BranchSeamDetail | half x2 | 1,406 | |
| 15 | DetailTexCoords | half x2 | 1,406 | |
| 16 | Tangent | byte x3 | 4,044 | same mapping as the normal; 37,867 tangents not unit length (some are zero) |
| 18 | AmbientOcclusion | byte x1 | 4,044 | 0.79..1 in samples |

7, 12 and 17 never occur. Names other than Position, texcoords, Normal and Tangent follow the SpeedTree 7 property order as far as
the component counts and placements agree with it; they are labels, not verified meanings. v6 file numbers mapped by matching
format, component count and attribute placement: 0 Position, 1 LodPosition, 3 DiffuseTexCoords, 7 WindBranchData, 15 Normal,
16 Tangent, 17 AmbientOcclusion; v6 properties 2, 4, 5, 6, 8, 9, 12 stay unmapped (`RawProperties`).

## Textures
SpeedTree textures are **not `.xbm` resources**: they are `texture.cache` entries named `<folder of the .srt>\<file name>.dds`
(e.g. `environment\vegetation\trees\abies\abies_bark.dds`). All 13,520 texture references of all main-pass states (429 distinct
names) resolve this way (verified by `srt-sweep`); none needs another folder. Same-named `.xbm` files elsewhere
(`...\palisade\textures\abies_bark.xbm`) are different resources.

## Coordinates, units, winding
- Z is up and the tree stands on the origin (bounds min z is around 0; e.g. -0.14 for `abies_common_lowest`, top 1.65 m;
  `castanea_big` is 22.7 m tall and 21.5 m wide). Units are read as metres (assumed: the sizes match real plants and the
  `.flyr` instance scales are around 1); no comparison with an independently measured placed tree has been made.
- The frame is assumed to be the same as `.w2mesh` model space (Z up). The software renders of `srt-mesh ... png` (pine stump,
  chestnut, orange tree) look upright and correct in front, side and top views.
- Winding: for branch/other geometry the geometric normal (b - a) x (c - a) agrees with the vertex normals for 1,335,863 triangles
  and disagrees for 24,656 (98%), so triangles are counter-clockwise around the outward normal in this right-handed frame.
  Leaf geometry is 362,096 / 237,187 (normals are bent for lighting), so leaves must be drawn two-sided.

## Billboards
196 files have no billboards; the rest have 3..12 vertical billboard images (atlas rectangles in the `*_Billboards.dds` /
`*_Billboards_n.dds` textures named by the billboard render state) and a cut-out polygon. No file has a horizontal billboard.
The billboard quad geometry itself is not in the file (SpeedTree builds it from width/top/bottom at run time; assumed).

## Mount loader (2026-11-13; built, NOT run in the engine)
`Tw3.Core\Formats\SrtMeshBuild.cs` turns a parsed tree into plain triangle parts (no engine types); `Sandbox.Mounting.Witcher3\SrtLoader.cs` makes the Model;
`Sandbox.Mounting.Witcher3\FoliageLoader.cs` places the trees of the `.flyr` cells. `Tw3.Tool srt-build-sweep [plane|cross|collapsed]` runs `SrtMeshBuild` on every file.

**Registration** (`SrtModels.Register`, TOC only): every `.srt` as `mount://witcher3/<path>.srt.vmdl` (546), developer-only, decoded on first load.

**Model** (`SrtLoader`):
- Every LOD of the file is a model LOD (`AddMesh( mesh, lod )`); one engine mesh per draw call. LOD start distances (`WithLodDistance`): LOD k >= 1 starts at
  H + (L - H)(k - 1)/(n - 1) metres, H and L the first two header distances (high- and low-detail 3D). **Assumed**; the engine picks LODs by screen size anyway (ENGINE_NOTES).
  Beyond the billboard distances the game swaps to billboards; the mount draws the last 3D LOD at every distance (billboards are not built).
- Vertices: position, normal, tangent, diffuse texcoords, and `SrtVertexProperty.AmbientOcclusion` (present in all 4,044 draw calls; unpacked into vertex colour and weighted by `g_fl_VertexAoStrength`) from the declaration, positions and directions through `MeshLoader.Convert` ((y, -x, z), positions x 39.37).
  Texcoords are used as stored (top-left origin like `.w2mesh`; the `srt-mesh` OBJ writes 1 - v for OBJ's convention).
- **Bitangent sign** (the SpeedTree vertex has none): per vertex the sign of dot( cross( N, T ), dP/dv ) summed over its triangles (MikkTSpace convention, -1 where undecided).
  `srt-build-sweep`: bark/solid parts -1 on 97% of 893,867 vertices (the RED-mesh and engine default), leaf parts +1 on 43% of 1,440,960 (bent normals, cards). Whether the
  engine's green-channel convention matches the SpeedTree normal maps is **not verified**.
- **Winding:** not swapped (SpeedTree triangles are counter-clockwise around the outward normal, see above; the axis change is a rotation; the terrain, also counter-clockwise, draws unswapped).
  `srtswapwinding` flips every triangle.
- **Materials:** one per distinct (diffuse, normal, leaf) in the model (every draw call has its own render state: 4,044 states for 4,044 draw calls), using runtime-compiled TW3 DXIL SpeedTree shaders (`g_fl_VarianceOffset = 1f`, `g_fl_VertexAoStrength` for per-vertex AO; diffuse = layer 0, normal = layer 1, both `<srt folder>/<file>` in `texture.cache`, looked up case-insensitively and loaded by their registered spelling; a flat normal when layer 1 is empty, 14 states). Formats: diffuse BC7 1,936 / BC1 1,798 / BC3 310; normal BC7 3,609 / BC1 315 / BC3 106.
- **Leaf rule** (alpha test cutoff 0.33 and `F_RENDER_BACKFACES`): the draw call has non-zero leaf-card corners, or more than half its vertices have GeometryTypeHint 1, or its state is
  described "Atlas". 2,620 of 4,044 draw calls; no render state is used by both leaf and solid draw calls. Some hint-1 draw calls use bark textures (fronds: 56 states described
  'bark', 24 'Bark_big', ...); they get alpha test too (harmless if their diffuse alpha is opaque; **not checked**). The cutoff is **assumed** (the render state's undecoded bytes
  may hold the real one). Switches: `srtnoalphatest`, `srtcutoff=N` (percent).
- **Leaf cards** (400 draw calls): **`SrtCardMode.Cross` is the default** — each card emits crossed static quads at offset `(0, -x, y)` and rotated 90 degrees about Z `(x, 0, y)` (normals and tangents turned too: +112,676 triangles over all files) so canopies hold volume from all angles; `SrtCardMode.Plane` (single plane) and `nosrtcards` (collapsed) remain available as overrides.
  With either expansion no vertex leaves the header bounds (0 of 2.33 M), which fits the corner magnitudes but does not prove the axes.
- **Collision:** the file's collision objects (226 files: 266 capsules, 22 spheres where both centres coincide; radius 0..10.17 m), converted like the vertices, radius x 39.37,
  as `AddCollisionCapsule` / `AddCollisionSphere`; objects with radius 0 are skipped. `nosrtcollision` (or `nocollision`) turns it off.
- **Bounds:** the box of the built vertices (`Mesh.Bounds` per mesh, `WithViewBounds`/`WithHullBounds` for the model).

**Foliage prefabs** (`FoliagePlacement.Register`, TOC only; **debug only since 2026-11-13: registered only with the switch `foliageprefabs`**, the game draws foliage instanced instead, see below): every `.flyr` belongs to the world folder (holding a `.w2w`) that is the longest prefix of
its path (White Orchard's are in `levels/prolog_village/source_foliage/`) and becomes `<world folder>foliage/cell_<x>_<y>.prefab` (`FoliagePaths.CellName`: `foliage_-1024.00_-128.00.flyr`
-> `cell_-1024_-128`). `<world folder>foliage/cells.prefab` lists them (child names). Only the **tree section** is placed (the grass section is skipped). Each instance is a child
GameObject named after the tree with a `ModelRenderer` on the tree model and, when the model has collision, a static `ModelCollider` (`nofoliagecollision`). Transform: position
(x, y, z) through `MeshLoader.Convert`, uniform `scale`, `Rotation.FromYaw( atan2( sin, cos ) )`. The axis change is a rotation about Z, so a yaw keeps its angle; the **sign is assumed**
(`foliageyawflip` negates it). Instances with scale <= 0 are skipped (none in White Orchard). Bisect switches: `foliagestride=N`, `foliageminheight=N` (centimetres of scaled header height).

**Instancing:** no instanced path usable from a mount prefab exists in the installed engine (ENGINE_NOTES), so every prefab instance is its own ModelRenderer; the game's `Tw3Foliage` (below) draws instanced instead.
**White Orchard** (`Tw3.Tool foliage-world prolog_village`): 836 cells (0 failures, 0 name clashes), tree section **124,816 instances of 123 distinct `.srt`** (grass section 645,017
instances of 56 skipped); 725 cells have trees: per cell min 1, median 145, 90th percentile 350, max 680. Most used: pinus_young_low 18,948, pinus_slim_big 16,089, pinus_mugo_common
15,736, pinus_umbrella_medium 10,665, pinus_young_big 9,458, pinus_mugo_dead 8,174, rock_big_set_a (debris) 6,853. All at LOD 0 without engine instancing: 499,224 draw calls and
159.8 M triangles; all 123 models build.

## Instanced foliage data (2026-11-13; built and exported offline, NOT run in the engine)
`Tw3.Core\Formats\FoliageExport.cs` (engine-free) builds one JSON document per world; the mount serves it as `mount://witcher3/data/foliage/<world>.json` (`FoliageData` in
`FoliageLoader.cs`, Text, developer-only, decoded on first load, registered with the `data` group) plus `data/foliage/index.json` (`{"worlds":[{name, path, source}]}`). The world key is
the `.w2w`'s folder name (as for `data/env` and `data/lights`); only world folders that own `.flyr` files are listed. `Tw3.Tool foliage-export <world> <out.json>` writes the same document.

Schema (version 1; all lengths engine inches):
- `world`, `source` (world folder), `units`, `yawFlipped` (the `foliageyawflip` switch), `stride` (6).
- `models[]`: `path` (`<depot path>.srt.vmdl`, load as `mount://witcher3/<path>`), `ok` (false = the tree failed to parse; its instances are dropped), `radius` (largest distance of a
  bounds corner from the pivot), `radiusXY` (horizontal), `minZ`, `maxZ`, `collision` (the tree has a collision object with radius > 0, and neither `nocollision` nor `nosrtcollision`
  is set), `instances`, `lods` (LOD start distances, index 0 = 0: `SrtMeshBuild.LodStart` x 39.37, the **assumed** spread of the header distances; `onelod` gives one). Bounds are
  those of `SrtMeshBuild` with the mount's card mode (`nosrtcards` / `srtcrosscards`).
- `cells[]` (cells with at least one tree instance): `name` (`FoliagePaths.CellName`), `count`, `min`/`max` (box of the instances' pivots grown by radiusXY x scale and minZ/maxZ x scale),
  `i`: flat `[model, x, y, z, yaw, scale]` per instance. Position = `MeshLoader.Convert` of the stored (x, y, z) (0.1 inch rounding), yaw = `atan2( sin, cos )` degrees about Z
  (negated with `foliageyawflip`; 0.01 degree), scale 4 decimals: the same transform `FoliagePlacement.ToEngine` gives a prefab child. Instances with scale <= 0 are skipped; the grass section is not exported.

White Orchard (`foliage-export prolog_village`): **4,596,866 bytes (4.38 MB)**, built in 0.7 s; 836 cells parsed (0 failures), 725 with trees, largest cell `cell_448_320` 24,565 bytes;
124,816 instances (all re-read from the written file), 123 models (0 failed, 76 with collision); 645,017 grass instances skipped. One file per world is therefore kept (no per-cell split).

### Game-side renderer (`thewitcher3\Code\Tw3Foliage.cs`; compiles, NOT run in the engine)
- `Tw3FoliageSystem` (GameObjectSystem) adds a `Tw3Foliage` to every scene that starts playing (as `Tw3LightsSystem`); the component loads the document through `Tw3GameData.LoadJson`.
- **Streaming:** cells whose box is within `DrawRadius` (400 m) of the camera are decoded nearest first, `MaxCellDecodesPerFrame` (4) per frame; their tree models are loaded with
  `Model.Load( "mount://witcher3/<path>" )`, `MaxModelLoadsPerFrame` (1) per frame (the mount builds a tree on first load). Decoded cells stay decoded.
- **Batches:** every `RebuildInterval` (0.5 s) or after `RebuildDistance` (4 m) of camera movement the drawable instances are grouped by (model, LOD), ordered by cell, one segment
  (cell box, start, count) per cell. Instance distance culling: beyond `DrawRadius` (plus the scaled model radius), or beyond `SmallTreeDrawRadius` (150 m) for trees whose scaled
  height is under `SmallTreeHeight` (3 m). **LOD by distance:** LOD k from camera distance >= `lods[k]` / `LodDistanceScale`, because the instanced draw takes one LOD per call
  (`Graphics.DrawModelInstanced( Model, Span<Transform>, int lodLevel, RenderAttributes )`) and the engine's own LOD distances (`Model.GetLodSwitchDistances`) are internal.
  Billboards are not built, so the last 3D LOD is drawn to the draw radius.
- **Drawing:** a `SceneCustomObject` (`Tw3FoliageSceneObject`, infinite bounds, `SceneRenderLayer.Default`) whose `RenderSceneObject` calls `Graphics.DrawModelInstanced` per batch.
  The engine calls it on render job threads, possibly for several passes at once, so it only reads an immutable batch array that the main thread replaces. Camera passes skip cells
  outside `Graphics.Frustum` (adjacent visible cells merge into one draw); shadow passes (`Graphics.LayerType == SceneLayerType.Shadow`) draw every batch whole, or nothing with
  `CastShadows` off. Whether the mount's `tw3_standard` shader draws correctly through the instanced path (it must use the instance transform) is **not verified**.
- **Collision:** trees whose model has `collision` get a pooled GameObject with a static `ModelCollider` (same model, same transform) within `CollisionRadius` (60 m) of the player
  (`Tw3Player`, else the camera), nearest first, `MaxColliderSpawnsPerFrame` (16) per frame, at most `MaxColliders` (768); beyond `CollisionDespawnRadius` (80 m) they are disabled
  and returned to the pool. Objects are `NotSaved`.
- **Console:** `tw3_foliage on|off|stats|radius <m>|lod <x>|shadows on|off|cull on|off|collision on|off`.
- **To verify live:** trees appear at the placement positions (against the terrain and placement prefabs, reference screenshots for the yaw sign); the instanced draw renders the
  mount materials (alpha test, two-sided leaves) and casts shadows; the LOD argument selects the right meshes; frame cost at 400 m in the village and the rebuild time (`stats`);
  model load hitches; collider placement on trunks and pool behaviour while walking.

## Open questions
- The 165 undecoded bytes of each render state (alpha test, two-sided, lighting model, colours) and the first two words of the state.
- Leaf-card expansion (how LeafCardCorner and LeafCardLodScalar turn into camera-facing quads, and the meaning of corner.z).
- In the engine: tree orientation and size against the placed meshes, yaw sign of foliage instances, leaf alpha and two-sided look, normal-map and bitangent convention,
  LOD switching, collision capsule placement, frame cost of the instanced renderer (and of the 124,816 ModelRenderers of the debug prefabs).
- Wind parameters (0x560 bytes) and the wind vertex properties.
- The meaning of the five user strings and the empty string after the render states.
- The v6 file's unmapped properties (it renders with Position/Normal/texcoords only).
- Units and frame against a placed instance in a world (compare a `.flyr` tree with a reference screenshot or a `.w2mesh` stand-in).
