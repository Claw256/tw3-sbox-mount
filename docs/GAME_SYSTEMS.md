# Witcher 3 core player systems: behavioural spec for a clean-room C# re-implementation

Written 2026-11-07 from a read-only pass over the shipped WitcherScript sources (`content\content0\scripts\{core,engine,game}`, 1,524 files, index in `SCRIPTS.md`), the input config under `bin\config\r4game\`, and the XML/CSV definition files read out of the bundles with `Tw3.Tool cat` (they are not loose files; `Tw3.Tool ls <substring>` lists them). Nothing here was run in the engine. This document describes behaviour in prose and numbers; it contains no script text. Identifiers are quoted only where a name is the data key (an action name, an XML attribute, an ability name).

## How to read the confidence marks
- **[R]** read directly in a script or data file (path given). The number or rule is what the file says.
- **[I]** inferred: assembled from several reads, or the obvious reading of code whose callee is native. Say so in code comments and verify against play.
- **[N]** native: the engine implements it, the scripts only call it. Behaviour is unknown; only the interface is visible. These are the items most likely to need tuning by feel.
- **[D]** data: lives in a bundle XML/CSV/`.w2ent`, not in the scripts.

Script paths are relative to `scripts\game\` unless they start with `engine\` or `core\`. "Editable" in the scripts means the value is only the compile-time default; the shipped `.w2ent` component can override it. Those overrides were **not** checked, so every "editable default" below is a starting point, not a verified shipped value.

Units: RED metres, seconds, degrees. The game project converts with `Tw3Units` (1 m = 39.37 in). Headings in the scripts are degrees, 0 = +Y, increasing clockwise-from-above [I].

---

## 0. Architecture of the original, and what to keep

The original is a layered script on top of a native engine:

1. **Native entity/animation layer** [N]: moving agent component (capsule, ground snap, feet IK), behaviour graphs (`.w2beh`) that the scripts drive with *behaviour variables* and *events* (`SetBehaviorVariable`, `RaiseEvent`), animation events that call back into script (`OnAnimEvent_*`), the physical movement adjustor (root motion + slide-to-target), the damage hit detection (weapon trace window opened by animation events), the input action mapper, the definitions manager (XML ability/item database).
2. **Script state machines**: two nested layers.
   - The **player state** (`state ... in CR4Player`): `Exploration`, `Combat` (derived `CombatSteel`, `CombatSilver`, `CombatFists`; `CombatSword` is the shared sword logic), `Swimming`, `AimThrow`, `Unconscious`, `PlayerDialogScene`, `Skating`, horse/boat `UseVehicle` states, `Meditation`, etc. Files: `player\states\*.ws`.
   - The **exploration movement sub-state machine** (`CExplorationStateManager`, `explorations\exploration_movement_system\`): `Idle`, `Sprint`, `Jump`, `StartFalling`, `Land`, `StepLand`, `Roll`, `Slide`, `Climb`, `Interaction` (traversals), `AirCollision`, `Pushed`, `Ragdoll`, `CombatExploration`, `Swim` (type). Each state declares a type (`EST_Idle`, `EST_OnAir`, `EST_Swim`, `EST_Critical`, ...), a list of states it may change to, `StateWantsToEnter`/`StateCanEnter`/`StateChangePrecheck`/`StateUpdateSpecific`.
3. **Gameplay data layer**: abilities (named bundles of attributes), items (reference abilities), effects (buffs/DoTs, scripted classes in `gameplay\effects\`), definitions in XML. Stats are attribute sums over active abilities (section 3).

For the s&box port: keep the **data model** (abilities/attributes/items XML, damage pipeline, stamina/focus rules, speed config) because it is declarative and verified; replace layer 1 with s&box equivalents; re-implement layer 2 as plain C# state machines with the same state names so the scripts remain a readable reference.

---

## 1. Player movement, locomotion and camera

### 1.1 Input to velocity: the locomotion controller
Files: `player\movement\locomotionDirectController.ws` [R], `explorations\exploration_movement_system\explorationInput.ws` [R], `player\player.ws` (sprint/walk toggles) [R], `player\playerInput.ws` (`OnCommSprint`, `OnCommSprintToggle`, `OnCommWalkToggle`) [R], speed table `gameplay\abilities\speed_config.xml` [D, read].

Per frame, the controller turns the left-stick/WASD vector into three outputs for the animation graph: a **move direction** (world heading), a **normalised speed value** `moveSpeed`, and a **move type** (idle, walk, run, sprint). Animation root motion then produces the real velocity [N]; the speed value only selects the blend.

Input vector [R]: `GI_AxisLeftX`/`GI_AxisLeftY` in [-1, 1]. On PC the keyboard writes ±1 per axis, so magnitude is 1 (or 1.41 diagonal, clamped to 1 [I]). Magnitudes below 0.1 squared are zeroed (`m_InputMinModuleF` 0.1 on the squared length). The vector is rotated into camera space; the target heading is camera heading plus the input angle.

Speed selection (the exploration, non-combat branch) [R]:
- `speedSlowWalkingMax` 0.3, `speedWalkingMax` 0.6, `speedRunning` 1.0, `speedSprinting` 1.5 (1.6 with a perk). These are *relative* speed values; the player's absolute speeds (`speed_config.xml`, key `player`) are **walk 2.0 m/s, run 5.38 m/s, sprint 6.66 m/s** (walkSpeedRel 0.6, slowRun 0.99, fastRun 1.0, sprint 1.5). So `abs = rel * ~5.38` for run and `~4.44` for sprint; use the absolute table directly.
- Sprint when `CanSprint( speed )` is true (below). Output speed 1.5, type sprint.
- Else run when magnitude > `GetInputModuleNeededToRun()` (config `LeftStickSensitivity`, default 0.7, clamped to 0.5..1), run is allowed, and walk-toggle is off (or the player stance is `PCS_AlertFar`, or not in combat and the input is over the run threshold). Output `min( magnitude, 1.0 )`, type run.
- Else walk: speed 0.6, type walk. `WalkToggle` (LCtrl) forces walk. Gamepad clears the walk toggle.
- Mode where sprint is disabled but run allowed (some quest areas/interiors, `EIAB_Sprint` blocked): holding sprint = run only; not holding = walk (speed remapped into 0..0.6).
- A **stop debounce**: when the speed computed becomes 0, the previous speed is held for 0.15 s on PC (0.05 s pad) before the character actually stops, so a key release does not flicker into idle.
- A **direction-switch rule** for running: if the local move direction passes ±0.7 for 0.25 s it commits to a turn; a fast reversal forces walk speed for a short window (`forceWalkSpeed`), centred input (|dir| <= 0.3) ends the window. This only shapes the turn animation; a simple first implementation can skip it [I].
- `HasToStopBecauseOfSlope()` zeroes speed on slopes too steep; `HasToForceToFall()` pushes the character off ledges. The slope threshold for *sprint* is `disableSprintTerrainPitch` 54 degrees (terrain pitch is 90 minus slide angle) [R]. `maxTerrainPitchToWalkUp` 70 [R, declared].
- Over-encumbered (`EET_OverEncumbered`) caps speed at walk and blocks sprint. On a boat speed is capped at 0.3. Encumbrance base is 60 (`geralt_stats.xml`) [R/D].

`CanSprint( speed )` (`player\r4Player.ws`, witcher override in `player\playerWitcher.ws`) [R]: all must hold:
1. `speed > 0.8`.
2. Sprint is **held** (`Sprint` action) or **toggled** (`SprintToggle`, PC: press to flip); for gamepad the left-stick-click variant exists.
3. Not over-encumbered; not in focus mode (`theGame.IsFocusModeActive()`); ranged weapon (crossbow) in the wait state (otherwise it is force-holstered if the alert near stance and sprint pressed).
4. Stamina > 0 outside swimming.
5. If not swimming: not in a combat action, not in the air, not guarded, terrain not too steep, `EIAB_RunAndSprint`/`EIAB_Sprint` allowed (or combat music enabled), and **if stamina is <= 90% and not already sprinting and not in combat, sprint cannot start**.

Sprint stamina [R]: `sprint_stamina_cost_per_sec` 12.5 and `sprint_stamina_delay` 0.5 (ConGeralt ability, `geralt_stats.xml`). The drain is applied by a sprint timer **only when** the player is in a combat state (`CombatSteel`/`CombatSilver`/`CombatFists`) *and* (sprinting >= 3 s *or* stamina < 100%). In plain exploration, sprinting is free [R, `player\player.ws` ~1350]. The sprint toggle is cleared when the move type falls below walk/run, and (in an interior fight) when stamina hits 0.

Combat-time locomotion: stance `PCS_Normal/AlertNear/AlertFar/Guarded` (`player\states\combat.ws` `ProcessPlayerCombatStance`) [R]. Near/far boundary is `findMoveTargetDist` = 10 m (15 m for targets taller than 2 m); while in AlertNear or Guarded the search radius widens to `findMoveTargetDistMax` 18 m. Alert near means strafing relative to the target (the character faces the move target and moves sideways); the stance falls to AlertFar when the target is not visible, and to Normal when not threatened. The config `[Combat] m_movementRotDamp` 1 and `m_movementTorsoDamp` 50 (`legacy\base\gameplay.ini`) smooth that rotation [R].

### 1.2 Exploration sub-state machine (jump, fall, roll, slide, climb, traversal)
Files: `explorations\exploration_movement_system\explorationStateManager.ws`, `explorationStateAbstract.ws`, `explorationMover.ws`, `explorationSharedData.ws`, `explorationCollisionManager.ws`, `exploration_substates\*.ws` [R, state-level structure]; constants are the *editable defaults* listed; shipped overrides unchecked.

State graph (default change lists, `AddDefaultStateChangesSpecific`) [R]:
- **Idle** (covers stand/walk/run/sprint; the walk/run/sprint distinction is the locomotion move type, not a separate state; `Sprint` exists as a thin state used when sprint is pressed). From Idle it may go to: `Climb`, `Interaction`, `Jump`, `CombatExploration`, `Pushed`, `Swim`; and by precheck to `StartFalling` when it loses ground (after the state has run >0 s) and to `Slide` when the slope state "wants and can" for 0.1 s (`m_TimeToSlideNeededF`).
- **Jump** (`explorationStateJump.ws`): take-off time 0.2 s, start-orient 0.15 s, prediction time 0.5 s; slope limit to jump 70 degrees; sprint-jump allowed (needs no stamina by default, `m_SprintJumpNeedsStaminaB` false; time extra 0.2, time gap 0.3); conserved momentum on take-off from the last frame: horizontal x0.75 (max 30), up x1.0 (max 10), down x0.5 (max 5); air control enabled; prepare-to-land at 0.3 s before ground; collision checks begin 0.5 s in; landing prediction lookahead 1.5 s (water landing prediction on). The jump height/arc itself is animation- and curve-driven (`m_UsePhysicJumpB` false) [R]. The ConGeralt `jump_stamina_cost` is 12.5 with delay 0.5 (the cost is only charged where the jump state asks for it; the sprint-jump check above does not) [D].
- **StartFalling**: `timeToJump` 0.2; entered when ground is lost; picks a fall type. Falling speed is a vertical accumulation; `explorationMover` defaults: vertical gravity -20 m/s^2 for the skate/skid params and `gravitySpeedMax` 30 [R, but those are the skating/mover defaults, not necessarily player free-fall; treat as [I]].
- **AirCollision**: when moving through the air into a wall: min height to collide 0.12 m, max height to stop 3 m, collision normal Z must be < 0.85 (i.e. not a floor), front angle 45.5 deg, side exit angles 45 deg; it can chain into a climb within 1.5 s (interaction max height 2.8 m). Hard hit threshold: dot 0.75 [R].
- **Land / StepLand**: `LandWalking`/`LandEnd` behaviour events. Land state: crouch landing if the fall exceeds `m_HeightToLandCrouch` 2.75 m; auto-roll off by default in Land but **Roll** state's own `m_AutoRollB` is true with `m_RollMinHeightF` 0.3 and Land's `m_RollMinHeightF` 1.05, `m_RollMinJumpTotalF` 1.02; a slope >= 30 degrees (`m_AutoSlopeAngleB`) forces a roll. A rolling landing uses the "reducing" fall-damage thresholds. Safety-end timer 3.0 s [R].
- **Roll** (exploration roll, `Space`+movement context `Exploration` binds `Roll`): turn speed 20, safety end 3.0 s, `m_RollTimeAfterF` 0.1, can chain a jump [R].
- **Slide**: steep-slope slide. Angle thresholds `angleMin` 55 (50 in rain), default 70, max 80; friction multiplier 1.0 (0.8 rain); `initialImpulse` 1.0; exit needs speed (forward 7, centre 15, backward 20 m/s thresholds or the time rules); `toFall` after 1.5 s considered; `slidingPhysicsSpeed` 26; can jump out after 0.3 s cooldown; falling from a slide: speed coef 0.6, horizontal impulse 2.0, extra vertical -2 [R].
- **Climb** (vaults, ledges): requires input angle within 60 degrees (45 to run into it), `autoClimb` off on the ground but `autoClimbOnAir` on (holding input in the air grabs ledges), `characterRadius` 0.4, `adjustSpeedMax` 12. Height classes (from the state's table, metres, `explorationStateClimb.ws` ~930): **Step 0.3-0.75, Very small 0.75-1.5, Small 1.5-2.0, Medium 2.0-2.5, High 2.5-3.0, Very high 3.0-4.0**; each picks an animation set; end states: walk/run/fall/idle. Detection is two shape-probe passes (`CExplorationClimbOracle` with a top and a bottom `CClimbProbe`): forward distances 0.25/0.5/0.6, ceiling needs 1.8 m of headroom (radius 0.3), ground normal Z >= 0.4, wall radius 0.35, slope limit 45 degrees, `no_climb`/`climb` tags lock or force climbability [R, `climb\climbProbe.ws`]. Animation-driven root motion with IK hands (hand IK 0.05..0.3 m) [N for the motion].
- **Interaction** (explorationStateInteraction.ws, 54 KB): traversals along "exploration" edges placed in the level: ladders, fences, ledges, horse/boat boarding. Per-type tuning is in `bin\config\r4game\legacy\base\explorations.ini` [R]: `ET_Jump` (cone 45, test distance 2, z diff <= 2), `ET_Ladder` (cone 180, dist 1.5, edge granularity 0.4, start offset 0.25, end offset 2), `ET_Fence` (cone 60, dist 1.5, speed-scaled 2.5/3, z diff <= 3, double-sided), `ET_Fence_OneSided`, `ET_Ledge` (cone 130, dist 1.3, z diff <= 2.8), `ET_Horse_*`, `ET_Boat_*`.
- **Pushed**, **Ragdoll**, **WallSlide**: reaction states; `Pushed` safety end 1.64 s.
- Fall damage [R, `actor.ws` `ApplyFallingDamage`]: height fallen `h` (metres). Not rolling: no damage below **7 m**, lethal above **9 m**; rolling or water: no damage below **12 m**, lethal above **15 m**. Between: damage fraction of max health = linear map of `h` from the damage distance to the death distance onto 0..0.85 (0..0.23 for bosses), never taking the player below 5% health unless lethal. Applied as one "direct" damage action that bypasses armour/resists.

Implementation advice for s&box: do **not** try to port the behaviour-graph-driven jump/climb/land as authored; model it as a small state machine with the same state names and the numbers above, drive the animation with whatever clips are available, and let `PlayerController` own capsule movement. Use sweep traces for the climb probes (the forward/up/down distances above); they are plain geometry and port directly.

### 1.3 Swimming and diving
File: `player\states\swimming.ws` [R]. The state is entered from exploration when submerged enough.
- Water-level thresholds (metres of water depth at the character): begin swimming at **1.3**; leave the swimming state when depth falls below 1.3 (or submerge depth > -0.9); "walk deep water" between 1.10 and 1.3 (wading); diving starts when submerge depth < **-2.1** (leave at > -1.2; the descent exit has an extra 0.8); minimum depth allowed -25 (below that dive-down is released); camera shows underwater below -3.
- Controls: `DiveDown` (C) and `DiveUp` (Space) in the `Swimming` context; double-handled by `OnDiving`. Sprint-swim exists (`OnAllowSwimmingSprint`); dodge in water is an evade with a "dodge boost" timeout.
- Resources [D, `geralt_stats.xml`]: `swimmingStamina` 100, regen +5/s, `swimming_stamina_cost_per_sec` 15, delay 0.5; `air` 100, `airRegen` +20/s. Air drains while diving; at 0 the drowning effect applies damage over time (`gameplay\effects\effects\damageOverTime\drowningEffect.ws`) [R]. Swimming stamina drain is only enforced in "troubled water" (rough areas) and never in the prologue village (`ShouldDrainStamina`) [R]. Cold water exists (`IsInColdWater`).
- Camera in water: rotation controller `Swimming` pitch -38..-5, `Diving` -45..45 (section 1.5).

### 1.4 Horse
Files: `vehicles\horse\horseComponent.ws`, `vehicles\horse\states\exploration.ws` (94 KB), `vehicles\horse\horseManager.ws`, `vehicles\vehicleComponent.ws` [R]; speeds `speed_config.xml` key `horse` [D, read]; inputs `[Horse]` context.

Model: the horse is an NPC with its own component and state machine (`Exploration` state; `Idle`); the player is a *rider* using an `UseVehicle` player state. The input context switches to `Horse` (own keybinds, section 4).
- **Discrete gait** `destSpeed`/`currSpeed` in units: stop 0, slow 0.5, walk 1, trot 2, **gallop 3**, **canter 4** (the code names the fastest "canter"; in the UI it is the sprint). Absolute speeds (`speed_config.xml` `horse`): walk 1.775 m/s, slow-run (trot) 3.19, fast-run (gallop) 6.12, sprint (canter) 12.08; rel 1,2,3,4 [D].
- Controls: left stick/WASD steers in camera space (`localSpaceControlls` false, `manualControl` true); `Canter` press (LShift tap) raises gait; **double-tap within a window** or `Gallop` hold (LShift held 0.3 s) selects the top gait; `Stop` (X) sets speed 0 with a speed lock; `WalkToggle` cycles a walk state (tap: free -> walk lock states, hold 0.2 s clears); `HorseJump` (Space); `HorseDismount` (E held 0.3 s); `HorseKick` (Alt held 0.3 s); `SpawnHorse` (X outside the horse context) summons Roach. Speed locks (`ToggleSpeedLock`) are named and stack (`OnGallop`, `OnStop`, `OnAttack`, ...).
- Stamina: "simple" management drains 3.33/s (x0.45 in some contexts) while at canter or faster (cart: gallop), with a 1 s regen delay; at 0 the horse enters a **stamina break**: speed clamped to walk (or gallop for the non-simple variant) until a 3 s cooldown elapses. Without simple management, requesting canter below 0.1 stamina triggers the break immediately [R].
- Auto-stop and obstacle logic: nav-data tests (`PerformNavDataTest`), inclination tests (max climb/descend angle), water tests, "auto jump" tests (`PerformAutoJumpTest*`: obstruction/fall/water jump), line/circle/sweep tests ahead along the heading scaled by speed [R, structure; numeric limits not extracted].
- Combat from horse: `VehicleAttack`, `VehicleCastSign`, `VehicleItemAction` (throwables/crossbow), see section 2.
- Mounting uses the `ET_Horse_L/LB/LF/R/RB/RF/B` traversal edges with bone alignment [R].

Port advice: a first horse can be a kinematic controller with the four absolute speeds, an acceleration toward the commanded gait, a steering rate, a stamina bar and the break rule. Skip auto-jump/nav tests until later.

### 1.5 Camera
Files: `cameras\combat\customCamera.ws`, `cameras\combat\customCameraControllers.ws`, `cameras\exploration\{jumpCamera,slideCamera,driftCamera,keepRelativePosition,meditation,explorationInteractionCamera}.ws` [R, structure]; the **tuning values are in the entity `gameplay\camera\new_camera.w2ent`** (dumped with `Tw3.Tool cr2w-dump`) [D, read] and `bin\config\r4game\legacy\base\gameplay.ini` (`[GameCamera5]`, `[Camera]`) [R].

Structure (`CCustomCamera`): a camera is the composition of **named controllers** in three axes, each switched by name from gameplay states: *pivot position* controller (where the orbit centre is), *pivot rotation* controller (yaw/pitch handling and limits), *pivot distance* controller (zoom). States call e.g. "use rotation controller `Combat`" on entering combat. Scripted camera parameter sets (`CCameraParametersSet`) bundle a choice of controllers per state and are applied on exploration state change.

Values read from `new_camera.w2ent` [D]:
- Presets (distance, offset): **Default 3.3125 m, offset (0, 0, 0.225)**; Near 1.5, (0.2, 0, 0.3); Far 2.8, (0.2, 0, 0.5). `manualRotationHorTimeout` 1.5 s (auto-recentre after that long without manual yaw input).
- Pivot position controllers: `Default` rope controller (offset Z 1.3, damp 0.1, smooth Z 0.8, rope length 1.25); `Land` (Z 1.5); `Diving`; `Jump` (Z 1.5, blend XY speed 150 with time, blend Z 3..100, trace speed 6, follows bone `Reference`); `Vault`/`Climb`/`NGE_Climb` (Z 1.3..1.8, follow `pelvis`); `Grounded`, `Flat`, `ClimbJump`, `Meditation` (Z 0.5), `Slide` (Z 1.0), `VehicleAim` (Z 2.5), `Boat_PC`.
- Rotation controllers (pitch limits degrees; yaw damp factor): `Exploration` -38..38, yaw damp 0.5, pitch damp 0.5, yaw max velocity 300, accel 2000; `ExplorationRun` yaw damp 0.25; `Sprint` yaw damp 0.25, yaw max 120, pitch max 50; `Swimming` -38..-5; `Diving` -45..45; `Combat` -38..38, yaw damp 1.5; `Combat_OneOnOne` yaw damp 2; `Guard` yaw damp 0.5; interior variants -30..30; `AimThrow` -40..40, yaw/pitch max velocity 70, accel 10000, "aiming" sensitivity preset; `SignChannel` -60..60; `Jump` (+/-90); `LongFall` (pitch total -89 over 2 s); `Slide`, `Land`, `Boat_RC` -55..-3, `VehicleAim` -38..90.
- Distance controllers (min..max m, damp): `Default` 1.5..4.5 damp 0.25; `AimThrow` 1.0; `Diving` max 3; `Boat_DC` 4..20; `SignChannel` 0.5..4.5 damp 1; `Jump` 4..5; `Meditation` 3; `ScriptedCombat` 1.8..7 damp 0.4; `ExplorationInterior` 0.7..1.5 damp 0.35; `VehicleAim` 1.5..7.
- **Combat camera position controller** (`CCombatCameraPositionController`): default pitch -9.5 deg, flip angle -60; animation curves for follow-rotation (walking, sprinting, flipping), slope response, pivot damping; a table of 7 entries mapping *enemy count to camera distance* (min distance 4..5 m, range 1..2 m, enemy-to-camera max 10 m, enemy-to-player max 5..7 m, camera Z offset 0.75..1 with range -0.25..-0.3); big-monster threshold height 2.49 m with a count multiplier of 2; 1-on-1 mode (curves for pitch, distance, Z offset; pivot multiplier 0.125, keep angle 30 deg, off-screen multiplier 10); screen-space correction (X ratio 0.6, thresholds 0.7/-0.6). The curve data is in the entity's `CCurve` chunks (not decoded here).
- `gameplay.ini [GameCamera5]` (older/fallback config) [R]: pivot damp 300, hor/ver damping 200, back offset damp 3, collision big radius 0.45, collision pivot height offset 1.25, collision pivot radius 1.5, manual vertical limits 45 / 130, `m_sensX3` 250, `m_sensY3` -150 (mouse sensitivity scale; Y inverted), zoom damp 100, `HidePlayerDistMax/Min` 0.4/0.35 (fade the player model when the camera is closer), `HidePlayerSwordsDist` 0.95/0.9.
- Mouse look is `GI_MouseDampX`/`GI_MouseDampY` axes; `CameraLock` (Z) toggles hard lock-on (section 2.7); `CameraPreset` cycles Default/Near/Far; the camera zooms in indoors (`indoorCollisionMaxZoom` 0.5).
- Camera collision: pushes in along the orbit when a sphere sweep from the pivot hits geometry (radius 0.45, vertical radius 0.3..0.5), [I] from the parameter names.
- Sprint camera: a shake animation loop (`camera_shake_loop_lvl1_5` while running, `..._1_1` while sliding) at weight 0.7 speed 0.8 [R].

Port advice: implement a three-axis camera with the preset (distance 3.3 m, shoulder offset up 0.225) and a collision sweep; add combat framing as "average of enemies and player, distance by enemy count from the table", and per-state rotation clamps (-38..38 pitch). The curves can be approximated until the `CCurve` chunks are decoded.

---

## 2. Combat

### 2.1 Overview and data flow
A swing is an **animation** (combo player picks a clip aspect by distance/direction/target type: files `player\states\combatSword.ws` with ~10 "aspect" builders such as light/heavy, far, flying target, rider, slope up/down, `player\combos\*`) during which a native **weapon trace window** (opened by anim events) detects hits and calls back into script with a pre-attack event. Script then builds a **damage action** and runs it through the single damage pipeline (`gameplay\damage\damageManagerProcessor.ws`). All damage in the game, player to NPC, NPC to player, signs, bombs, fall, DoTs, goes through this one `ProcessAction`.

```
input -> SetupCombatAction( type, stage ) -> action buffer -> ProcessCombatActionBuffer
      -> OnPerformAttack( 'attack_light' | 'attack_heavy' ...)  -> combo/animation selection
      -> [anim event: hit window] -> PrepareAttackAction( victim, weapon, parried?, countered? )
      -> W3Action_Attack (damage list from weapon + attack-name ability)
      -> W3DamageManagerProcessor.ProcessAction -> victim.ReactToBeingHit, buffs, death
