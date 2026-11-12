# Navigation data (notes, header level only)

Scope: what the install holds for navigation and the verified file-level facts for White Orchard (`levels\prolog_village`). **No full decoder.** Probe: `Tw3.Tool defs-nav [pathPrefix]` (in `Tw3.Tool\DefsProbe.cs`, default prefix `levels/prolog_village/`), which reads the files and prints only counts and histograms. Run 2026-11-07 against the installed build.

Tags: **[V]** verified by running code over the real files, **[I]** inferred, **[N]** not decoded.

## Inventory

Extensions over all bundles [V]: `.navgraph` 6,727 (2,401 MiB), `.navtile` 5,705 (797 MiB), `.naviobstacles` 4,114 (66 MiB), `.navmesh` 1,241 (125 MiB). Files are in `<world>\navi_cooked\` (dlc bob also has an uncooked `navi\` copy). Per world folder `levels\prolog_village\navi_cooked\` [V]:

| File | Count | Bytes | Size range |
|---|---|---|---|
| `terrain_<x>x<y>.navtile` | 256 | 8,210,048 | 16,470 .. 92,630 |
| `terrain_<x>x<y>.navgraph` | 287 (256 are `terrain_<x>x<y>`, 31 are `instance_<hex4>.navgraph`, e.g. `instance_0e0b` next to the navmesh of the same name [V]) | 58,752,397 | 3 .. 599,647 |
| `terrain_<x>x<y>.naviobstacles` | 275 | 4,379,928 | 10 .. 92,973 |
| `instance_<hex4>.navmesh` | 31 | 2,025,124 | 322 .. 569,304 |
| `base.navconfig` | 1 | 15,706 | |
| `prolog_village.redexp` | 1 | 505,808 | [N] |
| `prolog_village.redwpset` | 1 | 263,251 | [N] (waypoint set, name only) |

The winter variant `prolog_village_winter` has the same file names and sizes for the same tiles (e.g. `instance_0e0b`, `instance_0a90` have identical sizes in both) [V by `ls`; byte equality not checked].

Navmesh and tile counts are not independent: the `terrain_<x>x<y>` names of the tile-based files form a **16 x 16 grid (x 0..15, y 0..15)** for `.navtile` (256) and `.navgraph` (256, same name set as the tiles) [V]. `.naviobstacles` exists for 244 of the 256 tiles (plus a few extra files that are not `terrain_` names, 275 in all) [V]. `instance_<hex4>.navmesh` files are not tile-bound: they are per placed object / level instance [I] (names are hex ids; dlc bob has 322..1346 byte examples). Whole install: navtile/navgraph grids go up to 46 x 46 (x, y 0..45) for the biggest world [V].

## First word of every file (format version) [V]

Every file of a kind starts with a little-endian `u16`, the same value in all files of that kind across all worlds:

| Ext | u16 | Files checked |
|---|---|---|
| `.navmesh` | 1 | 801 under `levels\` (31 in prolog_village) |
| `.navtile` | 6 | 4,581 under `levels\` (256) |
| `.navgraph` | 15 | 5,382 (287) |
| `.naviobstacles` | 9 | 3,431 (275) |
| `.navconfig` | 4 | 8 (1) |

## `.navmesh` (instance mesh) [V partially]

Verified for all 801 navmesh files under `levels\` (1,164,997 vertices; 31 files and 32,470 vertices in prolog_village):

```
+0x00 u16  version = 1
+0x02 u16  vertex count V
+0x04 u32  unknown (6, 20, 115, 499 for the smallest files; larger and irregular for others) [N]
+0x08 ..0x3F  56-byte preamble, contains float 1.0 words and what look like a few floats; layout [N]
+0x40 V x { f32 x, f32 y, f32 z }   12 bytes per vertex
then  u32, u32 ... [N]
```

Evidence: for every file `0x40 + 12*V` fits in the file and all vertices are finite and within +-1e5; coordinates cluster as expected for a nav surface (for prolog_village x -386..589, y -297.7..411.2; z is the nearly constant height of one surface in the small examples, e.g. 4.83 in `instance_0a90`, which is why z is taken as up and the file as world space [I]). The count at +0x02 matches the size of the vertex region in the sense that the next words are small indices, not floats (checked by eye in two files, not swept).

After the vertex block the two small examples I read by hand show, in this order [I, two files only]: two `u32` words (`2,3` or `4,5` ...), then a stream of `u16` vertex indices (all below V), then a block of `u16` values in which `0xFFFF` appears often (looks like per-triangle neighbour indices with 0xFFFF for "no neighbour"), then a block of 16-bit-aligned `f32` runs of 1.0, 0.0 and -0.0 patterns (identity-like 4x? transforms or AABBs), and a short list of records `{u32 flags?, u32 byte size, f32 value, u16 list...}`. The first two words after the vertices are the same small pair in many files (`2,3` in 205 of 801, `1,262146` 122, `1,327682` 72, `3,4` 46), so they are probably counts/flags and not geometry [I]. None of this is decoded.

## `.navtile` [partly measured]

`u16` version 6, followed by data that is mostly zero bytes in the files read (`terrain_5x5.navtile`, 22,678 bytes: zeros with scattered small non-zero bytes such as `55`). Size varies per tile (16,470 .. 92,630 in prolog_village, 202 distinct sizes over 256 files). The `u32` at +2 is `256` in 212 of the 256 files (so +2 starts a `u16 0x0100` in most), `0x55555500` in 31, `0xAAAAAA00` in 5, and a handful of other values: **the field after the version is not a plain count** for all files [V]. The layout is [N].

## `.navgraph` [partly measured]

`u16` version 15. 3 of the 287 prolog_village files are exactly 3 bytes (`0F 00 00`, an empty tile; over the install 1,078 of 5,382 are 3 bytes) [V]. Larger files (up to 599,647 bytes in this world) start with the version and a byte stream that repeats `00 <id lo> 05 00 00 <u16> 04 00 00` style 3-byte-aligned records (pairs of ids that increase by 1, e.g. `56 05 00 00 80 04 00 00, 57 05 00 00 81 04 00 00`), which looks like a link table of (node, node) ids [I, one file read by eye]. Layout [N].

## `.naviobstacles` [partly measured]

`u16` version 9. Smallest file is 10 bytes (`09 00` + zeros: empty). The `u32` at +2 is a small number (0, 1, 2, 3, ... up to a few thousand) in most files, so likely an obstacle count [I]; `0x210` (528) and `0x2518` appear as the most frequent value of that field at the world and install level respectively, so the field is not always a count [V]. Records then contain `f32` values in what looks like a world XY (e.g. `0x4251 49 98`= 52.3 in repeating 8-float groups with a leading `u16` count and `0x8000_xxxx` markers) [I, one file]. Layout [N].

## `.navconfig`

`base.navconfig` (15,706 bytes in prolog_village; 8 files over the install, 1,946 .. 193,278 bytes), `u16` version 4, then a `u32` that differs per world except two (`1222172466` in 2 files). Probably navigation agent/parameter sets; layout [N].

## What a runtime consumer needs, and what to do next

- For a first usable navigation in the mount, the **navmesh vertices and the triangle/neighbour streams** are the target (tens of KB per instance), plus the per-tile `navtile` (the terrain walkable grid) to cover the open ground. `.navgraph` is the path graph over the same tiles (used for long-range routing) and can be skipped for a first pass.
- To decode: hex-dump three navmesh files of different V (322, 962, one of ~500 KB) and test hypotheses by checking the index stream stays below V and neighbour indices are mutual (triangle A names B as a neighbour then B names A); do the same for the navtile with a known flat tile (all cells equal) to find the cell grid; compare `terrain_<x>x<y>.navtile` with the terrain heightmap size (`W2Terrain`) to see the tile cell size.
- The collision-matrix and physical-material CSVs in `docs\GAMEDEFS.md` are unrelated to the navigation files.
