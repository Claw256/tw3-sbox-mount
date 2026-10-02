# Third-party code, data and references

The mount reads the player's own Witcher 3 install. No game assets are stored in this repository or redistributed.
Everything below was checked against the real files before it was relied on.

## Included in the repository

| What | Where | Licence | Notes |
|---|---|---|---|
| **Concentus** v2.2.2 (C# Opus decoder), decoder-only subset | `Tw3.Core/ThirdParty/Concentus/` (licence in `LICENSE.txt` there) | BSD-3-style (Xiph.Org, Skype, CSIRO, Microsoft, others) | Native interop, encoder and resampler removed. Source: github.com/lostromb/concentus, commit `3885c4e46513ef0fc81fca100189e54f1714c6ca`. Every vendored file starts with `#nullable disable` and a `#pragma warning disable`. |
| **packed_codebooks_aoTuV_603.bin**, **packed_codebooks.bin** | `Tw3.Core/Audio/` | BSD-3-Clause, `Tw3.Core/Audio/LICENSE-ww2ogg.txt` | From the ww2ogg project (github.com/hcs64/ww2ogg). Wwise strips Vorbis codebooks into this shared library. Only the aoTuV one is used (embedded in the mount as a resource); all 863 + 4,264 Vorbis files in the game use it. The other is kept for reference. |
| **WwiseVorbis.cs / CodebookLibrary.cs** | `Tw3.Core/Audio/` | Derived from ww2ogg (BSD-3-Clause) | A C# port of ww2ogg's conversion method: Copyright (c) 2002 Xiph.org Foundation, (c) 2009-2016 Adam Gashlin. Differences from ww2ogg: real granule positions are computed instead of needing a separate revorb pass; only external codebooks and stripped setup headers are supported. |
| **WwisePtadpcm.cs** | `Tw3.Core/Audio/` | Derived from vgmstream (ISC), `Tw3.Core/Audio/LICENSE-vgmstream.txt` | Decoder and step table ported from vgmstream `src/coding/ptadpcm_decoder.c` and `src/meta/wwise.c`. The licence notice must stay with it. |

## Read as references only (nothing copied)

| Source | Licence | Used for |
|---|---|---|
| github.com/Systemcluster/w3edit, `w3edit-formats.md` | BSD-2-Clause | The container layouts of bundles, `metadata.store` and `texture.cache`. The bundle header description in it was right; the entry layouts were verified here by hex dump. |
| github.com/WolvenKit/WolvenKit-7 | GPL-3.0 | The shape of a `CBitmapTexture` chunk (property list then a mip/resident trailer). The remastered files differ slightly, so the real layout was re-derived from bytes. **Do not copy code from it.** |
| github.com/dingdio/Witcher3-Blender-Tools | GPL-3.0 | Surveyed for the existence of formats and difficulty (meshes, terrain, animations). **Do not copy code from it.** |
| github.com/JLouis-B/RedTools | no licence file | Vertex layout and animation notes. Reference only. |
| github.com/vgmstream/vgmstream | ISC | Wwise Opus and PTADPCM container layouts (and the PTADPCM port above). |
| s&box public source (`sbox-public`) | the engine's licence | API reference for the mount system only. The mount is compiled against the installed engine DLLs, not this source. |

## Licensing rule for this project

The mount is **clean-room from format specs**: write new C# from verified layouts. GPL code is reading material, never a source of copied code. Anything ported from a permissively licensed project keeps that project's notice (see above).
