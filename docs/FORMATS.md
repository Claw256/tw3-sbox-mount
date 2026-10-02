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
the rest are 6,730 skinned (skipped, phase 5), 92 with no geometry at all (`cookedData` has no `renderChunks`), and about 4,300 position-only proxies (shadow and merged-collision meshes, which load as plain geometry).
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
- **Skinned meshes** (chunks with `vertexType`, `numBonesPerVertex`, `bonePositions`) use a different entry layout and are not decoded yet.
- Materials: the mesh's `materials` array holds chunk handles to `CMaterialInstance` chunks inside the file (or imports of a `.w2mi`). Across all meshes: 39,233 instances; base materials are the `engine\materials\graphs\pbr_*.w2mg` family and some `.w2mi` files;
  the parameters seen most are `Diffuse` and `Normal` (texture handles), `SpecularColor`, `RSpecBase`, `RSpecScale`, `Translucency`, `TintMask`, `DetailNormal`, `DetailTile` (`Tw3.Tool mat-sweep .w2mesh`).

## Not yet verified (research leads for later phases)
These come from a literature survey, not from this repository's tests, and the bundle header research in the same survey was initially misread once, so **check each against real files before building on it**.
- `.w2mesh` skinned meshes (bone ids and weights, the extra vertex stream), `.w2mi`/`.w2mg` material graph semantics: see above for the static-mesh layout that is verified.
- `.w2rig`, `.w2anims` (bitwise-compressed per-bone streams, 48-bit packed quaternions), `.w2ent` appearances and attachments (the property tree reads; its meaning is unverified).
- `.w2w` worlds, `.w2l` layers, `.w2ter` terrain tiles (16-bit heightmaps, control maps), foliage (`.srt` SpeedTree), `collision.cache` (`CC3W` v11, PhysX cooked blobs), `.w3strings` (`RTSW`, XOR keyed), `enpc.w3speech` (`CPSW`).
- `metadata.store` v7 (hash to bundle index) is not needed: the bundle TOCs give everything.
