# Clip data (.clips): animation clips for the game project's own animator

Written 2026-11-07. Marks: **[V]** verified by running code offline (`Tw3.Tool clip-write` / `clip-verify`, and an independent PowerShell parser of the bytes); **[E]** written but NOT run in the engine; **[A]** assumed.

## Purpose and where it lives
Decision (user-approved): keep the TW3 rig and meshes; the mount serves the raw clip data, and the game project samples it and sets bones with `SkinnedModelRenderer.SetBoneTransform` (`UseAnimGraph = false`), see `docs\ANIMATION_STRATEGY.md`.

- Mount path: `mount://witcher3/clips/<set path without .w2anims>.clips`, e.g. `mount://witcher3/clips/animations/man/movement/man_geralt_movement.clips`. One per `.w2anims` in the index (449 sets in the install, `ANIM_GAPS.md`).
- Resource type `ResourceType.Binary`, developer-only (loaded by path, not listed). Loader: `Sandbox.Mounting.Witcher3\ClipDataLoader.cs`; registered by one line in `Witcher3Mount.cs` under the `anim` group.
- Builder and reader (engine-free, shared with the tool): `Tw3.Core\Formats\ClipData.cs` (`ClipData.Build`, `ClipData.Parse`).
- The loader returns the file's bytes as `byte[]` (the cached result of `ResourceLoader.GetOrCreate()`). **[A]** the game receives `byte[]` from `MountUtility.FindLoader( path ).GetOrCreate()`; the public engine source has no Binary example. Not seen live.
- Game side: `thewitcher3\Code\Tw3Clips.cs` (parser), `thewitcher3\Code\Tw3Animator.cs` (component).

