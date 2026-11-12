# Animation decode gaps: findings (workstream S2)

Merged into the repo (produced in the workstream's private copy `C:\Users\Rexami\AppData\Local\Temp\s2_work`, whose `out\` holds the before/after sweep outputs). Owned files: `Tw3.Core/Formats/W2Anims.cs`, `Tw3.Tool/AnimProbe.cs`, `Tw3.Tool/SkelCheck.cs`.
Baseline output of the unmodified decoder: `out/verify_before.txt` (anim-verify, 58 s). Original W2Anims.cs kept as `out/W2Anims.orig.cs`.

## Established by running code (root causes)

### Gap 1: "395 bad orientation tracks" (now 418 tracks with a raw key length off by >1%, 2,089,482 orientation tracks in total)
Classified by `anim-bad` (out/bad_list2.txt) and `anim-junk`:
1. **~400 tracks, 9 animations, all `version` 1, all in man_crossbow (6), man_longsword (2: kick_lp, kick_rp), man_geralt_sword (1: temp_..._taunt_6_left): the deferred buffer is not track data.**
   - The buffer sizes are right (the track table needs exactly the buffer's bytes, checked per animation with `anim-bufmap`: no mismatch in the whole crossbow set, buffer index = `Buffers[deferredData-1].Index` is right), but the CONTENT is junk: 3 buffers are 100% zero bytes (kick_lp, kick_rp, taunt_6), 5 start with serialized CR2W property records (u16 name, u16 type, u32 size, value: a `dataAddr`/`dataAddrFallback`/`dt`/`compression`/`numFrames` struct repeated with period 188 bytes, addresses that exceed the animation's own size, so they are stale records of other tracks), 1 (lookat_down_to_up_rp) is random-looking data mixed with such records.
   - Not a different packing: shifting the addresses, big-endian 24-bit, and other buffers of the set were tried (no shift gives unit quaternions; the buffer sized correctly is the one referenced).
   - **`fallbackData` is the answer for them**: every buffer has a `fallbackData` byte array (618..708 bytes for a 94-bone rig = one pos+ori key (6+6 bytes) per streamable track); `dataAddrFallback` indexes the address space [inline data | fallbackData] (fallback addresses start at the inline length). Decoding the first orientation key of each streamed track at `dataAddrFallback` from that space gave unit quaternions for every streamable track of the crossbow lookat animation (`anim-fallback`).
2. **Tracks that are legitimately not unit length (not errors): ~12 tracks** in monster_lessun/red_plague/spriggan `monster_lessun_turn_l/r` (bones 0,1), horse_draft `test_take` (2), monster_cave_troll_dialog (1): keys are component-wise linear interpolations of two unit quaternions without renormalisation (raw length dips to 0.96-0.99 in the middle; e.g. (0,.707,.707,0) -> (.5,.5,.5,.5) over 31 keys). Decoded + normalised they are fine. 1 track in ciri_scabbards `locomotion_run_cycle_fast_forward` bone 1 has genuine raw length 0.5 (same bytes in the fallback block, so it is the data); normalised it is a valid rotation.
3. **3 tracks all-zero bytes** in woman_ciri_sword (`snowball_idle`, `teleport_from_idle`, `teleport_to_idle`, bone 2 = Reference): a 48-bit key of six zero bytes decodes to (-1,-1,-1,-1); the fallback block has the same zeros. Treated as an unset key: identity (assumption, documented in code).

Side finding: the anim-verify "key-to-key step >90 deg" count (10,053) includes these junk tracks.

### Gap 2: 228 tracks without data (geralt_finishers, two `man_ger_crawl_finish*` animations)
`ABSO_PartiallyStreamable`, version 1, `deferredData` 0 (no streamed buffer exists in the install), inline 16,332 bytes, `fallbackData` 438 bytes. Bones 35+ point behind the inline data. Their `dataAddrFallback` indexes [inline | fallbackData] and decodes to unit quaternions for all (checked with `anim-fallback`: 28+ bones sampled, all unit). So: they get a constant one-key pose (first frame) instead of an exception. `nonStreamableBones` = number of leading bones (35 in these rigs) whose tracks sit in the inline data; streamable bones (index >= 35) have their tracks at addresses behind the inline data and, besides that, a one-key pose in fallbackData.

### Gap 3: 24-bit (compression 1) position mode
Layout confirmed (`anim-quant`): little-endian three bytes = top three bytes of a float32 (truncated). Evidence: single-key c1 position tracks of ordinary bones agree with the rig bind 100% (l_shin, r_hand, l_hand, sprout bones, ...); the earlier 31% was an artefact of which bones use c1 (Root, IK_*, pelvis, anchor_base: not at bind, 0% agree by design). Truncation test over components within 2 cm of bind: c1 3,081 of 3,222 have magnitude below the bind within one 2^-15 step, 119 above, 5 more than one step below (c0 and c2 behave per their widths: c2 1,604,794 of 1,795,352 within one 2^-7 step). Big-endian order gives smoothness ratio 1.85-2.0 (noise); the used order 0.216 (smoothest of the three modes). So the "weak" mode was a measurement artefact, not a decoding problem.

### Gap 4a: AsFloat sign rule (`ABOCM_AsFloat_XYZSignedWInLastBit`)
`anim-sign2`: over 55,338 multi-key c0 tracks (2.92 M steps), sign of w from the lowest bit of z gives mean step 0.0381 rad; x bit0 0.578, y bit0 0.567, z bit1 0.577, always positive 0.0541. Best rule for 53,067 tracks (the remaining ~2,000 differ from always-positive by tiny amounts, w near 0). Single-key c0 vs bind (`anim-sign`): bit 0 and rule sign near bind 11,504 vs opposite sign 338; bit 1: 595 vs 3. For compressions 1 and 2 the stored low bit is never set in the data (0 of 7,095+20 single-key and 24 multi-key tracks): all such keys have w >= 0; no evidence against the rule, no case that tests it.

### Gap 4b: interpolation
Not verifiable from the files (runtime code is not available). Observation: baked keys of the tracks in gap 1.2 were produced by component-wise linear interpolation without renormalisation, i.e. the authoring tool interpolates quaternions linearly (nlerp). The decoder keeps slerp with normalisation (difference to nlerp is small for 30 fps keys; not yet quantified). Left unchanged.

### Gap 4c: facial float tracks (`anim-floats`, `anim-fac`)
- 2,482 animations carry 145 float tracks, 4 carry 148, 111 carry 7 (camera), 79 carry 1: all in `animations/mimics/*` and `*_mimic_layers` sets (mimic animations have 2 bone tracks).
- `.w3fac` (CMimicFace, 301 files) has `floatTrackSkeleton`, a CSkeleton with 2 bones (neck, head) and **148 named float tracks** (`default, jaw_open_a, jaw_open_o, jaw_chew, ... normal13..15, head1..3`); the 301 name lists are identical. The 2-bone count equals the mimic animations' bone-track count, and 145 is a prefix of the 148 (the last three names `head1 head2 head3` missing). So float track i <-> `floatTrackSkeleton.tracks[i]` (**assumed prefix mapping, not proven by a value test**).
- Values: 360,482 float tracks (291,412 single-key), range -0.062 to 1.133, keys in [0,1]: 19.26 M of nearly all; smoothness median 0.407. Plausible as pose weights.
- `mimicPoses` in the .w3fac is 138 poses x per-bone EngineQsTransform (raw in the reader).

## The patch (Tw3.Core/Formats/W2Anims.cs; compiles warning-free under the Core settings)
- `AnimStreamState` enum (NotStreamed, Valid, Missing, Unusable); `DecodedAnimation.Stream`, `.FallbackTracks`, `.EmptyTracks` (optional init properties, existing callers compile unchanged).
- `W2Animation.Decode( read, normalize = true )` (signature backwards compatible): classifies the streamed part (tracks at addresses >= inline length; none -> NotStreamed; no deferred bytes -> Missing; >= half of the distinct streamed orientation tracks off unit length by >10% -> Unusable). For Missing/Unusable each streamed track (bone and float tracks) is replaced by its first key read at `dataAddrFallback` from [inline | `fallbackData`]; nothing throws any more.
- All-zero packed 48/64-bit orientation key -> identity (assumption: unset key).
- New helpers: `ReadSplit()`, `BufferVersion`, `ReadFallbackData()`, `CountPropertyHeaders()` (investigation), `W2Anims.ReadFloatTrackNames( w3fac )`.
- Unchanged on purpose: interpolation (slerp), key time rule, position/scale/AsFloat layouts (verified right, see above).
- `anim-verify` now decodes through `Decode( read, false )`; tracks outside the data of Missing/Unusable animations are counted ("replaced by fallback pose"), not failures; exit code depends only on failures. Warnings fixed: AnimProbe.cs `listed` (removed), RigProbe.cs `worstW` (removed; RigProbe.cs is not an owned file, one-line change in the copy).

## Regression checks
- `anim-pose animations/man/movement/man_heavy_movement.w2anims <locomotion_walk_cycle_fast_forward|locomotion_walk_cycle_slow_left> <0|0.5>`: output byte-identical (cmp) between the original build and the patched build (4 runs).
- anim-verify diff before/after: all rig-bind hit rates equal to the printed digit (new numbers differ only by the handful of extra tracks now decoded).

## Before / after numbers (full install, 449 sets, 25,308 animations, 2,089,482 tracks of each kind)
`anim-verify` (out/verify_before.txt vs out/verify_after.txt):
| | before | after |
|---|---|---|
| animations fully decoded | 25,306 (2 threw) | 25,308 |
| raw orientation keys off unit length by >1% | 5,179 | 280 |
| ... by >10% | 4,791 | 1 (ciri_scabbards bone 1, genuine length 0.5) |
| ... by >90% (length near 0 or 2) | 1,969 | 0 |
| key-to-key steps > 90 degrees | 10,053 | 8,858 |
| tracks outside the data | 228 | 228 raw, all served by fallback poses |
| tracks served by fallback pose / left empty | 0 | 694 / 0 |
| animations by stream state | - | Valid 22,326, NotStreamed 2,974, Unusable 6, Missing 2 |
`anim-plausible` (out/plausible_full.txt; raw = every track read straight from its address as the old Decode did, decode = shipped Decode; plausible = finite, orientation raw length within 10% of 1, position components < 100 m, scale components in (0, 100], float finite):
| | raw (before) | decode (after) |
|---|---|---|
| orientation tracks plausible | 2,088,977 of 2,089,482 (505 not: 217 man_crossbow, 118 man_longsword, 56 man_geralt_sword, 3 woman_ciri_sword, 1 ciri_scabbards, 110 geralt_finishers; 179 of them all-zero bytes) | 2,089,481 (1 not, ciri_scabbards genuine); within 1%: 2,089,466 |
| position tracks plausible | 2,089,216 (266 not) | 2,089,388 (94 not) |
| scale tracks plausible | 2,089,399 (83 not) | 2,089,399 (83 not) |
| float tracks finite | 361,338 of 361,338 | 361,338 |
The five sets in question: man_crossbow orientation 9,371/9,588 -> 9,588/9,588 (position 9,534 -> 9,588), man_longsword 18,118/18,236 -> 18,236, man_geralt_sword 66,588/66,644 -> 66,644, woman_ciri_sword 37,785/37,788 -> 37,788, ciri_scabbards 1,571/1,572 -> 1,571 (the one is genuine data). geralt_finishers: 228 no-data tracks -> 0 (2,162/2,162 plausible each kind).
Residual 94 "implausible" positions are real data over 100 m (smooth tracks starting near zero): cave_rock_destructible 'destruct' (bones fly 115-172 m), monster_gryphon fly_death/fly_fall (370-484 m), horse_draft jump_start animations (360-570 m), and similar; not decode errors (assumed from smooth starts, not individually proven). The 83 scale tracks: all-zero scale (0,0,0) tracks (e.g. bone 2 of woman_work animations) and one garbage single key (monster_ghoul `effect_knockdown_loop`, bone 0, 1e38) present in the data itself.

## What is NOT solved / assumed
- The real content of the nine junk deferred buffers is not recoverable (it is not track data); the fallback pose is a constant first-frame pose, so those 9 animations (the 4 crossbow lookat, 2 additive lookat tpose, 2 longsword kicks, 1 geralt_sword taunt_6; streamable bones 35-93 = fingers, rolls, weapon helper bones) have static fingers/rolls while the other 35 bones animate normally. Whether the original game also shows the fallback is unknown.
- `fallbackData` = first key (frame 0) was checked only by plausibility (unit length, bone-sensible poses), not by comparing with a valid stream for the same animation (not done).
- `nonStreamableBones` (35 in all examined animations): bones below it have all tracks in the inline data; bones at or above it have tracks behind the inline data, usually 1-key shared with other bones (dedupe). Not swept across all animations.
- Interpolation: unverified (see above). The sampled 30 fps keys make slerp vs nlerp differences small; not quantified.
- Facial: float-track-index to name mapping is a prefix assumption (145 of 148); no value test; mimic animations also use 2 bone tracks (neck, head), unexamined.
- Zero scale tracks and the 1e38 scale key are left as decoded.
- `.w2cutscene`: not looked at.
- Quaternion w sign for compression 1/2 AsFloat: no negative case exists in the data, so the rule is untested there.

## How to re-run (from the copy; build: `dotnet build Tw3.Tool -c Release -o out\bin4`)
`dotnet out\bin4\Tw3.Tool.dll anim-verify` (2-3 min; exit 0), `anim-plausible [path filter]` (set `TW3_SHOW=1` to list implausible positions/scales), `anim-junk`, `anim-bad [filter] [max]`, `anim-bufmap <set>`, `anim-dump <set> <anim> [first] [last]`, `anim-fallback <set> <anim> [first] [last]`, `anim-hex`, `anim-keys`, `anim-find`, `anim-quant`, `anim-sign`, `anim-sign2`, `anim-floats`, `anim-fac`, `anim-shift`, `anim-bufs`. Baseline binary (original code): `Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll`.

## Program.cs dispatch lines (added in the copy only; add to the original)
```
if ( command == "anim-bad" ) return AnimBad.Run( args.Length > 1 ? args[1] : "", args.Length > 2 ? int.Parse( args[2] ) : 40 );
if ( command == "anim-dump" ) return AnimDump.Run( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 0, args.Length > 4 ? int.Parse( args[4] ) : 999 );
if ( command == "anim-bufs" ) return AnimBufs.Run( args[1], args[2] );
if ( command == "anim-bufmap" ) return AnimBufMap.Run( args[1] );
if ( command == "anim-hex" ) return AnimHex.Run( args[1], args[2], int.Parse( args[3] ), int.Parse( args[4] ) );
if ( command == "anim-shift" ) return AnimShift.Run( args[1], args[2], int.Parse( args[3] ), int.Parse( args[4] ) );
if ( command == "anim-fallback" ) return AnimFallback.Run( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 0, args.Length > 4 ? int.Parse( args[4] ) : 999 );
if ( command == "anim-find" ) return AnimFind.Run( args[1], args[2], int.Parse( args[3] ), int.Parse( args[4] ) );
if ( command == "anim-keys" ) return AnimKeys.Run( args[1], args[2], int.Parse( args[3] ), args.Length > 4 ? int.Parse( args[4] ) : 40 );
if ( command == "anim-junk" ) return AnimJunk.Run();
if ( command == "anim-quant" ) return AnimQuant.Run( args.Length > 1 ? int.Parse( args[1] ) : 0 );
if ( command == "anim-sign" ) return AnimSign.Run();
if ( command == "anim-sign2" ) return AnimSign2.Run();
if ( command == "anim-floats" ) return AnimFloats.Run( args.Length > 1 ? int.Parse( args[1] ) : 15 );
if ( command == "anim-fac" ) return AnimFac.Run();
if ( command == "anim-plausible" ) return AnimPlausible.Run( args.Length > 1 ? args[1] : "" );
```

## Files changed in the copy
`Tw3.Core/Formats/W2Anims.cs`, `Tw3.Tool/AnimProbe.cs` (new probe classes AnimBad..AnimPlausible; AnimVerify now uses Decode), `Tw3.Tool/RigProbe.cs` (one unused variable removed), `Tw3.Tool/Program.cs` (dispatch lines above; copy only). `Tw3.Tool/SkelCheck.cs` unchanged (its `Decode( n => ... )` calls still compile). Proposed doc edits (FORMATS.md 'Animations' open issues 1-6 replaced by the findings above) are not applied; `docs/S2_ANIM_GAPS.md` is the new write-up.