```

### 2.2 Combat actions and the input buffer
Files: `player\playerInput.ws`, `player\r4Player.ws` (`SetupCombatAction`, `PushCombatActionOnBuffer`, `ProcessCombatActionBuffer`, `EvadePressed`), `player\playerWitcher.ws` [R].

Action types (the buffer enum): light attack, heavy attack, special-attack light (whirl), special-attack heavy (rend), cast sign, item use, dodge, roll, plus Ciri variants [R, from use].
- The **buffer** holds one pending action + stage (`pressed`/`released`). If `GetBIsCombatActionAllowed()` (the animation graph's "action blend" window is open) the action runs immediately; otherwise it is stored and consumed at the next `OnAnimEvent_ActionBlend` window start. Dodge/roll while in an attack animation: executes immediately only when the player `IsThreatened()` and `CanPlayHitAnim()` (i.e. an enemy is attacking); otherwise buffered. While channelling a sign, dodge is ignored.
- Input mapping on PC [R, `OnCbtAttack*`, `CbtAttackPC`, ini]: LMB tap = **light (fast) attack** on release/press `AttackWithAlternateLight`; LMB *held* >= 0.2 s = `SpecialAttackWithAlternateLight` (whirl). The `PCAlternate` modifier (LShift in the `BASE_ATTACK_HEAVY` block) flips light and heavy: modifier + LMB tap = **heavy (strong) attack**, modifier + LMB hold = rend (charged heavy). Heavy attack is accepted on release only if the button was held < 0.2 s (a tap). Gamepad: X square fast, Y triangle strong, holds 0.2 s for specials.
- `SetupCombatAction`: outside combat music it first computes the action heading from the camera/stick, runs `FindTarget`, updates the display target; `AllowAttack` rejects friendly targets with a message unless the context allows friendly interaction (`CanAttackWhenNotInCombat`). It then pushes the action and calls `ProcessCombatActionBuffer` if allowed.
- Costs: `DrainStamina( ESAT_LightAttack )`, `ESAT_HeavyAttack` are called per swing, but the `ConGeralt` ability sets `light_action_stamina_cost`, `heavy_action_stamina_cost`, `parry`, `counter`, `dodge`, `evade`, `roll` costs all to **0** (`geralt_stats.xml`) [D]. So by default melee actions are free; stamina is for signs, sprint-in-combat, jump, swimming, and horse. Delays: parry 0.5 s, counter 0.5 s, jump 0.5, sprint 0.5, swim 0.5, roll 1.0, others 0 [D].

### 2.3 Fast vs strong attacks and combos
- Names: `attack_light`, `attack_heavy`, `attack_super_heavy`, `attack_speed_based` [R, `gameParams.ws`]. Fast attacks are lower damage, quick, chain freely; strong attacks are slower, ignore armour more (`sword_2`: `armor_reduction` +1000 and attack_power mult +0.333 as the base heavy bonus), cost more focus drain on being hit. Fast attacks count a `fastAttackCounter` that skills use (combo skills), reset out of combat [R].
- Heavy attack damage shaping in the pipeline [R]: attack power multiplier gets **-0.433**, and the final damage then **x1.833** (these two compose with the `attack_heavy` ability's attack_power mult +0.15 from `basic_attacks.xml`). Light attacks use the plain power. Net: heavy is roughly 1.83x a light swing with the same base damage, before the skill bonuses.
- Special attacks: **whirl** (`sword_s1`, light special; stamina cost per second 75 and focus cost per second initial 1 in `geralt_skills.xml`; stamina delay 2) and **rend** (`sword_s2`, heavy special; armour reduction 1000, focus converted: the focus spent equals floor( chargeRatio * maxFocus ) capped by current focus; damage bonus +0.1 per focus point spent via `adrenaline_damage_bonus`) [R/D]. Special attacks are gated by `IsPlayerAbleToPerformSpecialAttack` (skill learned, enough focus) [R].
- Combo/aspect selection (`player\states\combat.ws` `BuildCombo`, `OnComboAttackCallback`): the combo definition holds *aspects* per situation (normal near, far approach, flying enemies, rider, slope up/down, capsule short, neutral), each a graph of attack clips with directions (left/right/forward/back) and ranges; selection uses distance to target bone/capsule and the `slideDistanceOffset` 0.1 to slide the character onto the target during a swing (**slide-to-target**: the movement adjustor translates and rotates the player so the weapon reaches the target) [R structure, N motion]. `GetMaxAttackDist` bounds the approach.
- Attack approach (`ProcessAttackApproach`): when the target is farther than the swing reach, the character auto-steps toward it (soft lock) before the swing.

### 2.4 Defence: dodge, roll, parry, counter
- **Dodge** (Alt in combat): a short evade of length **3.5 m** (3.0 m for fists); **Roll** (Space in combat): a long evade of **6.5 m** [R, `PerformEvade`]. Direction classes `PED_Forward/Back/Left/Right` chosen from the angle between the combat-action heading (stick direction) and the player heading with tolerances of ±45 deg forward and ±135 back (±90/90 in alert-near/guarded stance relative to the target; ±30 for the pirouette special case); sprinting always evades forward; a stick released after a counter evades backward. If locked to a target, headings are relative to the target (forward = toward it, left = +90, right = -90, back = away). The predicted landing is checked for a creature on the line (intersect length 0.75 x length) and the evade is flipped to avoid ending inside an enemy. Animation variation uses shuffled "playlists" (no repeats of the same dodge clip in a row) via `dodgeNum`. During the evade `SetIsCurrentlyDodging( true )` makes attacks aimed at the player miss (`WasDodged`), grants skill triggers, and `roll_stamina_delay` 1.0 pauses stamina regen. Costs are 0 in data.
- **Parry** (`LockAndGuard` held, RMB, enters the *Guarded* stance): `CanParryAttack()` requires the parry action allowed, the animation to be in a state where a new combat action may start (or already parrying, or dodging while threatened), and not currently dodging [R]. `PerformParryCheck` [R]: picks a parry direction (`GetParryHeading`), if the attacker is farther than 3 m and the stick is held it plays an *overlay* parry (upper body), else a full parry that slides the player onto the attacker and rotates at 1080 deg/s. A parry costs stamina (`ESAT_Parry`, ConGeralt value 0). If the player cannot afford it, the attacker simply *staggers* the player instead. A parry plays the `light_block`/`heavy_block` weapon effect. A per-attacker counter `break_through_parry_on_hit_counter` lets some enemies break the guard on their Nth parried hit (stagger). The attack's `canBeParried` flag and `PARRY_HALF_ANGLE` (180, effectively a full circle) gate it. Parried damage is reduced: `PARRY_STAGGER_REDUCE_DAMAGE_LARGE` 0.6 and `..._SMALL` 0.3 [R, constants; use site not traced, [I]: stagger reduces damage by 60% (heavy) / 30% (light)].
- **Counter-attack**: the enemy attack opens a *counter window* (`GetCounterWindowStartTime`), the player's `Guard` press inside the window triggers `PerformCounterCheck` instead of a plain parry [R]. Conditions: attack parryable, attacker lacks the `CannotBeCountered` ability, angle OK, a *spam check* (counters timestamps within 0.4 s before the window start; spamming counters is disallowed). On success: the attacker is repelled (random bash/kick, side-step slash for monsters, kick-ragdoll if the player is above the attacker on a slope, a knockdown chance when skill `sword_s11` level > 1 and `RandRange( 0, 3 ) < focus`; mutation-8 can force a finisher); `counter` costs `ESAT_Counterattack` (x2 `HEAVY_STRIKE_COST_MULTIPLIER` for heavy attacks) and stamina regen pauses; a follow-up `counter_attack_light` is available whose attack power mult is **-0.75** (`basic_attacks.xml`) [R/D]. `HasRecentlyCountered`/`HasRecentlyDodged` flags (cleared when a non-counter attack lands) feed skill bonuses and extra crit chance (section 2.5).
- **Hit reaction** [R, `ReactToBeingHit`]: classes `EHRT_Light/Heavy/...`; the camera shakes (0.1 light, 0.2 heavy); regen of health pauses `ON_HIT_HP_REGEN_DELAY` 2 s after a hit; dodged/parried/countered hits give skill procs; `GoToCombatIfNeeded` enters the combat state. Parrying a non-parryable attack gives long stagger plus removes bleeding.
- **Combat entry/exit**: combat state is entered when threatened; `CombatEndCheck` runs every 0.5 s (`timeToCheckCombatEndMax`); sprinting out of combat takes 2 s to drop the state (`timeToExitCombatFromSprinting`) [R].

### 2.5 Damage calculation (the full pipeline)
Files: `gameplay\damage\damageManagerProcessor.ws` (4,360 lines), `gameplay\actions\baseAction.ws`, `attackAction.ws`, `gameParams.ws` [R].

Attribute value triple: every stat/attribute is `(base, additive, multiplicative)`; `CalculateAttributeValue = base * multiplicative + additive` (`types.ws`) [R]. Aggregation across active abilities [I, supported by the XML]: base sums, additive sums, multiplicative sums, and the global ability `all_PC_ability` / `all_NPC_ability` (`common_abilities.xml`) contributes **mult 1** for `attack_power`, `spell_power`, `vitality`, `stamina`, `air`, `focus`, every damage type, etc., so a skill that says `attack_power mult 0.333` yields 1.333. (Evidence: the global ability lists `mult 1` for exactly the attributes whose multiplier you expect to start at 1; regen attributes, which are not listed there, start at 0 mult so `staminaRegen mult 0.1` is 10% of max per second.) Treat the exact native sum as [N] and confirm against a known displayed stat.

Step list for one hit:
1. **Build the action** (`W3Action_Attack`): the damage list comes from the **weapon item**: for each damage type the weapon defines (`GetWeaponDTNames`), `GetTotalWeaponDamage( weapon, type )` = the item's attribute value for that type, multiplied by a **durability multiplier** (`GetDurabilityMultiplier( ratio, weapon )`, thresholds table per difficulty set in `GetDurMult`; defaults for weapon loss on hit: `DURABILITY_WEAPON_LOSE_VALUE` 0.26 per hit at 100% chance, armour 0.6, `ITEM_DAMAGED_DURABILITY` 50) plus any repair-object bonus; Aerondight adds a permanent boost. Item buffs (bleeding, burning, etc.) from the weapon are added as effect infos. The *attack name* (`attack_light`, `attack_heavy`, ... as an ability in `basic_attacks.xml`) adds its own damage keys (for example `poison_light` 20 poison, `fire_light` 20 fire, `bleeding_light` 40 bleeding with power 0.4) and effect abilities (stagger, knockdown, long stagger). [R]
2. **Pre-checks** (`ProcessPreHitModifications`, parry flags, quest hooks, `ProcessActionQuest`) [R, not detailed]. Instant-kill and oil/skill modifiers are applied in `ProcessDamageIncrease` and `ProcessNewSkills_Combat` (per-skill bonuses: muscle memory, strength training, precise blows, crushing blows, anatomical knowledge, sunder armour, crippling strikes, ...) [R, list of functions; numbers come from `geralt_skills.xml` per skill].
3. **Critical hit** (`ProcessCriticalHitCheck`) [R]: only for melee/ranged (or specific sign/bomb cases). `critChance` = the attacker's `GetCriticalHitChance( isLight, isHeavy, victim, monsterCategory, isBolt )` (base `critical_hit_chance` 0.05 in ConGeralt, plus skills) + 0.5 if a **headshot** (`HEAD_SHOT_CRIT_CHANCE_BONUS`) + 0.5 if the victim is hit **from behind** (`BACK_ATTACK_CRIT_CHANCE_BONUS`) + skill bonuses after a recent counter/dodge + Aerondight bonus when fully charged + 1.0 when the target has a level-3 samum blind. Roll `RandF() < critChance`. Crit damage bonus = `critical_hit_damage_bonus` (ConGeralt add **0.25**) plus skill terms, scaled by the victim's `critical_hit_damage_reduction` as `bonus * clamp( 1 - reduction, 0, 1 )`, then **added to the multiplicative power term** (+0.25 means x1.25 additively with the other multiplier parts, not a separate x).
4. **Attacker power modifier** (`GetAttackersPowerMod`): `powerMod = action.GetPowerStatValue()` = the attacker's `attack_power` (or `spell_power` for signs) attribute triple, plus attack-name ability, plus oil bonus vs the victim's monster category, plus skill terms; if heavy: multiplicative -= 0.433. (Companion NPC damage boosts exist for allies; ignore for the player.) The multiplicative is floored at 0.001.
5. **Per damage type** (`CalculateDamage( dmgInfo, powerMod )`):
   - `raw = max( 0, ( dmg + powerMod.base ) * powerMod.mult + powerMod.add )`. (Fist-fight minigame uses `dmg` unmodified.)
   - Resistances (`GetDamageResists`): `points` and `percent` from the victim for that damage type (physical types use `*_resistance`/`*_resistance_perc`, plus armour). Armour contributes to **points** (`GetTotalArmor`) unless `ignoreArmor`. Attacker `armor_reduction` (points) and `armor_reduction_perc` (oil vs monster class adds its remaining-ammo fraction; strong-attack skills add 1000 flat or percent) reduce them: `percent -= armorReductionPerc`; `points = max( 0, ( points - armor_reduction ) * ( 1 + min( percent, 0 ) ) )`; `percent = max( 0, percent )`.
   - Apply points: for physical-ish types (everything except elemental/fire/frost) `raw = max( 0, raw - points )` (if `IsPointResistIgnored` skip); if that zeroes the damage the action is flagged "armour reduced to zero" (spark effects).
   - Apply percent: `raw *= 1 - percent`.
   - Weapon-specific tail: fists on fisted fight x(1 + level * 0.05) (0.1 in new game plus); **heavy attack x1.833**; igni damage amplification (`igni_damage_amplifier`); new-game-plus x1.1 when the player is the victim. Ally NPCs are clamped to fractions of the target's health so they cannot trivialise or break fights (not needed for the player).
   - Damage type routing: `DamageHitsVitality/Essence/Morale/Stamina( type )` decides which pool the value drains. Humans use **vitality**, monsters/specters/mages use **essence** (`UsesVitality()`/`UsesEssence()`); steel swords do full damage to vitality targets, silver to essence targets, the other gets only the small "SilverDamage 1"/steel base (visible in the item defs: steel swords carry `SlashingDamage` plus `SilverDamage` 1; silver swords carry `SilverDamage` with `Slashing` ~1) [D/I].
6. **Global reductions and clamps**: `victim.ReduceDamage( action )` (quen shield, block...), invulnerability (all processed damage set to 0), immortality (clamp so health stays >= 1), `OneShotImmune` ability caps at max-1. Then the **direct** damage type (fall, scripted) is added as-is (signs with skill `magic_1` run it through `CalculateDamage`).
7. **Apply**: `ProcessActionDamage_DealDamage` subtracts from vitality/essence/morale/stamina; `ProcessActionDamage_ReduceDurability` wears the weapon/armour; `ProcessActionReaction` picks the hit animation, knockdown/stagger from effect infos, dismemberment/finishers (`CanDismember`, `CanPerformFinisher`: chances and conditions in those functions); `ProcessActionBuffs` applies the effects; quen consumption (`ApplyQuenBuffChanges`).
8. **Player as victim** extras: focus drain on being hit by `light_attack_focus_drain` 0.05, `heavy_attack_focus_drain` 0.1, `super_heavy_attack_focus_drain` 0.3 (reduced by skill `sword_s16`); health regen pause 2 s; quen interplay.

Difficulty [D, `common_abilities.xml`]: abilities `difficulty_CommonEasy/Medium/Hard/Hardcore` modify NPCs: `health_final_multiplier` add -0.5 / +0.1 / +0.2 / +0.8 and `damage_final_multiplier` add (none for easy) +0.4 / +1.3 / +2.3; hardcore also cuts `staminaRegen` mult by 0.2 and adds 10% resistance to force/burn/will/shock. Whether the multiplier is `1 + value` or `value` is [N]; the pattern "add" on an attribute otherwise at 1 suggests `1 + value`.

Level scaling [R]: NPC `NPC_RESIST_PER_LEVEL` 0.016; `ENEMY_BONUS_PER_LEVEL` is the ability `NPCLevelBonus`; the player gets per-level abilities `Lvl2`...`Lvl50` (`geralt_stats.xml`): vitality **+100** (levels 2-5), +80 (6-10), +60 (11-20), +50 (21-29), +30 (30-39), +25 (40-50), `attack_power` additive +4 (2-5), +3 (6-11), +2 (12-15), +1 after, `spell_power` mult +0.02..0.001. Base vitality is **3500**, stamina 100, air 100, focus 3, toxicity 100, encumbrance 60. XP table is `geralt_levelups.xml` (level 2 at 1000 total XP, 1000 per level to 10 then 1500, then 2000...; 1 skill point per level).

### 2.6 Signs, stamina, focus (adrenaline)
Files: `gameplay\items\spells\*.ws` (`signEntity.ws`, `aardEntity.ws`, `igniEntity.ws`, `quenEntity.ws`, `yrdenEntity.ws`, `axiiEntity.ws`), `player\playerWitcher.ws` (`CastSign`, `GetSignStats`, `GetTotalSignSpellPower`), `gameplay\ability\abilityManager.ws` (`DrainStamina`, `GetStaminaActionCost`), `gameplay\effects\effects\auto\staminaRegen.ws`, `regen\regenEffect.ws`, `player\states\combat.ws` [R].

- **Selecting and casting**: `SelectAard/Yrden/Igni/Quen/Axii` = keys 3/4/5/6/7; `ToggleSigns` = mouse wheel cycles; `CastSign` = Q (tap = cast, hold >= 0.2 s = channel for Igni/Axii-style continuous signs, `CastSignHold`). `CastSign()` is refused in the air. It spawns the sign **entity** from the template at the player (Aard spawns at the left weapon slot, the others at the player), calls `Init`, and the sign advances on animation events `cast_begin`, `cast_throw`, `cast_end` (and friendly variants when the target is friendly). The sign then spawns its projectile/area, costs stamina, applies effects.
- **Stamina cost of a sign** [R/D]: `DrainStamina( ESAT_Ability, ability = the sign's skill )` reads `stamina_cost` and `stamina_delay` from the sign ability in `geralt_skills.xml`: `magic_1` Aard, `magic_2` Igni, `magic_3` Yrden, `magic_4` Quen, `magic_5` Axii each **`stamina_cost` add 100, `stamina_delay` 0.5**. With `stamina` base 100 this means one cast empties the bar *unless* the maximum is raised elsewhere (levels, armour, mutagens, skills) or costs are scaled by `stamina_cost_modifier`/skill reductions [R function `GetStaminaActionCostInternal` adds `stamina_cost_modifier`]. I did **not** find where the displayed ~1/3 bar cost is produced. Open question: confirm the real max stamina value for Geralt; STAMINA_SEGMENT_SIZE = 10 exists (`gameParams.ws`) and a floor-to-segment timer runs after per-second drains [R]. If stamina ends at 0 while a sign is channelling, the sign aborts [R].
- **Channelled signs** (Igni continuous, Axii, Aard held in the "alt" scheme) drain per second via `GetStaminaActionCost( ..., dt )` with the sign's `stamina_cost_per_sec` and a multiplier [R].
- **Sign power**: `spell_power` attribute triple: `GetTotalSignSpellPower( skill )` = the sign's own skill value (+ skill penalty terms for the "wave" ult) + `spell_power_<sign>` attributes; the result is the damage `powerMod`. Base sign damage values: **Igni `FireDamage` 100** (+ burning effect, `burn_threshold` 2.2), Aard knockdown effect (no damage listed on `magic_1` base), **Yrden** slowdown `min_slowdown` 0.20..`max_slowdown` 0.45, trap duration 10 s, range 2.7 m (and `count` 8 trap points at `desiredSpacing` 0.5 in the entity), **Quen** shield duration 30 s, `shield_health` 200 (damage absorbed before the shield breaks; healing factor 0.2 for the healing variant), **Axii** duration 5 s (animals 30 s) with a confusion effect [D/R]. Igni/Aard power multipliers `IGNI_SPELL_POWER_MILT`/`AARD_SPELL_POWER_MULT` are 1.0 [R].
- **Stamina regeneration** [R]: an auto-regen effect runs while stamina < max. Per second points = `additive + multiplicative * maxStamina` from the `staminaRegen` attribute (combat) or `staminaOutOfCombatRegen` (out of combat) or `staminaRegenGuarded` while guarding in combat. Geralt's data [D]: `staminaRegen` base 1 / mult 0.1 / add 0; guarded mult 0.1; out-of-combat base 1, mult 1. So in combat about **10 stamina/s** (0.1 x 100) [I]; out of combat roughly 100/s (instant refill) [I, depends on the mult sum]; armour can add a bonus multiplier (`CalculatedArmorStaminaRegenBonus`). Every spend calls `PauseStaminaRegen( actionName, delay )`; regen resumes when all pause locks expire (dodge/parry/counter delays above). Critical states pause regen entirely.
- **Health regen**: `vitalityRegen` add 1, combat add 1 in data (tiny); real healing is potions/food/Quen/skills; regen pauses 2 s after being hit [D/R].
- **Focus / adrenaline**: three points max (`focus` base 3) [D]. Gain per melee hit on a hostile: `0.1 * ( 1 + focus_gain )` where `focus_gain` sums the weapon-attack ability gains (`attack_light` 0.05, `attack_heavy` 0.1, `attack_super_heavy` 0.025, `attack_speed_based` 0.025 in `basic_attacks.xml`) plus skill gains (`sword_adrenalinegain` +0.01 each etc.) [R/D]. Drain: hitting taking damage subtracts the `*_focus_drain` values above; out of combat the adrenaline drain effect bleeds focus after `ADRENALINE_DRAIN_AFTER_COMBAT_DELAY` 3 s using `focus_drain` [R]. Focus is **consumed** by rend (floor( charge * max )), whirl (1 initial + per second cost), and some skills; and **boosts** attack power: `sword_5` (battle trance) gives attack_power mult +0.1 *per focus point* [D].
- **Medallion / Witcher senses** (`Focus` action, RMB in exploration): toggles focus mode (highlights clues); sprint is disabled while active; code in `gameplay\focus\focus.ws`, `medallion.ws` [R, not read in depth].

### 2.7 Lock-on and targeting
Files: `player\playerTargeting.ws` (native `FindTarget` with in/out structs), `player\r4Player.ws` (`FindTarget`, `FindMoveTarget`, `ProcessLockTarget`, `SetTarget`, `HardLockToTarget`), `player\player.ws` (`ProcessLockTargetSelectionInput`), `player\playerInput.ws` (`OnCbtCameraLock`) [R/N].
- **Two target concepts**: the **move target** (the enemy the combat stance and camera frame; found automatically by `FindMoveTarget`) and the **display target / soft lock** (what the next attack will hit; chosen from the *action heading* = stick direction). A **hard lock** (`CameraLock`, Z) pins the camera and strafing to one enemy.
- Soft lock radius `softLockDist` **12 m** (player.ws default); enemy collection radius `findMoveTargetDistMax` **18 m**; near/far stance distance 10 m (15 m for tall monsters). Target scoring weights for non-actor soft-lock objects: angle 0.375/0.75, distance 0.275/0.125, distance-ring 0.35/0.125, sign casting uses a 6 m radius and the first weight set; the cone test uses half-angle cos 0.5 (60 deg) [R].
- Hard lock toggling [R]: press `CameraLock` (needs `IsThreatened()` or already locked, `EIAB_CameraLock` and `EIAB_HardLock` allowed, and a display target or move target): first press locks, second press unlocks. While hard-locked, **switching target** is by right-stick flick (gamepad) or by a mouse swipe: on PC the swipe must accumulate >= **350 px** (`targetLockSwitchMinSwipeDist`) in a consistent direction (dot > 0.8) within 0.2 s, with a **0.5 s cooldown** (`targetLockSwitchCooldown`) [R]. The new target is the best candidate in the swipe direction (`ProcessLockTarget`).
- Targeting is also driven by the native `FindTarget` which takes the player pose, the action heading, current target and a candidate list ("enemy collection") and returns the chosen actor and display target [N].

Port advice: implement soft lock as "best of enemies within 12 m scored by angle to stick/camera heading and distance", hard lock as a toggle with an enemy list sorted by angle for swapping, and let the camera's combat controller frame the locked target.

### 2.8 Ranged and items in combat (short)
`ThrowItem` (MMB, tap = quick-throw/crossbow shot, hold = aim state `AimThrow`: camera 1 m, pitch -40..40, "aiming" sensitivity), `ThrowCastAbort`; bombs (petards) with per-slot delays, crossbow bolts (`bolt` damage curve), usable items. Item use drains `usable_item_stamina_cost` (0). Not read in depth [R existence only].

---

## 3. Inventory, items and abilities: the data flow

### 3.1 The definitions database
The scripts never hard-code stats. The native **definitions manager** (`CDefinitionsManagerAccessor`, `game\definitionsManager.ws`) loads XML/CSV from the bundles and exposes: ability lookup (`GetAbilityAttributeValue( ability, attribute, out min, out max )`, `GetContainedAbilities`, `GetAbilityAttributes`, `ItemHasAttribute`), item definitions, custom definition nodes (`GetCustomDefinition( 'name' )`), loot tables, crafting recipes. Min/max pairs are rolled with `GetAttributeRandomizedValue` (random uniform per component) when `always_random` is not false.

Relevant files, all inside the bundles (list them with `Tw3.Tool ls gameplay/items`, read with `Tw3.Tool cat`). There is a parallel `*_plus` tree (`gameplay\items_plus`, `gameplay\abilities_plus`) with the New Game Plus variants (slightly different numbers); DLC trees add `dlc\<name>\data\gameplay\...` overlays (Hearts of Stone `ep1`, Blood and Wine `bob`, `dlc3..dlc18`) merged by the mount [D]:

| Table | What it defines |
|---|---|
| `gameplay\abilities\*.xml` | `<ability name=...>` nodes: tags and attributes with `type` = `base` / `add` / `mult`, `min`, `max`, optional `always_random`; `is_ability="true"` children nest other abilities. Files: `geralt_stats.xml` (`ConGeralt`, per-level `LvlN`), `geralt_skills.xml` (all skills: `sword_*`, `magic_*`, `alchemy_*`, perks, signs), `basic_attacks.xml` (attack names), `common_abilities.xml` (`all_NPC_ability`, `all_PC_ability`, difficulty), `effects.xml`, `effects_potions.xml`, `effects_mutagens.xml` (buff parameters), `monster_base_abl.xml`, `opp_base_abl.xml` (NPC archetype stats), `speed_config.xml` (movement speeds, `<custom>` node), `geralt_levelups.xml` (`<custom><leveling>` XP table) |
| `gameplay\items\def_item_*.xml` | `<abilities>` (item stat blocks like `Long Steel Sword _Stats`: `SlashingDamage base 24`, `armor_reduction base 25`, `weight`, `quality`) then `<items>`: each `<item name category price initial_durability max_durability enhancement_slots stackable grid_size equip_template equip_slot hold_slot ... localisation_key_name localisation_key_description icon_path>` with children `<tags>`, `<base_abilities><a>...</a></base_abilities>`, `<recycling_parts>`, `<anim_actions>` (draw/holster events and act names), optional `<item_level_min>` |
| `def_item_weapons*.xml`, `_secondary`, `_crossbow`, `_relic*`, `_mon`, `_npcweapons` | sword/crossbow/bolt/NPC weapon items; categories `steelsword`, `silversword`, `secondary`, `crossbow`, `bolt`, `petard` |
| `def_item_armor*.xml`, `_boots`, `_gloves`, `_pants` | armour pieces; `armor` attribute drives level (`GetItemLevel`) |
| `def_item_alchemy_*.xml` | potions, oils, mutagens, petards (bombs), repair kits, plus `*_recipes_*` alchemy recipes |
| `def_item_crafting_*.xml` | crafting schematics and recipes (`def_item_crafting_recipes.xml` 254 KB) |
| `def_item_ingredients/herbs/edibles/junk/misc/keys/books/notices/trophies/horse/quest/upgrades` | the rest of the item catalogue; `def_item_quality.xml` maps quality to the `quality` attribute (common 1, masterwork 2, magic 3, relic 4, set 5) |
| `def_loot_*.xml` | loot tables per actor class, container, monster, shop, herb, quest (`def_loot_shops.xml` is 580 KB; `def_loot_manager.xml` the registry) |
| `gameplay\globals\*.csv` | `economy_damagecurves.csv` (per category polynomial terms), `economy_tagmodifiers.csv`, `exp_mods.csv`, `quest_levels.csv`, `action_categories.csv`/`controls.csv` (interaction action names to localisation keys), `gameplay_tags.csv`, `physical_materials.csv`, `terrain_textures_physical_materials.csv`, `collision_matrix.csv` |
| `gameplay\globals\resources\gameplay.xml` | alias table: logical resource names to `.w2ent`/`.journal` paths (signs `gameplay\templates\signs\pc_aard.w2ent`, etc.) |

The `'global_params'` custom node read by `W3GameParams.Init()` (stamina costs, thresholds) was **not located** among the XML files; its constants appear as script defaults in `gameParams.ws` (listed in this document) [R].

### 3.2 From item name to stats
1. A script or quest does `inv.AddAnItem( 'Long Steel Sword' )`. The inventory (`components\inventoryComponent.ws`, 349 functions, mostly native imports) creates an item with a unique id (`SItemUniqueId`), quantity, durability, tags (from `<tags>`), and the **base abilities** from `<base_abilities>`, adding extras by quality (`Master _Stats` quality +2, `Relic _Stats` +4, ...), plus `Default weapon _Stats`.
2. Any stat query (`GetItemAttributeValue( id, 'SlashingDamage' )`, `GetItemAbilities`, `GetWeaponDTNames`, `GetItemBuffs`) sums the attribute over the item's abilities (and its **enhancements**, sockets: runes/glyphs/oils applied add abilities; `enhancement_slots`).
3. **Equipping** (`MountItem`, equip slots): items with `equip_template` instantiate a `.w2ent` (the visual) attached to slot `equip_slot` (e.g. `steel_sword_back_slot` when sheathed) and moved to `hold_slot` (`r_weapon`) on draw, driven by the `draw_event`/`holster_event` and `anim_actions` (act names) in the item. While *mounted*, an item's abilities apply to the player when `ability_mode` is `OnMount` (armour) or `OnHold` (weapons, only while drawn) [R/D].
4. The **player's stat** is then: sum over all active abilities (character `ConGeralt` + levels + skills slotted + equipped items + active potion/mutagen effects + global `all_PC_ability`) of each attribute [R/I].
5. **Item level** (`GetItemLevel`, `gameParams.GetItemLevel`) [R]: armour `1 + floor( ( armor - 25 ) / 5 )`; boots `1 + floor( ( armor - 5 ) / 2 )`; gloves `1 + floor( ( armor - 1 ) / 2 )`; pants `1 + floor( ( armor - 5 ) / 2 )`; silver sword `ceil( 1 + ( 1 + sum( dmg - 1 over six types ) - 90 ) / 10 )`; steel sword `... ( stat_min 25, stat_add 8 )` over seven types; then minus 1 (relic) or 2 (set/witcher gear), minus 1 for expansion gear, floor 1. The `economy_damagecurves.csv` (terms per category: gloves, boots, pants, armor, steelsword, silversword, secondary, bolt, petard) are a quadratic in an item level used by the **native** item generator [N, I] (three columns Term1..Term3, e.g. `steelsword` 0.58975, 0.03168, 0.000934: plausible `a + b*L + c*L^2` scaling, unverified).
6. **Durability**: weapons lose 0.26 per hit landed (armour 0.6 per hit received, split by body-part weights chest 50, boots 15, pants 15, gloves 10, miss 10), below 50% the item is "damaged", `GetDurabilityMultiplier` scales damage/armour per difficulty (table built in `GetDurMult` setup near line 500 of `gameParams.ws`).
7. **Alchemy**: potions are items with a `base_abilities` that become **effects** (`gameplay\effects\effects\potion\*.ws`) when drunk; toxicity (100 max) rises per potion and blocks drinking above thresholds (`TOXICITY_DAMAGE_THRESHOLD` 0.5) [R]. Oils add a temporary ability to a sword vs a monster category (ammo count; applied bonus is `MonsterCategoryToAttackPowerBonus` and armour-reduction percent in the damage pipeline). Four potion quick-slots (`POTION_QUICKSLOTS_COUNT` 4), keys R/F/T/Y [R].
8. **Skills**: `geralt_skills.xml` defines each skill as an ability; the player picks skills into slots (the `W3PlayerAbilityManager`, 138 KB) with skill points from levelling (1 per level); a skill's `level` (1..N) multiplies its XML values in the code (`GetSkillAttributeValue(...) * GetSkillLevel(...)` is the common idiom) [R]. Mutagens add colour-coded bonuses. Mutations (`EPMT_Mutation1..12`) are gated and rare in the White Orchard slice.

Port advice: parse the ability XML into a `Dictionary<string, Ability>` once (mount-side, since it is bundle data; the game project is not allowed file IO and reads `mount://` resources), expose `AttributeSet.Get( name )` returning the triple, and build `Stats` = sum over the active ability list. Items/inventory only need: name, category, tags, quantity, durability, base ability list, equip slot. Everything else (level, damage curves, alchemy) can be layered later.

---

## 4. Input: action names and default PC bindings

Sources: `bin\config\r4game\user_config_matrix\pc\input.xml` (the *rebindable* groups: each `Var` maps a UI row to one or more action names) and `bin\config\r4game\legacy\base\input_qwerty.ini` (contexts with `IK_<key>=(Action=<name>[,State=...][,IdleTime=...])` lines; AZERTY/QWERTZ variants differ only in the letter keys) [R]. `State=Axis,Value=±1` writes an analog axis; `State=Duration,IdleTime=t` fires after the key is held `t` seconds (the "hold" actions); `Reprocess` reports the action to lower contexts too.

### 4.1 Contexts
An input *context* is active per game state (`theInput.GetContext()`): `Exploration` (and `ScriptedAction`, `JumpClimb`), `Combat`, `Swimming` (`Diving` derives from it), `Horse`, `Boat`, `BoatPassenger`, `Scene`, `RadialMenu`, `ThrowHold`, `ThrowHoldChain`, `Photomode`, plus Ciri variants (`Exploration_Replacer_Ciri`, `Combat_Replacer_Ciri`, `Horse_Replacer_Ciri`), `Death`, `LootPopup`, `TutorialPopup`, `FakeAxisInput`. Contexts compose shared blocks with `DERIVED_FROM` (the `BASE_*` blocks below).

### 4.2 Default PC bindings (QWERTY), by function
| Function | Action name(s) | Default key | Context notes |
|---|---|---|---|
| Move | `GI_AxisLeftX`, `GI_AxisLeftY` (`MoveForward/Backward/Left/Right` aliases) | W / S / A / D (Axis +1/-1) | all movement contexts (`BASE_CharacterMovement`) |
| Look | `GI_MouseDampX`, `GI_MouseDampY` | mouse X / Y | `BASE_CameraMovement` |
| Sprint (hold) | `Sprint` | Left Shift | `BASE_CharacterMovementWithSprint`; in `Horse` Shift is `Canter`/`Gallop` |
| Sprint toggle | `SprintToggle` | none by default (rebindable) | pc input.xml row |
| Walk toggle | `WalkToggle` | Left Ctrl | Exploration, Horse |
| Jump / interact-traversal / roll | `Jump`, `ExplorationInteraction`, `Roll` | Space | Exploration, JumpClimb, Ciri |
| Roll (combat) | `CbtRoll` | Space | Combat |
| Dodge | `Dodge` | Left Alt | Combat |
| Double-tap evade | `MovementDoubleTapW/S/A/D` | W/S/A/D double tap | Combat |
| Camera hard lock | `CameraLock` | Z | Exploration, Combat, Swimming, Horse, Boat |
| Fast attack | `AttackWithAlternateLight` (+ `AttackLight`, `Finish`, `Finisher`) | Left Mouse | Exploration, Combat |
| Strong attack | `AttackWithAlternateHeavy` (+ `PCAlternate` modifier) | modifier Left Shift + Left Mouse (`AttackWithAlternateHeavy` has no default key of its own) | Exploration, Combat |
| Whirl / rend (hold) | `SpecialAttackWithAlternateLight` / `...Heavy` | hold Left Mouse 0.2 s (+ modifier for heavy) | |
| Guard / parry / counter | `LockAndGuard`, `Guard`, `Alternate` | Right Mouse | Combat |
| Focus (Witcher senses) | `Focus` | Right Mouse | Exploration, Swimming, Horse, Boat (not Combat) |
| Cast sign | `CastSign` (tap), `CastSignHold` (hold 0.2 s) | Q | `BASE_Signs`; `VehicleCastSign` on horse |
| Select sign | `SelectAard`, `SelectYrden`, `SelectIgni`, `SelectQuen`, `SelectAxii` | 3, 4, 5, 6, 7 | |
| Cycle sign | `ToggleSigns` | Mouse wheel | |
| Throw / crossbow | `ThrowItem`, `ThrowItemHold` | Middle Mouse (hold 0.2 s) | `BASE_Items`; `ThrowCastAbort` = Space in `ThrowHold`; horse variants `VehicleItemAction`... |
| Draw steel / silver | `SteelSword`, `SilverSword` | 1 / 2 (tap) | `BASE_DRAW_SWORDS` |
| Sheathe | `SwordSheathe` (any), `SwordSheatheSteel`/`...Silver` (hold 0.3 s) | C; hold 1 / hold 2 | |
| Apply oil | `OilSteelKB`, `OilSilverKB` | hold 1 / hold 2 (0.3 s) | |
| Potions 1-4 | `DrinkPotion1..4` (tap), `DrinkPotion1Hold..4Hold` (hold 0.3 s) | R, F, T, Y | |
| Radial menu | `RadialMenu` | Tab | in the radial menu: `OpenMeditation` Space/MMB, `ConfirmRadialMenuSelection`, `CloseRadialMenu` |
| Interact (all contextual prompts) | `Interact`, `Talk`, `Use`, `UseDevice`, `Container`, `Open`, `Close`, `Take`, `Examine`, `FastTravel`, `GatherHerbs`, `MountHorse`, `EnterBoat`, `Push`, `Pull`, `Lock`, `Unlock`, `Finish`, `PetDog`, `InteractHold` (hold 0.1 s) and ~60 more (the list is in `input.xml` row `Interaction`, with localisation keys in `gameplay\globals\controls.csv`) | E | `BASE_INTERACTIONS_KEYBOARD`; `Finish`/`Finisher` also LMB |
| Summon horse | `SpawnHorse` | X | Exploration, Combat |
| Horse speed | `Canter` (tap), `Gallop` (hold 0.3 s) | Left Shift | Horse |
| Horse stop / jump / dismount / kick | `Stop`, `HorseJump`, `HorseDismount` (hold 0.3 s), `HorseKick` (Alt hold 0.3 s) | X, Space, E, Alt | Horse |
| Boat | `GI_Accelerate`, `GI_Decelerate`, `BoatDismount`, `VehicleItemAction` | Left Shift, S, E, MMB | Boat |
| Dive | `DiveDown` / `DiveUp` | C / Space | Swimming (and `JumpClimb` for DiveDown) |
| Character panel | `PanelChar` | K | `BASE_PanelsShortcuts` |
| Inventory | `PanelInv` | I | |
| Map | `PanelMapPC` | M | |
| Hub menu | `HubMenu` | Enter | |
| Journal | `PanelJour` | J | |
| Bestiary, Alchemy, Glossary, Gwent decks | `PanelBestiary`, `PanelAlch`, `PanelGlossary`, `PanelGwintDeckEditor` | B, L, G, H | |
| Meditation, Crafting | `PanelMeditation`, `PanelCrafting` | N, O | |
| Toggle HUD | `ToggleHud` | Home | |
| Track quest / highlight objective | `TrackQuest`, `HighlightObjective` | V | `BASE_JOURNAL_AND_QUEST_MANAGE` |
| Photo mode | `EnablePhotoMode` | U (exit: Escape = `DisablePhotoMode`) | `BASE_CameraMovement` |
| Screenshot | `ScreenshotRequested` | Print Screen | |
| In-game menu | `IngameMenu` | Escape | Scene context |
| Dev | `Debug_KillTarget` NumPad2, `Debug_KillAllEnemies` NumPad1, `Debug_TeleportToPin` NumPad4, `DebugInput` P, `PanelFakeHud` O, `ShowDeveloperMode` F5, `ShowDeveloperModeAlt` Alt | | `BASE_DEBUG`, not for the port |

Notes: the `input.xml` groups conflict-tag overlapping actions (`input_overlap1..4`): Sprint with `PCAlternate`/Gallop; Space (`Jump`, `Roll`, `ExplorationInteraction`, `HorseJump`) with Dodge/CbtRoll/DiveUp; Interaction with horse dismount; Focus with LockAndGuard. A rebinding UI must prevent assigning keys that collide *within a tag group's contexts*.
Gamepad names (for a later pad layer): `IK_Pad_A_CROSS` Gallop/CbtRoll/Dash, `B_CIRCLE` Jump/Dodge/Roll, `X_SQUARE` attack light/dive down, `Y_TRIANGLE` attack heavy, `RightTrigger` cast sign, `LeftTrigger` guard, `LeftThumb` summon horse/kick, `RightThumb` camera lock, `RightShoulder` throw item. Left stick axes `GI_AxisLeftX/Y`, right stick axes drive the camera and target switching.

---

## 5. Proposed C# component breakdown for `thewitcher3`

Constraints (project `CLAUDE.md`): whitelisted code (no reflection, no `System.IO`), tabs with spaces inside parentheses, engine inches (convert with `Tw3Units`), resources via `mount://witcher3/...`, the mount supplies models/animations but **no animation graph**: `SkinnedModelRenderer` with `UseAnimGraph = false` plus `SetBoneTransform` (see `GAME_ROADMAP.md`). Data tables (abilities, items, speed config) must therefore reach the game project as **mount-served text** (the mount can serve Text/Binary resources); add a small mount-side resource type that serves the parsed XML/CSV as JSON, or the raw text, and parse it in the game.

Existing: `Tw3Player` (placeholder `PlayerController` wrapper), `Tw3Bootstrap`, `Tw3WorldLoader`, `Tw3Units` in `Code\Tw3Game.cs`, `Code\Tw3World.cs`. Evolve rather than replace: keep `PlayerController` for capsule collision, ground snapping, stairs and gravity; drive it with a custom `Move` call (it exposes `Velocity`/`WishVelocity` and an IsOnGround check) instead of `UseInputControls`.

| Component / class | Responsibility | Source behaviour (section) | Depends on |
|---|---|---|---|
| `Tw3Data` (static + loaded resource) | Parsed definitions: `AbilityDb`, `ItemDb`, `SpeedConfig`, level table; `Attr( name )` triple type `AttrValue { Base, Add, Mult }` with `Calc()` | 3.1 | mount text resources |
| `StatSheet` (component) | Active ability list, `Get( attr )` sums (base/add/mult), resource pools (vitality, stamina, air, swimming stamina, focus, toxicity), regen/pause locks, level/XP | 2.5, 2.6, 3.2 | `Tw3Data` |
| `Tw3Input` (static helper over `Input`) | Action names -> s&box `Input.Pressed/Down`; hold detection (0.2/0.3 s), double tap, sprint/walk toggles, input context stack (`Exploration`, `Combat`, `Swimming`, `Horse`, UI) | 4 | `InputActions` (s&box project input config mirrors the table) |
| `PlayerLocomotion` | Section 1.1: input vector in camera space, sprint/run/walk selection, absolute speed table (2.0 / 5.38 / 6.66 m/s), stop debounce, slope/encumbrance rules; writes the desired velocity to `PlayerController` | 1.1 | `Tw3Input`, `StatSheet`, `CameraRig` |
| `PlayerMovementStates` | The exploration state machine as an enum + per-state methods: `Idle`, `Jump`, `Fall`, `Land`, `Roll`, `Slide`, `Climb`, `Traverse`, `Swim`, `Ragdoll`; transitions as in 1.2; fall damage rule (7/9, 12/15 m) | 1.2, 1.3 | `PlayerLocomotion`, `StatSheet` |
| `ClimbProbe` | Sweep traces for vault/ledge detection and the six height classes (0.3-0.75 ... 3.0-4.0 m), headroom 1.8 m | 1.2 | physics traces |
| `WaterSensor` | Water depth and submerge depth (from the mount's water planes / a trigger), thresholds 1.3 / 1.1 / -2.1 / -1.2, air drain, drowning | 1.3 | world water data |
| `CameraRig` | Third-person orbit: presets (3.3125 m, offset up 0.225), pitch clamps per mode, yaw damping, collision sweep, combat framing, indoor zoom, sprint shake, fade of the player when too close | 1.5 | `PlayerController` camera or own `CameraComponent` |
| `TargetingSystem` | Soft lock (12 m, angle/distance scoring), hard lock toggle, swipe/flick switching (350 px, 0.5 s), move target, stance (Normal/AlertFar/AlertNear/Guarded at 10/15/18 m) | 2.7 | enemies registry |
| `CombatController` | Action buffer (one pending action), attack/dodge/roll/parry/counter/sign/item action dispatch, combo/aspect selection, hit window, evade lengths (3.5/6.5 m), parry and counter windows, stamina/focus spending | 2.2-2.4 | `TargetingSystem`, `StatSheet`, `WeaponHolder`, `AnimationDriver` |
| `DamageSystem` (static) | The pipeline of 2.5: `DamageAction` data class, `Process( action )`, crit, power mod, resists, durability, reaction request, death | 2.5 | `StatSheet`, `Tw3Data` |
| `Damageable` (component on every actor) | Receives `DamageAction`, owns that actor's `StatSheet`, triggers hit reactions, death, ragdoll | 2.5 | `DamageSystem` |
| `WeaponHolder` + `WeaponHitTrace` | Draw/sheathe steel/silver, equipped weapon entity, sword-trace window (swept capsule between bone positions per frame inside the animation's hit window), de-duplicates hits per swing | 2.1 | `Inventory`, animation events |
| `SignCaster` + `SignEntity` prefabs | Aard/Igni/Yrden/Quen/Axii: spawn, costs, channel, damage with spell power; Quen shield absorb 200, Yrden area slow 20-45%, Igni cone fire 100 + burning, Aard force wave knockdown, Axii confusion | 2.6 | `StatSheet`, `DamageSystem`, effects |
| `EffectManager` | Buffs/DoTs (burning, bleeding, poison, stagger, knockdown, potions): duration, tick, stacking | 2.5, 3.2 | `StatSheet` |
| `Inventory` | Items (id, name, quantity, durability, tags, abilities), equip slots and mount, add/remove, level calc, repair; quick-slots (potions, signs, throwables) | 3 | `Tw3Data` |
| `AnimationDriver` | Plays mount animation sets onto the skinned renderer (bone-merge parts), clip selection by locomotion state/speed with blending and root-motion handling, event timeline (hit window, step, action blend) | 1, 2 | mount `AnimLoader` |
| `HorseController` | Rider mount/dismount, discrete gait with the four absolute speeds, steering, stamina break, jump | 1.4 | `PlayerLocomotion` |
| `Tw3Hud` (Razor) | Vitality, stamina, focus bars, sign wheel/active sign, target info, interaction prompt, minimap later | 2.6 | `StatSheet`, `TargetingSystem` |
| `InteractionSystem` | Finds `Interactable` components in range, shows the prompt, runs `E` actions (talk, loot, open, mount, pick herbs) | 4 | placement data |

### Ordered build list for the White Orchard slice
Each step ends with something testable in the editor with `play_start`. Items marked (M) need mount work first.

1. **Units, input and controller baseline.** Finish `Tw3Input` with the action map and context stack; replace `UseInputControls` with `PlayerLocomotion` driving `PlayerController` with absolute speeds (2.0 / 5.38 / 6.66 m/s in `Tw3Units`), sprint hold/toggle, walk toggle, camera-space direction, 0.15 s stop debounce. Test: walk the village at the three speeds.
2. **CameraRig.** Orbit camera with the Default preset, pitch -38..38, yaw damping, collision sweep, far plane (already 200 000), indoor zoom, player fade when close. Test: no clipping through walls at the White Orchard houses.
3. **Collision confidence check.** Confirm what collision the mount's meshes provide (the roadmap lists "visual-mesh triangles only"; terrain collision exists in the loader). Climb, jump and landing all depend on it. (M) if static-mesh colliders are missing.
4. **Jump, fall, land, fall damage** (`PlayerMovementStates`): jump with the defaults, coyote-free landing states, fall damage (7/9 m), slide on slopes >= 55 degrees, no stamina. Test: jump off the hill near the village, check damage at 8 m.
5. **`Tw3Data` + `StatSheet`** (M: expose the ability/item XML as text resources). Load `geralt_stats.xml`, `common_abilities.xml`, `basic_attacks.xml`, `speed_config.xml`; spawn Geralt with `ConGeralt`, `all_PC_ability`, `Lvl1..N`; show vitality/stamina in a debug HUD. Verify the attribute-sum assumption by printing stats.
6. **`AnimationDriver` v1** (depends on the mount's phase 5): idle/walk/run/sprint locomotion clips with speed blending, root motion off (the controller owns motion), the Geralt rig and parts (M).
7. **Swimming**: water depth sensor (M: water planes from the world data), swim state with the 1.3 m rule, `swimmingStamina`, air, dive.
8. **Climb/vault**: `ClimbProbe` sweeps, the six height classes, a procedural climb (teleport-with-lerp) first, animation later; ladders via placed edges (M: decode the exploration edge components).
9. **Inventory + equipment**: `Inventory`, steel and silver swords from the item defs, draw/sheathe (1/2/C), weapon entity attached to the hand/back slot (M: attach points by bone name), `Starting Armor`.
10. **Targeting + combat core**: `TargetingSystem` (soft/hard lock), `CombatController` with light/heavy attacks as timed clips, `WeaponHitTrace`, a minimal `Damageable` enemy (drowner/bandit) with `DamageSystem` (power mod, resist points/percent, crit, heavy 1.833 shaping).
11. **Dodge, roll, parry, counter**: evade lengths 3.5/6.5 m, direction classes, i-frames window, parry and counter window with the counter spam rule, stagger and knockback; stamina/focus bookkeeping.
12. **Signs**: Aard and Igni first (damage with spell power, stamina costs, regen pause), then Quen (shield 200 / 30 s), Yrden, Axii; sign wheel and `ToggleSigns`.
13. **Enemy AI v1** (the behaviour-tree folder is 437 files; do not port): a small state machine (approach, circle, attack, retreat, flee) using the same attack-name abilities for damage; spawn from the world placement data (M).
14. **Effects and potions**: bleeding, burning, stagger, knockdown, a few potions (Swallow, Thunderbolt), oils on swords, toxicity.
15. **Horse** (Roach): mount, four gaits, steering, stamina break, summon (X).
16. **HUD and menus** (Razor): bars, sign indicator, enemy health, interaction prompts, quick inventory (Tab/I), character sheet with skill slots (K).
17. **Interaction system and the first quest hooks**: `E` interactions, loot containers (`def_loot_containers.xml`), NPC dialogue stubs (M: `.w3strings` still undecoded), fast travel signposts.
18. **Polish pass**: combat camera framing by enemy count, combo aspects, finishers (`CanPerformFinisher`), dismemberment, camera shake and hit effects.

### Risks and open questions to resolve early
- **Attribute aggregation** (section 2.5) is native: verify the multiplicative start value and aggregation against a displayed stat (character panel) or by in-game comparison.
- **Stamina scale** (2.6): sign cost 100 vs stamina max 100 looks wrong; find where Geralt's real maximum or cost scaling is set before tuning.
- **Editable defaults vs shipped overrides**: all `m_*` values above come from script defaults; the real values live in the player entity's component properties. Dump `characters\player_entities\geralt\*.w2ent` (the `Tw3.Tool cr2w-dump` command works, as it did for `new_camera.w2ent`) to confirm the ones that matter most: jump, climb, slide, land.
- **Animation-driven motion**: jump arc, climb, landing and dodge distances are root-motion in the original. With `UseAnimGraph = false` the mount's custom animation player must expose root motion (the animation notes say root is held at bind and Trajectory subtracted), or the port must use procedural motion with the distances above.
- **Combat timing**: the attack hit windows, combo transitions and parry/counter windows are authored in `.w2beh` graphs and animation events (`.w2anims` events), not in script. Decoding animation events from the mount is a prerequisite for faithful combat feel; until then use fixed windows per clip.
- **Combat camera curves** are `CCurve` chunks in `new_camera.w2ent` and not decoded.
- Not read in depth: hit-reaction selection, finishers/dismemberment rules, NPC behaviour trees, Quen/Yrden/Axii entity details, effect classes, Gwent, alchemy UI, saving. These are listed so nobody mistakes the gaps for "nothing there".

## Appendix: file pointers (relative to `scripts\game\` unless noted)
| Topic | Files |
|---|---|
| Locomotion, speed | `player\movement\locomotionDirectController.ws`, `player\player.ws`, `player\r4Player.ws` (`CanSprint`), `player\playerInput.ws` |
| Exploration states | `explorations\exploration_movement_system\explorationStateManager.ws`, `explorationStateAbstract.ws`, `explorationMover.ws`, `explorationInput.ws`, `explorationSharedData.ws`, `explorationClimbOracle.ws`, `climb\climbProbe.ws`, `exploration_substates\explorationState{Idle,Sprint,Jump,Land,StepLand,Roll,Slide,Climb,Interaction,AirCollision,Pushed,StartFalling,WallSlide}.ws` |
| Fall damage | `actor.ws` (`ApplyFallingDamage`, defaults lines 75-79) |
| Swimming | `player\states\swimming.ws`, `gameplay\effects\effects\damageOverTime\drowningEffect.ws` |
| Horse | `vehicles\horse\horseComponent.ws`, `vehicles\horse\states\exploration.ws`, `vehicles\horse\horseManager.ws`, `vehicles\vehicleComponent.ws` |
| Camera | `cameras\combat\customCamera*.ws`, `cameras\exploration\*.ws`, `cameras\r4CameraDirector.ws`; data `gameplay\camera\new_camera.w2ent` (bundle) |
| Combat actions | `player\playerInput.ws`, `player\r4Player.ws`, `player\playerWitcher.ws`, `player\states\combat.ws`, `combatSword.ws`, `combatSteel.ws`, `combatSilver.ws`, `combatFists.ws`, `player\combos\*` |
| Damage | `gameplay\damage\damageManagerProcessor.ws`, `damageManagerTypes.ws`, `gameplay\actions\baseAction.ws`, `attackAction.ws`, `gameParams.ws` |
| Stats, abilities | `gameplay\ability\abilityManager.ws`, `PlayerAbilityManager.ws`, `NonPlayerAbilityManager.ws`, `abilityManagerTypes.ws`, `characterStats.ws`, `attributeManager.ws`, `types.ws` (`CalculateAttributeValue`) |
| Regen/effects | `gameplay\effects\effects\auto\*.ws`, `regen\regenEffect.ws`, `gameplay\effects\effectManager.ws` |
| Signs | `gameplay\items\spells\*.ws` |
| Targeting | `player\playerTargeting.ws`, `player\r4Player.ws`, `player\player.ws` |
| Inventory, items | `components\inventoryComponent.ws`, `gameplay\items\*`, `definitionsManager.ws`, `gameParams.ws` |
| Input config | `bin\config\r4game\user_config_matrix\pc\input.xml`, `bin\config\r4game\legacy\base\input_qwerty.ini` (+ `_azerty`, `_qwertz`), `explorations.ini`, `gameplay.ini` |
| Data tables (in bundles) | `gameplay\abilities\*.xml`, `gameplay\items\*.xml`, `gameplay\globals\*.csv`, `gameplay\globals\resources\gameplay.xml`, `gameplay\camera\new_camera.w2ent` |
