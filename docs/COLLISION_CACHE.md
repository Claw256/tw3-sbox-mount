# collision.cache (CC3W v11)

Reader: `Tw3.Core\Archive\CollisionCache.cs` (container) and `Tw3.Core\Formats\CookedCollision.cs` (payload, PhysX convex and triangle meshes).
Tools: `Tw3.Tool ccache-info / ccache-sweep / ccache-bounds / ccache-capsules / ccache-world / ccache-obj` (see `TOOLS.md`).
There is one file, `content\content0\collision.cache` (890 MB). The install has no DLC or patch copies.

Everything below marked "verified" was checked by `ccache-sweep` (exit 0) or the other commands on the whole file. "Assumed" means it was not checked.

## Container
File order: `[64-byte header][zlib payloads from 0x40][name table][entry table, up to EOF]`.

```
header (0x40): "CC3W", u32 version = 11, u64 0, u64 entryTableOffset, u32 entryCount (13,363),
               u64 nameTableOffset (unaligned, at 0x1C), u32 nameTableSize,
               u32 largest compressed size, u32 largest inflated size (each rounded up to 4 KiB),
               u64 FNV-1a 64 of [name table + entry table], u64 0
entry (64 bytes): u32 nameOffset, u64 0, u64 payloadOffset (unaligned, at 0x0C), u32 compressedSize, u32 inflatedSize,
                  u64 FNV-1a 64 of the compressed bytes, u64 0, f32 minX, f32 minY, f32 maxX, f32 maxY, u8 kind, u8 1, u16 0
```
- Verified: the table checksum matches, and so does each entry hash (11,730 of 11,730). The two "largest" fields are the real maximums rounded up to 4 KiB. Payloads tile the area from 0x40 to the name table with no gaps.
- The name table holds null-terminated strings. All 13,363 names are distinct, lower-case backslash depot paths, and every one is a file in the bundles. Lookup is by path only: the cooked `.w2mesh` has no reference to collision.
- Every payload is a single zlib stream (`78 DA`). No LZ4 or doboz. Identical payloads are stored once: 13,363 entries share 11,730 payloads, and entries with the same offset agree on sizes and hash. The table is not sorted by offset, because shared entries point back to earlier payloads.
- The meaning of the four floats is not pinned down. They form a horizontal box in local space. It equals the exact XY bounds of the transformed shapes for about half of the mesh entries (4,931 of 10,595) and differs for the rest, so do not use it.
- `kind` always matches the extension:

| kind | extension | entries | stored | inflated | content |
|---|---|---|---|---|---|
| 1 | `.w2ter` | 2,085 | 674 MiB | 2,910 MiB | 64 PhysX height fields per tile |
| 2 | `.w2mesh` | 10,422 | 27 MiB | 76 MiB | primitives, convex, triangle meshes |
| 3 | `.redcloth` | 551 | 106 MiB | 210 MiB | one APEX `ClothingAssetParameters` blob |
| 4 | `.redapex` | 132 | 40 MiB | 86 MiB | one APEX `DestructibleAssetParameters` blob |
| 5 | `.reddest` | 173 | 5 MiB | 23 MiB | boxes and convex pieces |

## Payload (all kinds)
```
f32 A, f32 B, u32 C, u32 shapeCount
shapeCount x { u8 len, material name; u8 n (0x80 = none, else count) + n x (u8 len, name) per-triangle material names;
               16 x f32 matrix (row-vector, translation in elements 12..14); f32 value; u16 extra; u32 dataSize; u8 type }
then the shapes' data blocks, back to back, in shape order
```
- Verified: all 11,730 payloads parse, and header plus data sizes equal the inflated size exactly.
- A/B/C: `-1,-1,0` 7,483; `0,0,0` 4,182; `-1,-1,1` 57; `-1,-1,2` 7; `10,2,0` once. Meaning unknown.
- `value` is 1.0 in 87% of shapes. Other values include 30, 0.1, 0.3, 0.0001, 0.05 and 20. The meaning is unknown (maybe a density).
- `extra` is 0 except on APEX shapes.
- `type` follows PhysX `PxGeometryType`:

| type | data | shapes (distinct payloads) |
|---|---|---|
| 0 sphere | f32 radius | 477 |
| 2 capsule | f32 radius, f32 half height | 3,269 |
| 3 box | 3 x f32 half extents | 22,762 |
| 4 convex | PhysX cooked `NXS\x01CVXM` v13 | 10,942 |
| 5 triangle mesh | PhysX cooked `NXS\x01MESH` v12 | 2,982 |
| 6 height field | PhysX cooked `NXS\x01HFHF` | 126,912 (terrain only) |
| 7 APEX | NxParameterized binary (`5A 5B 5C 5D` magic) | 683 (cloth, apex) |
| 255 none | 0 bytes | 26 |

  Type 1 (plane) never occurs.
- A capsule's axis is X, centred on the shape origin. Verified with `ccache-capsules`: of the 277 single-capsule meshes, this reading fits the visual box better than a base-anchored one in 257, and it fits the blockout capsules exactly.
- For cooked shapes, `dataSize` is the size of the cooking buffer (4097, 8194, 8196, 12292 ...). The PhysX data is shorter and is followed by zero padding, so parse the blob from its start.
- Triangle-mesh shapes have the material name `None` (sometimes something else), and the per-triangle names list their materials (1 to 6 names). The mesh's u16 material indices point into that list (verified for all).
- Materials (shape counts): `default` (terrain and primitives), `wood_solid`, `stone_solid`, `stone_debris`, `carpet`, `wood_hollow`, `glass`, `metal` and so on, 57 names in all.