## What a clip file holds
- **Rig:** the bones of the rig the set is played with, chosen by the same rule as `AnimLoader` (`RigLibrary.PickForAnimation` on the first decoded animation's frame-0 poses). Bone order is AnimLoader's engine order: parents first (`W2Rig.ParentFirstOrder`). Bone `i` of a clip is engine bone `i` of AnimLoader's model.
- **Bind pose:** each bone's rig `LocalBind` translation and rotation, converted like AnimLoader's local transforms. The rig's bind scale is not stored (AnimLoader does not use it either).
- **Clips:** every decodable animation of the set whose bone count equals the rig's and whose frame step is positive. Each clip is sampled at the frames `DecodedAnimation.Resample()` produces (frame `f` at time `min(f * Dt, Duration)`), so the values are the ones `AnimLoader` puts into its animation frames.

## Conversions and rules (copied from AnimLoader, not re-derived)
Code: `ClipData.Local` restates `AnimLoader.Load` lines 84-96; `ClipData.ToEnginePosition` / `ToEngineRotation` are the conversions of line 96 and of `SkeletonAxes`.
- **Axes:** position `(x, y, z) -> (y, -x, z) * 39.3700787` (inches); rotation quaternion `(x, y, z, w) -> (y, -x, z, w)`.
- **Keys without data:** a bone with no position (or rotation) keys keeps its rig bind value. The root bone (no parent) keeps its bind pose for all clips (the root track carries a 180 degree turn that lays the body down, `ENGINE_NOTES.md`).
- **Trajectory subtraction:** every bone one level below the root (except the Trajectory bone itself) has the Trajectory bone's translation subtracted, when the Trajectory bone has more than one position key. The subtraction is done on the raw translation before the axis conversion, as AnimLoader does.
- **Rotations** are the sampled quaternions as decoded (`Sampler.Slerp`, normalised), not renormalised.
- **Skipped:** animations that fail to decode, with no positive frame step (AnimLoader would freeze them at time 0), or with a bone count other than the rig's. Each is logged by `clip-write`.

## Byte layout (all little-endian)
| Part | Size | Content |
|---|---|---|
| Header | 16 | `u32` magic `54 57 33 43` ('TW3C'), `u16` version = 1, `u16` reserved = 0, `u32` bone count B, `u32` clip count C |
| Bone table | B x (6 + n) | per bone in engine order: `i32` parent (engine index, -1 for the root; always less than the bone's own index), `u16` name length n, n bytes UTF-8 name |
| Bind pose | B x 28 | per bone: `f32` x, y, z (position, inches), `f32` x, y, z, w (rotation) |
| Clip | 2 + n + 20 header, then body | `u16` name length and name; `f32` duration (s; the set's value); `f32` dt (s per frame); `f32` fps (= 1 / dt); `u32` frame count F; `u32` flags |
| Clip body | F x B x 28 (+ F x B x 12 with scale) | frame-major: for each frame, for each bone in engine order: `f32` x, y, z position (inches), `f32` x, y, z, w rotation; then, if flag bit 0, `f32` x, y, z raw scale |
| Root delta | F x 12 (only with flag bit 1) | per frame: `f32` x, y, z change of the Trajectory bone's position since the previous frame (inches, engine axes). Frame 0 is zero |

Clip flags: bit 0 = scale values follow (set when any sampled scale of the clip is not one); bit 1 = root delta follows (the rig has a Trajectory bone with more than one position key); bit 2 = loop (always set, as AnimLoader's `WithLooping()`).

**Size formula [V]:** file = 16 + sum over bones (6 + n_b) + 28 B + sum over clips [ (2 + n_c + 20) + F_c x B x 28 + (F_c x B x 12 if scale) + (F_c x 12 if root) ].
Checked on both sets below: the file size equals the formula to the byte, and the PowerShell walk over the layout ends exactly at the file's last byte.

Root motion rule (a **new** rule, not in AnimLoader): AnimLoader subtracts the Trajectory translation `T(f)` from the pelvis and IK bones, which keeps the locomotion in place. The root delta is the frame-to-frame change `T(f) - T(f-1)` with frame 0 set to zero. One loop of frames `0..F-1` then moves the root by `T(F-1) - T(0)`, the drift the Trajectory makes over the cycle. **[A]** the loop closes on that drift (the next cycle starts where this one ends). Implied root speed (drift over the clip duration) of the Geralt set's 195 root clips: min 0.00, median 1.12, max 8.00 m/s; the slow walk cycle of `man_heavy_movement` gives 1.07 m/s. These numbers are only what the rule gives; they are not checked against the game's own speeds.

## Sizes [V]
| Set | Clips | Frames (total) | Bones | Root clips | Scale clips | File |
|---|---|---|---|---|---|---|
| `animations/man/movement/man_geralt_movement.w2anims` | 242 | 11,308 | 94 | 195 | 0 | **29,857,512 bytes (29.9 MB)** |
| `animations/man/movement/man_heavy_movement.w2anims` | 4 | 156 | 94 | 4 | 0 | 416,768 bytes (0.42 MB) |

Breakdown of the Geralt set: bone table and header 1,453; bind 2,632; clip headers 13,563; body 29,762,656; root deltas 77,208 (6,434 frames). The body is 2,632 bytes per frame (94 bones x 28); a clip with scale adds 1,128 bytes per frame.
Build time: `clip-write` on the Geralt set takes about 1.5 s including opening the bundle index. Loading in the game would read this whole file at once (the mount caches the bytes for the life of the session).

## Caps and limits
- Reader (`ClipData.Parse`) refuses: more than 4,096 bones, more than 100,000 clips, more than 1,000,000 frames in one clip, names over 65,535 bytes (u16 length). A set with a rig of another bone count gives no clips (e.g. horse sets with 87 of 89 bones, `CHARACTERS.md`); `Build` then throws and the loader returns no resource.
- AnimLoader keeps the first 24 animations of a set; clip data keeps all decodable ones (242 for Geralt's movement set). The file is therefore large; memory is about the file size twice (the mount's cached bytes and the game's parsed arrays) until the resources are dropped. Splitting per clip is the next step if this is too much.
- Scale: stored only when a clip has a non-one sampled scale; **none of the 242 Geralt clips or the 4 heavy clips do**. Raw TW3 scale is not converted to engine axes (AnimLoader does not use it either), and the game animator does not apply it.
- Float precision: `f32` throughout; the decoded values are float32 already, so the file holds them exactly.

## Verification
- **[V] Round trip against W2Anims:** `Tw3.Tool clip-verify <set> <file> 5` re-reads the file, re-decodes the set through `W2Anims.Decode` and restates AnimLoader's rule in the tool itself (not a call into `ClipData`). It compares every bone's position and rotation, the bind pose, the root delta and scale, at frames 0, 1, F/3, F/2 and F-1 of the first 5 clips. Result: **max abs error 0.000 (exact)** for the Geralt set (5 clips, 470 poses each) and for the heavy set (it has only 4 clips, all checked, 470 poses each). The check also compares clip count, frame count, dt and duration.
- **[V] Byte layout:** the size formula and the end-of-file position match for both sets; an independent PowerShell parser reads the names, bind and counts of the Geralt set.
- **[V] Build and compile:** `Tw3.Tool` and the mount build from a snapshot (0 errors; the mount with `-p:DeployToSbox=false`). `thewitcher3` builds with 0 errors (its one warning is in `Tw3Damage.cs`).
- **[E] Not run:** the engine resolves `mount://witcher3/clips/...clips` as Binary, returns `byte[]`, `Tw3Animator` samples and sets the bones, and `SetBoneTransform` takes model-space values (see `ENGINE_NOTES.md` for the override space). These are live checks.
- **Not checked:** that the clip poses equal the engine's own AnimLoader poses (the rule is restated, not compared with an engine run); the interpolation (linear positions and slerped rotations between dense frames, as the decoder's `Sampler`).

## Commands
- `Tw3.Tool clip-write <set path> <out.clips>` (for example `animations/man/movement/man_geralt_movement.w2anims`), prints rig, bone, clip, frame and byte counts and any skipped animation.
- `Tw3.Tool clip-verify <set path> <file.clips> [count]`: checks the first `count` clips (default 5) and prints a file summary (scale and root clip counts, implied root speed).
