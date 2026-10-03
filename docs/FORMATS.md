# Witcher 3 (Remastered) file formats, as verified

Install: `D:\Games\Steam\steamapps\common\The Witcher 3\`, Steam app 292030, build 5.0.0.1044392, DX12 only. Game data is in `content\content0\`
(there is no `dlc\` folder; Hearts of Stone and Blood and Wine live inside the content0 bundles). All integers are little-endian.

Each section says how it was checked. **Verified** means a hex dump, a full sweep over every file, or a live engine test. Anything marked
**assumed** or **unverified** was not confirmed. Source file in `Tw3.Core` is given for each.

## Bundles (`bundles/*.bundle`, 31 files) — `Archive/BundleFile.cs`, `BundleIndex.cs`
Verified on all 31 headers and by decompressing and CRC-checking all 365,866 entries (0 failures).

```
0x00 "POTATO70" (8)    0x08 u64 file size    0x10 u32 TOC byte size
0x14 u16 version = 5   0x16 u64 data start (= 0x20 + TOC size; note the unaligned offset)
0x20 TOC, 0x130 bytes per entry:
     +0x000 name[256]  Latin-1, null padded, backslash separators
     +0x100 hash[16]   +0x110 u64 payload offset (absolute)  +0x118 u32 size  +0x11C u32 compressed size
     +0x120 u32 CRC32 of the uncompressed data  +0x124 u32 compression  +0x128 8 reserved
```
Compression ids occurring: **0 stored (177,104 entries), 1 zlib (188,762)**. Doboz, LZ4 and Snappy never occur, so no decoders exist for them.
`buffers.bundle` and `movies.bundle` exceed 4 GiB, so offsets are 64-bit. 292,505 unique paths; 39,900 paths appear in more than one bundle
and **all copies are byte-identical** (same size and CRC), so `BundleIndex` keeps the first.
Contents by extension (count): `.buffer` 113,009, `.w2l` 34,627, `.w2mesh` 26,496, `.w2ent` 24,098, `.flyr` 16,616, `.xbm` 14,967, `.w3occlusion` 11,520,
`.navgraph` 6,727, `.w2scene` 6,222, `.navtile` 5,705, `.w2ter` 5,705, `.w2p` 3,797, `.w2comm` 2,514, `.w2mi` 1,230, `.w2mg` 678, `.srt` 546,
`.w2anims` 449, `.w2rig` 417, `.w2cutscene` 372, plus many small types.

## texture.cache (v7, 31 GB) — `Archive/TextureCache.cs`, `TextureLayout.cs`, `Dds.cs`
Verified: footer, tables, all 25,486 entries inflate to exactly their declared size, and many rendered by eye.

File order is **`[texture data][mip offsets][string table][entry table][footer]`** (the spec says "from EOF backwards", which is easy to misread).
```
footer (last 32): u64 crc, u32 usedPages, u32 entryCount, u32 stringTableSize, u32 mipOffsetCount, "HCXT", u32 version = 7
info tables start at usedPages * 4096 (this is a built-in consistency check)
entry (52): u32 hash, i32 stringOffset, u32 pageOffset (x4096), u32 compressedSize, u32 uncompressedSize, u32 baseAlignment,
            u16 width, u16 height, u16 mipCount, u16 sliceCount, i32 mipOffsetIndex, i32 mipOffsetCount (low 16 bits = count),
            i64 timestamp, u8 formatByte, u8 type2, u8 isCube, u8 unk
texture stream: chunks of  u32 zsize, u32 size, u8 remainingChunks, zlib data.  Concatenated output = uncompressedSize bytes.
```
Format byte: `0x00`/`0xFD` RGBA8 (RGBA byte order, verified on a colour image), `0x07` BC1, `0x08` BC3, `0x0A` BC7, `0x0D` BC2, `0x0E` BC4, `0x0F` BC5,
and **`0x10` = one half float per pixel (R16F)**, values 0..1. (An earlier "two 8-bit channels" reading was wrong: the low byte wraps when the high byte
steps by one, and every value decodes to a finite half with a maximum of exactly 1.0.)
Counts: 22,237 plain 2D; 3,130 cube (3,112 `.w2l` probe cubes + 18 real `.w2cube`); 119 arrays (`.texarray`).

**Pixel layout (mip 0 first everywhere):**
- 2D: mips back to back. Sizes: BC1/BC4 8 bytes and BC2/3/5/7 16 bytes per 4x4 block, minimum one block per mip.
- Array (`.texarray`, slice-major): each slice holds its own full mip chain, slices one after another. Verified by rendering slice 3 of a 5-slice array.
- **Cube (mip-major):** all six faces of mip 0, then all six of mip 1, and so on. Verified by rendering one cube both ways and by matching
  engine readback against the raw data number for number. (The 3,112 probe cubes have one mip, so they look right under either layout.)
- Name conflicts: the 3,112 probe cubes are keyed by their level layer name (`...\area.w2l`) and many share a name; the mount appends `.<hash>` to repeats.
- The 3,112 `.w2l` entries are 2,334 RGBA8 and 778 R16F probe cubes (128x128, one mip, six faces).

## .xbm (CR2W CBitmapTexture) — `CR2W/Cr2wFile.cs`, `Formats/Xbm.cs`
Verified: all 14,967 files parse; for the 14,095 with a texture.cache entry the file's `textureCacheKey` equals the entry's hash in every case.
872 `.xbm` have no cache entry and carry their pixels inline (all 872 validate).

CR2W container (cooked, version 0xA4): `"CR2W"`, then a 36-byte header (version, flags, u64 timestamp, build, fileSize, bufferSize, crc, chunkCount),
then ten 12-byte table headers (offset, count, crc): 0 strings (byte blob), 1 names (8 bytes each: string offset, hash), 2 imports, 3 properties,
4 chunks (24 bytes: u16 typeId, u16 flags, u32 parent, u32 dataSize, u32 dataOffset, u32 template, u32 crc), 5 buffers, 6 embedded.
Name index 0 is the empty name. **Chunk data starts with one leading byte**, then properties: `u16 nameIdx, u16 typeIdx, u32 size (counts itself), value`,
ended by `u16 0`.

CBitmapTexture trailer after the property list: `u32 unknown, u32 mipCount, mipCount x (u32 width, u32 height, u32 rowPitch), u32 residentSize,
u16, u16, residentSize bytes` (all mips back to back, largest first). The third mip field is the **row pitch in bytes**, not a total size.
Small mips are clamped to 4x4 in the table for block formats. Raw rows can be padded to 4 bytes (a 1-byte-per-pixel 2x2 mip has pitch 4).

Compression property to format (measured on the 14,095 matched files): `TCM_DXTAlpha`, `TCM_NormalsGloss`, `TCM_NormalsHigh` = BC3; `TCM_DXTNoAlpha`, `TCM_Normals` = BC1;
`TCM_QualityColor` = BC7; `TCM_QualityR` = BC4; `TCM_QualityRG` = BC5; no compression = raw, sized by pitch/width (4 = RGBA8, 1 = grayscale,
8 = RGBA16 float, 16 = RGBA32 float; all five kinds occur in the inline files).

## soundspc.cache (CS3W v2, 4.6 GB) — `Archive/SoundCache.cs`, `Audio/WwiseBank.cs`
Verified: 2,174 entries (1,434 loose `.wem`, 740 `.bnk`), all offsets inside the payload area.
```
header (0x40): "CS3W", u32 version = 2, u64 checksum, u64 infoOffset, u32 count, u32 pad, u64 nameOffset, u32 nameSize, u32 ?, u64 payloadSize, u64 checksum
name table (null-terminated strings) ends exactly where the info table starts; the info table (24 bytes per entry) ends the file:
entry: u32 nameOffset, u32 pad, u64 absolute payload offset, u64 payload size.  Payloads are stored, back to back, from 0x40.
```
Soundbank (`BKHD`): chunks `BKHD, DIDX, DATA, HIRC` in 719 banks (17 have only `BKHD, HIRC`; 3 add `STID`; one has `INIT STMG ... ENVS PLAT`).
`DIDX` = (u32 id, u32 offset into DATA, u32 size) per embedded file. 722 banks embed **25,499** files. Only the first few KB of each bank are needed to index it.
There is **no name table** for audio anywhere in the install (no `soundbanksinfo.xml`); the readable names are the bank names.
Codecs (RIFF fmt tag): loose: Wwise Vorbis `0xFFFF` 863, Wwise Opus `0x3041` 571. Embedded: Opus 21,166, Vorbis 4,264, PTADPCM `0x8311` 69.

**Prefetch heads:** 648 embedded files declare more data than they hold; every one has a larger loose `.wem` with the same id (590 begin with
identical audio bytes, 0 differ, 58 could not be compared). They are served from the loose copy.

### Wwise Vorbis (`0xFFFF`) — `Audio/WwiseVorbis.cs`
Verified: all 863 loose and 4,264 embedded convert; ffmpeg decodes all 863 loose results with 0 errors and the durations match; the final granule equals the declared sample count for every loose file.
`fmt` size 0x42 with no `vorb` chunk (the vorb data is folded into fmt at +0x18), 2-byte packet headers (no granule), optional "modified packets" (packet type and window-shape bits stripped).
External codebooks (aoTuV 603 library), stripped setup header rebuilt. 6-channel Vorbis exists (2 loose) and loads; its channel handling by the engine was not inspected.

### Wwise Opus (`0x3041`) — `Audio/WwiseOpus.cs`
Verified by decoding all 571 loose and 21,166 embedded files with 0 failures and exact declared lengths for the loose ones. `fmt` size 0x24: samplesPerPacket (960), channel config, total samples, packet count, pre-skip (312),
version, mapping family. A `seek` chunk holds one u16 per packet size; the data chunk has no framing. libopus family-1 stream layouts (quad = two coupled streams,
5.1 = two coupled plus two mono, 3ch = coupled pair plus mono), remapped to WAV order. LFE and centre positions were checked from the data; 3 and 4 channel orders follow the libopus standard (not checked from data).
483 bank files are truncated prefetch heads (they decode with `allowTruncated`). 362 bank Opus files carry loop points (smpl); loop values were not checked.

### Wwise PTADPCM (`0x8311`) — `Audio/WwisePtadpcm.cs`
All 69 files are in `fx_haptic.bnk`, stereo, 2000 Hz (haptic effects), blockAlign 0x48 (0x24 per channel). Frame: s16 hist2, s16 hist1, u8 step index, then 4-bit samples (low nibble first). **No independent decoder was available**: correctness
rests on a port of vgmstream plus plausibility checks (zero-crossing rate, smooth continuity across frame boundaries). The 0x104-byte frame size is implemented but never exercised.

## CR2W property values (typed reader) — `CR2W/Cr2wFile.cs`, `CR2W/Cr2wValue.cs`
Verified: `Cr2wReader.ReadChunk` parses **every** chunk of all 26,496 `.w2mesh`, 1,230 `.w2mi`, 678 `.w2mg` and 24,098 `.w2ent` (1,131,000 chunks in the entities) with 0 failures and exact length consumption
(`Tw3.Tool cr2w-sweep <ext>`).
- Tables: imports are 8 bytes each (u32 string offset, u16 class name, u16 flags); buffers are 24 bytes each (u32 flags, u32 index, u32 offset, u32 disk size, u32 memory size, u32 crc).
- A **struct** (and a chunk body) is one leading byte, a property list and a `u16 0` terminator. Properties with default values are omitted. Vector, Box and similar are plain structs (X/Y/Z/W float properties).
- **Array** `array:N,M,<element type>`: u32 count, then the elements (struct elements again start with the leading byte). `N,M` are not counts.
- **Handle** `handle:X` i32: negative = import `-h` (1-based), positive = chunk `h-1` of the same file. **Soft handle** `soft:X`: u16, 1-based import index, 0 = none. `ptr:X`: i32 chunk reference.
- **Enum** `E...`: one u16 name index; a flag set (`EDrawableFlags`, `ELightChannel`, ...) is a list of name indices ended by `u16 0`. Custom enums without the E prefix are a single name index too. `CName`: u16 name index.
- **String**: first byte bit 7 = 8-bit characters (clear = UTF-16), bit 6 = a second length byte follows (7 more bits), low 6 bits = length. Every String in the entity sweep fits (UTF-16 never occurs there, so that branch is unexercised).
- `CGUID` 16 bytes; `IdTag` flag byte + GUID; `EntityHandle` 2 bytes + GUID (the two bytes are unexplained); `LocalizedString` u32 id; `TagList` u8 count + name indices;
  `EngineTransform` flag byte (1 translation, 2 rotation, 4 scale) then 3 floats per part present; `SharedDataBuffer` u32 length + bytes (an embedded CR2W file); `DeferredDataBuffer` u16, a 1-based index into the buffer table.
- `CPhysicalCollision`: u32 (always 2), u8 count, that many name indices, two u64 masks. Fits all 360 occurrences; meaning unknown.
- **Not decoded:** `SAppearanceAttachment` arrays (4,814 occurrences in `CAppearanceComponent`): elements are property lists with extra bytes between them that were not worked out. Left as raw bytes.
- A `CMaterialInstance` chunk is followed by a parameter list (read by `ReadParameters`): u32 count, then entries of u32 size (counting itself), u16 name, u16 type, value.

## .w2mesh (CMesh), static meshes — `Formats/W2Mesh.cs`
Verified on all 26,496 files (`Tw3.Tool mesh-sweep`): 19,674 non-skinned meshes with real geometry pass every check (streams inside the vertex buffer, indices inside the index buffer and below the chunk's vertex count, finite positions, buffer size equal to the buffer table entry);
the rest are 6,730 skinned (next section), 92 with no geometry at all (`cookedData` has no `renderChunks`), and about 4,300 position-only proxies (shadow and merged-collision meshes, which load as plain geometry).
The geometry of three meshes (building, fountain, hanging corpse) was also rendered offline (`mesh-png`) and looks right.
- Properties: `materials` (handles), `boundingBox`, `chunks` (SMeshChunkPacked: materialID, numVertices, numIndices, firstVertex, firstIndex; defaults omitted), `cookedData` (SMeshCookedData).
- `cookedData`: `renderLODs` (floats, distance in metres where each LOD starts), `renderChunks` (byte array, below), `renderBuffer` (deferred buffer index), `quantizationScale`/`quantizationOffset` (equal to the bounding box size and minimum),
  `vertexBufferSize`, `indexBufferOffset`, `indexBufferSize`.
- The geometry lives in the separate bundle file `<mesh path>.<buffer index>.buffer` (for example `...gen_ground_box.w2mesh.1.buffer`), size equal to the buffer table's memory size. Vertex data first, then (offset `indexBufferOffset`, 256-byte aligned) u16 indices.
- **renderChunks:** one 37-byte entry per render chunk, then one extra byte. Some meshes have a one-byte entry count in front (framing is recognised by the array length). Entry:
  `+0 LOD bit mask (bit n = LOD n), +1 u8 (2), +2/+6/+10 u32 byte offsets of the position, UV and normal/tangent streams in the vertex buffer, +14 8 zero bytes, +22 u8, +23 u32 byte offset of this chunk's indices (relative to indexBufferOffset), +27 u8 (0x1D), +28 u16 vertex count, +30 u32 index count, +34 u8 material id, +35 u16 big-endian flags (0x2721/0x2727 normal chunks)`.
  The first `chunks`-count entries are the drawable chunks (their counts equal the `chunks` array); entries after them have only the position stream (offsets 1 and 2 are zero) and are shadow-only duplicates (flags 0x0002/0x0004). A few chunks have 0 vertices.
- **Streams per chunk (all offsets 16-byte aligned):** positions 8 bytes per vertex = 4 x u16, `value / 65535 * scale + offset` (w unused); UVs 4 bytes per vertex = two half floats; normal and tangent 8 bytes per vertex = two u32, each 10:10:10:2 (x bits 0-9, y 10-19, z 20-29, mapped `v / 1023 * 2 - 1`).
  Indices are u16 and **relative to the chunk's first vertex**; a chunk's triangles are indexed from 0. Units are metres, Z up.
- **Winding (measured):** `cross( p1 - p0, p2 - p0 )` points *against* the stored vertex normals on 56.5 million triangles and with them on 72 thousand, so triangles are clockwise when seen from the front in a right-handed frame.
- **Normals:** in about 2,800 meshes some vertices have a zero normal word (e.g. `0x5FF7FDFF`) with an odd second word, and 258 of those meshes reference such vertices from indices, so they are not just unused. The reader rebuilds those normals from the surrounding triangles
  (`MeshGeometry.RepairedNormals`); why the data is zero there is unknown.
- **Skinned meshes**: see the next section.
- Materials: the mesh's `materials` array holds chunk handles to `CMaterialInstance` chunks inside the file (or imports of a `.w2mi`). Across all meshes: 39,233 instances; base materials are the `engine\materials\graphs\pbr_*.w2mg` family and some `.w2mi` files;
  the parameters seen most are `Diffuse` and `Normal` (texture handles), `SpecularColor`, `RSpecBase`, `RSpecScale`, `Translucency`, `TintMask`, `DetailNormal`, `DetailTile` (`Tw3.Tool mat-sweep .w2mesh`).

## .w2mesh skinned meshes — `Formats/W2Mesh.cs`, `Tw3.Tool skin-sweep`, `skin-probe <path>`
Meshes whose `chunks` carry `vertexType` / `numBonesPerVertex` take a separate path in `W2Mesh.Parse` (6,730 files). Layout worked out on `ag_01_ma__body_bandage_left.w2mesh` and then swept over all of them.
**Verified by running code (`skin-sweep`, 6,703 meshes, 22,633 chunks, 36 million vertices):** the entry table agrees with the packed `chunks` table (vertex count, index count, material) for every chunk; the position, UV and normal streams fit their buffers;
all indices are below the vertex count; every bone id of a vertex with non-zero weight is below the mesh's bone count; raw weights sum to at most 255; and a mesh's inverse bind matrices agree with its own `bonePositions` (below).
Skinned geometry was also rendered (`mesh-png`: Geralt's head, a cow) and looks right.
- **renderChunks:** a one-byte entry count, then 37-byte entries (no trailing byte), which differs from the static layout: `+0 u8 (3 in nearly every chunk, meaning unknown), +1/+5/+9/+13 u32 offsets of four streams, +21 vertex format id, +22 u32 index byte offset, +27 u16 vertex count, +29 u32 index count, +33 u8 material id, +34 u16 big-endian flags, +36 LOD mask (1, 2, 4, 8)`.
  **The LOD mask is the last byte, not byte 0.** Found because Geralt's head drew two coincident shells: the second chunk (material `skin__face___lod`, 978 triangles vs 4,040) has the same bounding box as the first to within 2 mm, and its vertices lie within 1 mm of the first chunk's surface; the same holds for the cow and a forearm piece. Each LOD is a whole lower-detail copy, stored as separate chunks.
  With byte 36 as the mask the patterns match `renderLODs` for 6,600 of 6,703 skinned meshes (3 declared LODs with masks 1,2,4 in 3,152; 2 with masks 1,2 in 1,669; 1 with mask 1 in 1,724; 4 with 1,2,4,8 in 143). About 20 meshes are irregular (a declared LOD with no chunks, a mask of 0), and in 427 a LOD's bounding box differs from LOD 0's by more than 10% (a lower LOD drops parts, as the static building's last LOD does).
  Format id: 5 = skinned with a fourth stream, 4 = skinned without one (offset 0), 3 or 2 = plain chunk with 8-byte positions (a skinned mesh can mix skinned and plain chunks; 152 plain chunks exist). Entries past the packed table are position-only shadow entries (38).
- **Streams (16-byte aligned starts):** stream 0 is **16 bytes per vertex** for skinned chunks: 4 x u16 position as in static meshes (same quantization box), then **4 bone ids (u8) and 4 weights (u8, sum about 255)**; plain chunks keep 8-byte positions.
  Stream 1 UVs (2 half floats), stream 2 normal and tangent (10:10:10:2, as static), stream 3 (when present) 8 bytes per vertex whose meaning is unknown (looks like a colour plus a second UV). Chunks may share streams or indices with another chunk
  (164 chunks reuse another chunk's indices, e.g. the beard meshes where variants share UVs), so offsets are not always ascending.
- **Bone data after the CMesh properties (the "trailer"):** found by scanning from the end: four blocks, each a **compressed-int count** (bit 6 of the first byte = a second byte follows, so 81 reads `51 01`) and then the data:
  names (u16 name-table indices, one per bone), **inverse bind matrices** (16 floats per bone, row-vector convention, translation in the last row), one float per bone (meaning unknown), and a u32 per entry (the last block can hold fewer entries than bones; meaning unknown).
  The bone count is `cookedData.bonePositions` (up to 251). The bone ids in the vertices index these arrays. **Check that holds across the sweep:** applying a bone's inverse bind to its `bonePositions` entry gives the origin within 2 cm for all but 22 meshes (monsters; cause not found).
- **Odd cases (counted, not understood):** 11 meshes have skinned chunks but no bone list (the bone ids then point into some external list); 53 meshes list a bone name more than once, and for 77 repeated names (seen in the cow: `r_horse` at bones 0 and 45) the entries have different inverse binds, so look bones up by index, not by name;
  16 meshes have vertices more than 5 cm outside their bounding box (wyvern and similar); 92 files have no geometry at all.
- **Not done:** the 8-byte stream 3 and the meaning of the two trailing blocks; whether `numBonesPerVertex` < 4 ever means fewer than four slots are used (weights of unused slots are 0, so reading all four is safe).

## .w2rig (CSkeleton) — `Formats/W2Rig.cs`, `Tw3.Tool rig-sweep`, `rig-match`
`bones` (array of `SSkeletonBone`: `name` String and `nameAsCName`), `parentIndices` (Int16, -1 for the root), and after the properties **one 48-byte local bind transform per bone**: translation (3 floats + pad), rotation quaternion (x y z w), scale (3 floats + pad).
**Verified by running code:** all 417 rigs parse with the trailer exactly `bones x 48` bytes; every parent index precedes its child (and is below the bone's own index); the first bone is a root; scales are within 1.2% of 1; 19,915 bones in total (largest 316).
One rig (`characters/base_entities/bat_base/bat_base.w2rig`) has a non-finite value in a bind transform (not looked into; may be a quaternion w of NaN).
**Independent check (`rig-match`):** composing the local transforms (scale, rotation, translation, then the parent) gives a model-space bind pose whose inverse equals the inverse bind matrices stored in skinned meshes to within 1 cm for 4,226 of 6,692 skinned meshes (against any rig that contains all of the mesh's bone names).
The rest did not match: 1,321 meshes have no rig containing all their bone names, and 1,145 matched a rig by names only and disagreed (273 heads and beards, 649 other, 145 monsters, 78 animals). The likely cause is picking the wrong rig among several with the same bone names, but that was not checked.

## Material graphs (.w2mg) and what can and cannot be decoded
- **A cooked graph is only a parameter list.** Across all 678 `.w2mg`, the chunk types are `CMaterialGraph` (678), `CMaterialParameterScalar` (3,634), `...Texture` (1,283), `...Vector` (955), `...Color` (612), `...Cube` (58), `...TextureArray` (34): there are no node blocks, so the shading expression (including opacity) is not in these files (`Tw3.Tool graph-props`).
- Top-level `CMaterialGraph` flags (defaults omitted): `blendMode` (`RBM_Addtive` in 271 graphs, `RBM_AlphaBlend` in 234; the game's spelling, no value means opaque), `isTwoSided` (231), `isMasked` (136), `canOverrideMasked` (671), `isEmissive`, `isAccumulativelyRefracted`, `sortGroup`, `paramMask`, `pixelParamBlockSize`. A `CMaterialInstance` can carry `enableMask` (2,892 mesh instances), which turns alpha test on where the graph allows (`mat-sweep`).
- **Opacity is not recoverable from the data files.** The compiled shaders are in `content0\shaderdx12_0.cache` (361 MB, zlib blocks), `staticshaderDx12_0.cache` and `psodx12.cache`: DXIL containers (shader model 6) with all names stripped (no parameter names, no constant-buffer reflection, no graph names found), so tying a shader's constants to material parameters would mean decompiling DXIL by hand, keyed by an unknown graph hash. `bin\x64_dx12\shaders.hlsl` is an unrelated Microsoft sample.
- **Shader cache containers (decoded by a subagent with a whole-file parser, `Tw3.Tool shader-cache-list/-extract/-dump`; all three commands exit 0):** none of the files has a header.
  `staticshaderDx12_0.cache` (10.8 MB): 940 entries back to back, each `key[16]`, `u32 payloadLen`, `u64 dxbcLen`, the DXBC blob, then an extra section starting with `RPMC` (entry size 20 + payloadLen), then a 28-byte footer (`u32 count`, `hash[16]`, `'RDHS'`, `u32 5`).
  `shaderdx12_0.cache` (361.5 MB): 44,828 entries, each `key[8]`, `u8 method` (1), `u32 usize`, `u32 csize`, a zlib stream (`78 DA`) of csize bytes (entry size 17 + csize); the inflated payload is `u64 dxbcLen`, the DXBC blob, an `RPMC` section. 112 entries are 24-byte stubs without a shader. After the entries comes a 110,779,292-byte metadata region (structured: hashes, material graph paths such as `fx\quest\q210\light_beam\q210_crystal_m.w2mg`, sampler names; **being decoded**) and a 200-byte footer with the entry count. `shaderDx12_0.cachecutted` is the same container with the same keys and most payloads emptied (3,787 of 44,828 keep a shader). `psodx12.cache` is not decoded.
  Every blob starts with `DXBC` with a matching total-size field; `dxc -dumpbin` disassembled 120 sampled blobs without a failure (names stripped, entry points `vs_main`/`ps_main`/`cs_main`). Shader counts by DXIL stage, static / full: PS 334 / 8,136, VS 339 / 30,890, CS 222 / 1,056, library 24 / 4,612, a handful of GS/HS/DS; shader models 6_3 and 6_6. What the `RPMC` section holds is not decoded.
- **Graph trailer (decoded by a subagent, verified on 678 of 678 graphs):** the bytes after a `CMaterialGraph` chunk's properties are `[varint nPixel] nPixel x (type u8, offset u8, nameIdx u16) [varint nVertex] nVertex x (same 4 bytes) [u32 0]`. The varint keeps its value in the low 6 bits, bit 6 means a second byte follows and bit 7 is a sign flag (an empty array is `0x80`). Type: 1 texture (8 bytes), 2 color (4), 3 cube (8), 4 vector (16), 5 scalar (4), 8 texture array (8). `nameIdx` indexes the file's name table and equals the `parameterName` of the k-th entry of `pixelParameterBlocks` (or `vertexParameterBlocks`); offsets ascend, each type's size matches the gap to the next, and last offset + size = `pixelParamBlockSize`. So the trailer is the constant-buffer layout: a parameter name maps to a byte offset in the material's constant block. It holds no shader identifier.
- **How the game finds a graph's shaders (decoded by a subagent from `shaderdx12_0.cache`'s metadata region; partly verified):** a lookup table, not a computed key. Records (found through the graph path strings, 357,040 of them, 658 graph paths; 550 of the 678 bundle graphs have some) are `[u32 tag][u32 id][u64 A][u64 B][len byte 0x80|n][path][u32 tag][u64 VSkey][u64 PSkey or 0]` with `id` = FNV-1a 32 of the lowercase, backslash path, `B` a constant, `A` opaque, VS and PS keys always present in the dynamic cache (PS key 0 for passes without a pixel shader). `tag` is a bitmask: the low byte is the technique or pass, higher bits are permutation flags (meaning not decoded yet). The keys are content hashes shared between graphs; no function computing them was found (FNV, Murmur, xxHash, CRC, MD5, SHA tried on many inputs). The name-table hash (CName) is FNV-1a 32 (`CMaterialGraph` = 5B353D8F).
- **Metadata region fully decoded (subagent, `Tw3.Tool shader-meta-verify` tiles it exactly: 438,220 records = all 110,779,292 bytes; every one of 827,840 key references resolves; all 44,828 entries are referenced):** record = `u32 tag | u32 graphId | u64 permHash | u64 pathConst | str path | u32 tag (repeat) | u64 keys[9] | u32 nA | nA x 32 bytes | u32 nB | nB x 32 bytes | list1 | list2`. `str` is the CR2W compressed length (`0xAC` = 44) then ASCII; a list is `u32 count` then `count x (u8 len, name, u8 slot)`. `graphId` = FNV-1a 32 of the lowercase backslash path, `pathConst` = EF2CA97B9AADAD33, `permHash` is opaque. 800 graph paths (the bundles' 678 plus dlc and cutscene ones), 4,096 distinct tags.
  `keys[]` slots: 0 vertex shader (all records), 1 pixel (334,548), 2 geometry (56), 3 hull (168), 4 domain (168), 5 compute, 6 and 7 raytracing libraries, 8 stub. Keys are 8 bytes in file byte order, as listed by `shader-cache-list`.
  `list2` is the pixel parameter list (name -> slot): textures and constants are numbered separately; a texture slot is the `tN` register (sampled with `s0`), a constant slot is a 16-byte register row of the material constant buffer `cb4` (`list1` is the same for vertex parameters). This is **not** the `pixelParamBlockSize` offset layout of the graph trailer (one register per constant, e.g. pbr_std: 8 constants, `cb4` 116 bytes). Parameters that a graph does not declare are not read by its shaders.
  `tag`: the low nibble is the pass (judged from the pixel shader's render-target count, a reading rather than a proven enum): 0x1 forward/transparent main (1-2 targets), 0x2 depth or shadow without a pixel shader, 0x3 depth or shadow with discard (0 targets), 0x5 deferred GBuffer (3-4 targets), 0x6 distortion, 0xB compute/raytracing; tags 0x21, 0x28 and 0x29 share the forward main shaders. High bits (judged from vertex input signatures): 0x10 skinned (blend indices and weights), 0x2000 instanced, 0x100/0x400/0x800/0x1000 instancing data, 0x20/0x40/0x80 vertex layout; 0x4000, 0x8000, 0x20000-0x80000 unexplained.
  **DXIL read for two graphs (`dxc -dumpbin`, traced by which constant rows each output depends on):** `pbr_std` GBuffer pixel shader (tag 0x25): 4 render targets; T0.rgb from Diffuse, Normal and rows for wetness_switch, VarianceColor, VarianceOffset; T0.w from Translucency; T2 from SpecularColor, RSpecScale, RSpecBase; T2.w from ShadowGradient. `transparent_reflective` forward pixel shader (tag 0x21): 2 targets, SV_Target0.w a constant 0.05, **SV_Target1.w is the opacity and depends only on the graph's Depth, FadeinDistance and FadeoutDistance (rows 9 to 11), the scene depth texture and a few global constants: a depth fade. The instance's `Transparency` value is not read by this graph at all.** The exact alpha math was not decoded yet.
- **Opacity expressions recovered from the compiled pixel shaders (subagent, `Tw3.Tool shader-alpha <graph substring> [tagHex]`, `shader-alpha-sweep`, `shader-alpha-verify`; uses `dxc -dumpbin` on the forward pixel shader, tag 0x21, and a symbolic tracer):** 505 graphs have a blend mode (234 alpha, 271 additive) but only **120 are imported by meshes** (56 alpha, 64 additive; 606 meshes); all 120 were traced without failure. Additive graphs write a constant alpha of 0, so only their colour matters. `cb4` row N is the pixel parameter with slot N, `tN` the texture parameter with slot N.
  Checks run on 10 shaders (transparent_reflective, transparent_lit_vert, m_river_vertex_offset, m_fake_light_volume, q402_fog_ground, emisive, m_waterfall_mesh_2, pbr_voal, alpha_standard, ghost_over): a straight-line interpreter of the parsed IR (branches and phis) against the simplified expressions gave max relative error 4e-6 on all traced values and 2e-7 on outputs, and the expression's leaves were a subset of the plain reachability set on all 8 non-constant alphas. Limit: the interpreter and the folding share one arithmetic function, so instruction semantics such as `sat` or `rsqrt` rounding are not independently checked.
  Water (`transparent_reflective`, 41 meshes): `alpha = sat( sat( Depth * (sceneZ - pixelZ) ) * pow( dot( V, N ), 0.3 ) * (1 - sat( (dist - FadeinDistance) / (FadeoutDistance - FadeinDistance) )) * G )` in SV_Target1.w (SV_Target0.w is 0.05); the instance's `Transparency` is never read. Rivers (`m_river_vertex_offset` variants, 67 meshes): `sat( soft_alpha * (sceneZ - pixelZ) ) * G`, the `fx/environment/rivers` one times a foam term. `glow_plane_shader` (8): `G`. `m_world_transparency` (5): `opacity * G`. `alpha_standard`, `m_fake_light_volume`, `q402_fog_ground`, waterfalls, `pbr_voal` (fresnel) and others combine soft depth, distance fades, textures, fresnel, noise and time. `transparent_lit` (88 meshes) is a lit reflective glass with a long expression (shadow map, many globals). The two top additive graphs `ghost_over` (90 + 30 + 9) have colour expressions of about 10,000 nodes.
  `G` = `global(cb2[2].w)` is a per-draw opacity multiplier (**assumed** from where it appears; 118 of 120 graphs multiply by it); `cb0[0].x` looks like time (**assumed**); texture `t15` plus `cb12[21..22]` is scene depth linearisation (**assumed**). 37 of the 120 graphs need scene depth, 27 time, 49 read a material texture in the alpha, 7 use parameters only. Full per-graph expressions are in the scratchpad (`alpha_sweep.txt`, `alpha_sweep_full.txt`), not in the repo.
  The mount reproduces the water, the three river graphs, `glow_plane_shader` and `m_world_transparency` through knobs of `tw3_standard` (about 121 of the 606 meshes with blended graphs); all other blended graphs still use the Opacity-or-diffuse-alpha guess. Soft depth uses the engine's `Depth::GetLinear`; interpolant meanings (TEXCOORDn) were not traced through the vertex shaders.
- **The parameters are graph-specific gains, not fractions** (`blend-instances` over mesh instances whose base graph is blended): `Transparency` 0.2 to 20 (median 10), `soft_alpha` 0.1 to 64, `alpha_multiplier` 0.5 to 250, `Opacity` 0 to 1 (median 0.6, 88 instances); and 325 of 631 blended instances (51%) have no diffuse-like texture, so their look comes entirely from the graph's shader.
  The mount therefore uses only an `Opacity` parameter, else the diffuse alpha when there is a texture, else a flat 0.5, and says so in the code. This is a guess, not a decode.

## .w2anims (animation sets) — `Formats/W2Anims.cs`, `Tw3.Tool anim-probe`, `anim-sweep`, `anim-verify`
**Keyframes are decoded for 25,303 of 25,305 animations** (subagent; the numbers below were reproduced by running `anim-verify` over all 449 sets). API: `W2Anims.Parse( bytes )` lists animations (name, fps, duration, frame and bone counts); `W2Animation.Decode( Func<int, byte[]> readDeferredBuffer )` returns per-bone key arrays with times (position, orientation, scale, plus `FloatTracks` for facial weights) and `Sample( bone, time )` / `Resample()`; the delegate receives the buffer file number n of `<set path>.<n>.buffer`.
- **Data bytes:** the inline `data` array followed directly by the deferred buffer is ONE address space, and track addresses (`dataAddr`; `dataAddrFallback` is ignored, meaning unknown) index into it. Bone tracks and the buffer's `tracks` array (float tracks) share it. Verified: the union of all track address ranges covers the data exactly in 25,304 of 25,305 buffers (one has 6 uncovered bytes), and in 11,813 buffers tracks share bytes (deduplicated).
- **Position and scale `compression`:** 0 = three float32 (12 bytes), 1 = three 24-bit values (9 bytes: the top three bytes of a float32), 2 = three 16-bit values (6 bytes: the top half of a float32, i.e. bfloat16; scale 0x3F80 = 1.0).
- **Orientation:** an absent `orientationCompressionMethod` means 4 x u16 (x y z w) each `(v - 32768) / 32768`, 8 bytes per key (the name `PackIn64bitsW` is inferred, the file never says it). `ABOCM_PackIn48bitsW`: 6 bytes read as a most-significant-bit-first stream of four 12-bit fields (x y z w), each `(v - 2048) / 2048`. `ABOCM_AsFloat_XYZSignedWInLastBit`: x, y, z stored like a position of that `compression`, w = sqrt( 1 - x² - y² - z² ), negated when the lowest bit of the stored z value is set. Quaternion order is x y z w and not conjugated.
- **Key times:** key i is at `min( i * dt, duration )` with the track's own `dt`; single-key tracks are constant. Of 1,440,784 multi-key tracks, 1,410,625 have ceil( duration / dt ) + 1 keys, 22,836 have the animation's frame count, 7,323 round or floor + 1, none other.
- **Numeric checks (all run over the whole install):** 121,168,139 raw quaternions, 99.9957% within 1% of unit length; median key-to-key rotation step 0.28 degrees (p99 13.65); looping animations' first vs last key median 0.00 degrees (p90 0.16) over 114,451 tracks; the z-bit sign rule gives mean step 0.038 rad against 0.57 for the x or y bit and 0.054 for an always-positive w. Against the rig's bind pose (the set names no rig, so the best same-bone-count rig is used): single-key position within 2 cm 88-90% (chance about 25%), scale within 0.05 100%, single-key orientation within 11.5 degrees about 58-60% for the 48 and 64-bit forms (chance 28-34%).
- **Open issues:** (1) **395 of 2,089,200 orientation tracks decode to garbage** (length near 0 or 2); all are streamable bones (index 35 and up) of a few animations in five sets (`man_crossbow`, `man_longsword`, `man_geralt_sword`, `woman_ciri_sword`, `ciri_scabbards`); the bytes look like small values, cause unknown. (2) **228 tracks have no data:** bones 35 and up of the two `man_ger_crawl_finish*` animations in `geralt_finishers.w2anims` (`ABSO_PartiallyStreamable`, no deferred buffer); the streamed part is not in `content0\bundles`, so `Decode` throws for them. (3) Position `compression` 1 (24-bit) agrees with the bind pose far less often than the other modes (31% single-key within 2 cm against 88-90%; plausible-value rate 94.5% in this byte order against 8% reversed): the byte order looks right but this mode is the least certain. (4) The `AsFloat` sign rule is only tested for compression 0; compression 1 and 2 are assumed to match. (5) Interpolation (linear for position and scale, slerp for rotation) is the usual choice and not verified. (6) `nonStreamableBones` and `dataAddrFallback` semantics are unknown.

**Container (first seen on `gameplay/switch_mechanism/templates/interaction_switches/button_animset.w2anims` with `Tw3.Tool anim-probe`):**
- `CSkeletalAnimationSet` (`animations` = pointers to `CSkeletalAnimationSetEntry`) -> entry (`animation` pointer) -> `CSkeletalAnimation` (`name` CName, `framesPerSecond`, `duration`, `animBuffer` pointer) -> `CAnimationBufferBitwiseCompressed`. A chunk pointer value is the chunk index plus one.
- `CAnimationBufferBitwiseCompressed`: `version` (2), `bones` (one track per bone, each with `position`, `orientation`, `scale` of type `SAnimationBufferBitwiseCompressedData`: `dt`, `compression`, `numFrames`, `dataAddr`, `dataAddrFallback`; zeros omitted), `data` (inline bytes) or `deferredData` (buffer index; the bytes then live in `<set>.w2anims.<n>.buffer`), `orientationCompressionMethod` (`ABOCM_PackIn48bitsW` here), `duration`, `numFrames`, `dt`, `nonStreamableBones`.
- In that file's first animation: 2 bone tracks of 1 frame each, every track 6 bytes in the inline data (addresses 0, 6, 12, 18, 24; a scale track address is shared between bones): see the layouts above for what the bytes mean.

**Sweep over all 449 sets (`Tw3.Tool anim-sweep`, 0 parse failures):** 25,305 `CAnimationBufferBitwiseCompressed` buffers (the only animation buffer type); `version` 2 in 23,416, 1 in 1,883, 0 in 6; orientation method `ABOCM_PackIn48bitsW` 16,743, `ABOCM_AsFloat_XYZSignedWInLastBit` 1,027, field absent (default, name unknown) 7,535; data stored in a deferred buffer in 22,330 and inline in 2,975.
Track tallies (position / orientation / scale): `compression` 2 / 0 / 2 is the commonest (1.6M of 2.1M position tracks, 2.08M of 2.13M orientation tracks, 2.02M of 2.09M scale tracks), with other modes 0 and 1 present for position (460k, 27.8k), scale (413, 66k) and orientation (2 in 7.4k, 1 in 38). Frame counts: 1 frame for 1.76M position, 0.98M orientation, 2.09M scale tracks; 9 or more for 329k position and 1.09M orientation tracks.

## Not yet verified (research leads for later phases)
These come from a literature survey, not from this repository's tests, and the bundle header research in the same survey was initially misread once, so **check each against real files before building on it**.
- `.w2mi`/`.w2mg` material graph semantics (the static and skinned mesh layouts are verified above).
- `.w2anims` (bitwise-compressed per-bone streams, 48-bit packed quaternions), `.w2ent` appearances and attachments (the property tree reads; its meaning is unverified).
- `.w2w` worlds, `.w2l` layers, `.w2ter` terrain tiles (16-bit heightmaps, control maps), foliage (`.srt` SpeedTree), `collision.cache` (`CC3W` v11, PhysX cooked blobs), `.w3strings` (`RTSW`, XOR keyed), `enpc.w3speech` (`CPSW`).
- `metadata.store` v7 (hash to bundle index) is not needed: the bundle TOCs give everything.