## PhysX cooked convex (`CVXM` v13), all 10,942 identical in layout
```
"NXS" 01 "CVXM" u32 13, u32 0, "ICE" 01 "CLHL" u32 7, "ICE" 01 "CVHL" u32 7,
u32 nVerts, u32 nEdges, u32 nPolys, u32 nVertexRefs,
nVerts x (3 x f32), nPolys x { f32 nx, ny, nz, d; u16 firstRef; u8 count; u8 minIndexVertex },
u8 refs[nVertexRefs], u8 facesByEdge[2 x nEdges], u8 facesByVertex[3 x nVerts], u32 0, f32 aabbMin[3], f32 aabbMax[3],
(mass, inertia, centre of mass, Gauss map and so on: not read)
```
- Verified on every hull: the stored AABB equals the vertex bounds, V - E + F = 2, every vertex lies on or behind every plane (n.p + d <= 0), and all references are in range. The edge-data flag (0x8000 in nEdges) is never set.
- Hulls have at most 184 vertices (307,676 in all). Vertices are already in the mesh's local space, and the shape matrix is identity for most convex pieces.

## PhysX cooked triangle mesh (`MESH` v12), all 2,982
```
"NXS" 01 "MESH" u32 12, u32 flags (7 or 11), f32 0.001, u32 nVerts, u32 nTris,
nVerts x (3 x f32), indices (u8 if flags & 4, u16 if flags & 8, else u32) x 3 nTris,
u16 material per triangle (flags & 1), face remap (flags & 2: u32 maxId, then nTris indices sized by maxId),
"RTRE" midphase tree, ... (not read)
```
- Verified: every blob reaches `RTRE` exactly where this layout predicts, all indices are in range, and all material indices are valid.
- At most 16,597 vertices per mesh; 761,126 triangles in all.

## Height fields (terrain): partly read, unverified
Each `.w2ter` entry has 64 shapes, all of type 6 with material `default`. Their matrix holds only scales on the diagonal: about 0.00125 (height), then 0.488 and 0.488 (the White Orchard tile); every translation seen was 0.
Blob: `"NXS" 01 "HFHF"`, u32 0, u32 33 rows, u32 33 columns, then floats 31, 31, 33, -1, ... and a u32 1089 (= 33 x 33) followed by two floats (a min and max height?). The samples appear to start there, 4 bytes each (i16 height, 2 material/flag bytes).
How the 64 sub-fields are placed (presumably an 8 x 8 grid) is not decoded. The heights duplicate the `.w2ter` heightmaps that `TerrainLoader` already reads, so this was not pursued.

## Cloth and APEX
These are one shape of type 7 holding an NxParameterized binary blob. The strings inside include `ClothingAssetParameters`, `ClothingPhysicalMeshParameters`, `DestructibleAssetParameters` and `PhysXLab 1.1.1.1031 ... (Apex 1.3 ...)`. They are not decoded and not needed for static world collision.

## Collision vs the visual mesh (`ccache-bounds`, all 10,422 mesh entries)
Shapes are in the same local space and units (metres, Z up) as the `.w2mesh` vertices. Comparing the AABB of all shapes with the `.w2mesh` `boundingBox`:

| shapes | inside visual box, >90% of its diagonal | inside, 50-90% | inside, <50% | sticks out 2-20% | sticks out >20% |
|---|---|---|---|---|---|
| triangle mesh | 2,332 | 171 | 18 | 453 | 68 |
| convex (+ primitives) | 2,085 | 88 | 17 | 310 | 50 |
| primitives only | 3,165 | 231 | 32 | 1,308 | 94 |

- Examples: `castel_ravello.w2mesh` is a triangle mesh with 5,648 vertices and 8,375 triangles, and its bounds equal the visual bounds to 1e-6. `hindarsfjall_main_building.w2mesh` has 6 convex pieces and 31 boxes; its collision reaches 1.6 m below the visual box (foundation boxes) and otherwise lies inside it.
- `broken_peat_house_big.w2mesh` is a hand-made 138-triangle shell.
- The >20% cases are mostly pieces whose collision was authored in scene space: `olgierd_mansion_paint\...\broken_parts` boxes about 25 m away, censored wound fills, hair. Some primitives are deliberately coarse (capsules for cloth, bales and decals).

## Coverage of a world (`ccache-world levels/prolog_village/`; sector objects only, entity templates not followed)
- White Orchard places 1,247 distinct meshes 25,589 times:
  - 289 meshes (7,576 placements) are triangle meshes.
  - 341 (6,740) are convex.
  - 419 (9,197) are primitives only.
  - 198 (2,076) have no entry.
- The meshes without an entry are things that should not collide: hay decals, rope fences, ivy, cave roots, puddles, window shutters.
- So the mount gives a mesh without an entry no collision by default (`MeshLoader`). Switches in `%TEMP%\tw3_groups.txt`: `decompfallback` restores convex decomposition of the render geometry for those meshes, `nocachecollision` uses decomposition for every mesh, `meshcollision` a static triangle mesh for every mesh, `nocollision` none (ENGINE_NOTES.md).
- Over the whole install, 10,422 of the 26,496 `.w2mesh` have an entry.

## Open questions
- Header u64 at 0x08 and entry u64s at 0x04 and 0x24 are always 0.
- What the payload's A/B/C, the shape `value` and `extra`, and the entry's 4-float box mean.
- The height-field layout and how terrain sub-fields are placed.
- APEX blobs: not decoded.
- Whether "no cache entry" always means "no collision in game". This is consistent with what White Orchard shows, but not proven.
