# Animation strategy: s&box animation and reuse of Witcher 3 clips

Tags: [S] read from source or addon files, [O] observed with a read-only tool, [I] inferred, not tested.

## 1. What s&box uses now

- **Animgraph is the engine model.** `AnimationGraph` is a native resource loaded by path (`engine/Sandbox.Engine/Resources/Animation/AnimationGraph.Load.cs`); `Model.AnimGraph` reads it (`Resources/Model/Model.Animation.cs`). [S]
- **Game code picks a graph, it cannot author one.** `SkinnedModelRenderer.AnimationGraph` and `SceneModel.AnimationGraph` assign an existing graph; there is no constructor or builder for one. The mount registers only Model, Texture, Sound, Text and PrefabFile (`Witcher3Mount.cs`), so it cannot supply a graph. [S]
- **Parameters and IK.** `Set( name, value )` on `SkinnedModelRenderer.Parameters.cs`. `SetIk( name, tx )` sets `ik.{name}.enabled/position/rotation` by convention. [S]
- **Sequences without a graph.** `UseAnimGraph = false`, then `Sequence.Name`, `Time`, `Looping`, `PlaybackRate` (`SkinnedModelRenderer.Sequence.cs`). One sequence at a time. `Blending` exists, but its setter is internal (`Systems/Render/AnimationSequence.cs`). [S]
- **Bone overrides.** `SetBoneTransform` calls `SceneModel.SetBoneOverride`, a "manual override of the final bone transform" (`SceneModel.Bones.cs`). [S]
- **No clip sampling and no retarget in C#.** The only readback is the current pose (`GetBoneTransforms`, which lags a frame per ENGINE_NOTES). A search for "retarget" found nothing. [S, O]
- **Citizen graph** (`addons/citizen/Assets/models/citizen/citizen.vanmgrph`, ASCII). Parameters: `move_x/y/z`, `move_groundspeed`, `wish_x/y/z`, `wish_groundspeed`, `b_grounded`, `b_swim`, `b_jump`, `duck`, `holdtype`, `aim_head/body/eyes`, `scale_height`, `voice`, `hit*`, `ik.hand_left/right`, `ik.foot_left/right`. [O] `CitizenAnimationHelper.cs` sets most of them. Nodes include `CSequenceAnimNode` (clip by name), `CStateMachineAnimNode`, `CBlendAnimNode`, `CTwoBoneIKAnimNode` (14), `CSolveIKChainAnimNode` (6), `CLookAtAnimNode`, `CAimMatrixAnimNode`, `CJiggleBoneAnimNode`. [O] Subgraphs cover locomotion, actions, holdtypes, sit, jump and face. [O]
- **Morphs** exist (`SkinnedModelRenderer.Morphs`, `Morphs.cs`); citizen has a morph texture (`head_lod0_vmorf.vtex`). [S, O]

## 2. How the mount plays TW3 clips today

`AnimLoader.cs` builds the rig's bones (parent-first), a degenerate dummy mesh, and up to 24 animations as sequences. The root track is held at bind, Trajectory translation is subtracted, axes convert (x, y, z) -> (y, -x, z) times 39.37. Parts are bone-merged with `UseAnimGraph = false` (`CharacterLoader.cs`). [S] Numbers match the engine pose to 4 digits [O, ENGINE_NOTES].

Limits: one sequence at a time, no blend graph, no IK, no layers, no facial or cloth tracks, and game code cannot sample clips.

## 3. Options

**A. Keep the TW3 rig and meshes; animate in C#.** The game samples clips, blends them, and calls `SetBoneTransform` per bone. The rig already matches the clip data exactly, so nothing is lost. Crossfades, layers and root motion are C#. [I]

**B. Retarget TW3 clips onto citizen.** Map bones and compute `target_local = citizen_bind * (tw3_bind^-1 * tw3_local)`. Citizen's graph still cannot play TW3 clips, so the blend code is C# anyway. Only about 50 of 94 TW3 bones map (see section 4); rolls, knuckle rolls, helpers and pinkies are lost, and so is the TW3 face. Citizen's bind pose and top node are not verified. [I]

**C. Hybrid (recommended).** Option A, with citizen only as a reference for the state set and speed-based blend weights, and as a fallback character.

**Recommendation: A, with the animator in the game project.** Both A and B need the same C# animator, and B adds retarget error and loss on top.

## 4. Bone map outline (TW3 man_base -> citizen)

TW3 names from `Tw3.Tool rig-dump characters/base_entities/man_base/man_base.w2rig` (94 bones) [O]. Citizen names from the FBX Model nodes (99 entries incl. 4 meshes; parent links not parsed) [O].

| TW3 | citizen (proposed) |
|---|---|
| pelvis | pelvis |
| torso / torso2 / torso3 | spine_0 / spine_1 / spine_2 |
| neck / head | neck_0 / head |
| l_shoulder / l_bicep / l_forearm / l_hand | clavicle_L / arm_upper_L / arm_lower_L / hand_L |
| l_thigh / l_shin / l_foot / l_toe | leg_upper_L / leg_lower_L / ankle_L / ball_L |
| l_thumb1-3, l_index1-3, l_middle1-3, l_ring1-3 | finger_thumb_0-2_L, finger_index_0-2_L, ... |
| IK_l_hand / IK_r_hand | hand_L_IK_target / hand_R_IK_target |
| IK_l_foot / IK_r_foot | foot_L_IK_target / foot_R_IK_target |
| l_weapon / r_weapon | hold_L / hold_R (guess) |
| Root, Trajectory, Reference, IK_pelvis, IK_torso3, pinkies, rolls, knuckle rolls, helpers | none |

Mirror L/R. Citizen's eyes, lids and ears have no TW3 counterpart in man_base. [O]

## 5. Ordered plan

1. **Mount:** serve a binary clip resource per set (`Binary` or `Text`, per GAME_SYSTEMS; untested). It holds bone names and parents, and per clip dt, frames, looping, and per-bone local translation and rotation, already axis-converted with the Trajectory subtraction. Keep `AnimLoader` as preview and fallback. Verify the sampler against engine sequence poses.
2. **Game project:** an `AnimDriver` component with speed/wish-driven states, crossfades (lerp translation, slerp rotation), an upper/lower bone mask, and `SetBoneTransform` for the driven bones with `UseAnimGraph = false`. First check the override space on one bone against an engine pose.
3. **Root motion:** drive the object transform from locomotion speed (the current rule, inferred from numbers), not from the root track.
4. **Parts:** keep bone merge; check that overrides follow merged parts (not checked).
5. **Later:** one citizen walk-clip retarget test, only if citizen's look is wanted.

## 6. Open questions

- Cost of per-bone overrides on 94 bones (not measured).
- Whether `Sequence.Blending` crossfades (source suggests yes; untested).
- Citizen's top node, bind pose, and whether the addon loads from a game project (inferred).
