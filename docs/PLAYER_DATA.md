# Player data: shipped values for Geralt, read from the install

Written 2026-11-07. This closes the "editable defaults vs shipped overrides" and several other open items of `GAME_SYSTEMS.md` (section "Risks and open questions"). Everything below came from the install by running the `player-*` commands of `Tw3.Tool` (`Tw3.Tool\PlayerDataProbe.cs`) or from reading the shipped config files and the loose scripts under `content\content0\scripts`. Numbers and names only; no script text and no game files are copied. Nothing here was run in the engine.

Marks: **[V]** verified by running the tool on the install (command given). **[R]** read in a script or config file. **[A]** assumed or inferred; stated as such.

## 1. The player entity does not override any script tuning value [V]

`characters\player_entities\geralt\geralt_player.w2ent` (622,319 bytes, 193 chunks, CR2W v164). Dumped in full with `player-dump` and `player-chunks`.

- Chunk 1 is the scripted class `W3PlayerWitcher`. Its serialized properties are only: tags, streaming distance, id tag, display name (string id 163367), voice tag `GERALT`, the two hi-res shadow flags, sound listener name, five handles (ability manager, effect manager, input handler, weapon holster, level manager, reputation manager), `itemsPerLevel` (24 item names), `craftingSchematics` (33), `unlockedAppearances` (29), `alchemyRecipes` (14), the five sign templates, `itemSlots` (32 ids) and a horse manager handle. No `m_*` movement value, no `softLockDist`, no camera or combat constant is serialized. Properties equal to the class default are not stored in CR2W, so every such value is the script default.
- The exploration states (`CExplorationStateJump`, `...Climb`, `...Slide`, `...Land`, and the others) are not components of the entity: the component list is animation, mesh, physics agent, colliders, sound, effects, attack ranges, journal paths and stat params only. So the `m_*` numbers in `GAME_SYSTEMS.md` section 1.2 **are the shipped values** unless a config file overrides them (section 2). [V for the entity; A that the loose `.ws` match the cooked `cookedfinal.redscripts`: that file contains the same identifiers (checked with a byte search for three of them), the compiled defaults were not decoded.]
- The parent template is `characters\base_entities\man_base\player_base_m\player_base_m.w2ent` (class `CActor`). Its physics agent component carries no capsule or step values either. Entity-level overrides on the agent component are `defaultSpeedConfigKey`, `snapToNavigableSpace`, `movementAdjustor`, `triggerChannels`.
- `defaultSpeedConfigKey` = `player` [V]. So the `player` row of `speed_config.xml` is the one that applies.
- `usedDifficultyMode` in the template is `EDM_Medium`; the five `difficultyAbilities` lists are empty (filled at runtime by the native `SetInitialStats`).

### Components and params worth knowing [V]
| Item | Value |
|---|---|
| Stat pool maximums in the template (`statPoints`) | vitality 3500, stamina 100, toxicity 100, focus 3, air 100, swimmingStamina 100 (current = max except toxicity and focus) |
| Template resistances | physical, fire, frost, shock, force, will: 0 base; bleeding and poison percent base 0.25 (matches `ConGeralt`) |
| Character stats param (`CCharacterStatsParam`, name `geralt_player_abilities`) | abilities `ConGeralt`, `GeraltSkills`, `NoCloseCombatCheat`; override of the inherited list = true |
| Character controller param | base virtual radius 0.55; `CombatCharacterRadius` 0.70, `CloseCombatCharacterRadius` 0.35, `SwimmingRadius` 1.0, `QuenBubble` 1.5, `Crossbow` 1.3; collision prediction on (movement add 2, mul 5) |
| Virtual controllers (capsules) | `MainCollider`: height 1.6, radius 0.38, offset (0, 0.12, 0.10), collision response on; `CollisionGrabberLeft/Right`: height 1.6, radius 0.32, offsets (-/+0.15, 0.25, 0.10), grab groups Destructible/Fence/BoatDestruction (the main collider lists Fence and Destructible); `Crossbow` (bone `l_weapon`, h 0.41, r 0.20) and `Signs` (bone `l_weapon`, h 0.5, r 0.20) both disabled by default |
| Agent skeleton / steering | `man_base.w2rig`, steering `pc_steering.w2steer`, default behavior slot node `Exploration`, extra instance slot `Cutscene` |
| Sound emitter | max distance 31, events `set_entity_gender_male`, `set_entity_name_geralt` |
| Reaction scene actor cooldown | 30 s |
| Creature data (inventory preview camera) | camera distance 1.5, look-at Z 1.0, yaw 190, pitch 10 |
| Level manager | level 1, 100 level definitions, 2 point pools |
| Skills | 102 skill slots in the array, 86 named skill types; the 15 base skills (`S_Sword_1..5`, `S_Magic_1..5`, `S_Alchemy_1..5`) and two more start at level 1, the rest at 0 |
| Skill slots | 12; unlock levels 1 (unlocked), 2, 4, 6, 8, 10, 12, 15, 18, 22, 26, 30 |
| Mutagen slots | unlock levels 2, 9, 16, 28 |
| Default equipment (`CEquipmentDefinition`) | pants `Body underwear 01`, armor `Body torso medalion`, gloves `Body palms 01`, boots `Body feet 01`, head `head_2`, hair `Preview Hair`; no default steel or silver sword |

### Attack ranges (`geralt_player_attack_ranges`, plus `man_base_attack_ranges`) [V]
Cone ranges are metres; height is the vertical extent; position Z is the cone origin height (1.15 where given).

| Name | Shape | Range | Height | Angle |
|---|---|---|---|---|
| `slash_short` | cone | 1.6 | 2.0 | 110 |
| `slash_long` | cone | 1.9 | 2.0 | 110 |
| `fist_short` | cone | 1.2 | 2.0 | 60 |
| `single_slash_short` | cone | 1.6 | 2.0 | 60 |
| `specialattacklight` (whirl) | cone | 1.2 | 2.0 | 360 |
| `thrust` | box | 1.8 | 2.0 | - |
| `runeword2_light` | cone | 2.3 | 2.0 | 360 |
| `runeword2_heavy` | box | 3.8 | 2.0 | width 1.3 |
| `horse_left/right` and the `_1`, `_2`, `_high` variants | cone | 1.5 | 2.5 (1.0 for `_high`) | 90, angle offset +/-75, origin Z 1 (2 for `_high`) |
| man base: `base`, `basic_strike`, `rangeNormal` | cone | 1.6, 1.6, 1.8 | 0.9 | 110 for `basic_strike` |

## 2. Shipped config overrides of script defaults [V read, R used]

The install has `bin\config\base\gameplay.ini` (87 lines) and the matrix `bin\config\r4game\user_config_matrix\pc\gameplay.xml`. This build is the next-gen update (the scripts have a `RemasterCombat` config group). The ini values are applied to the player on load by `InitRemasterSettings` / `SetPlayerCameraPreset` (`player\r4Player.ws`), so they replace the script defaults below. **These supersede the numbers in `GAME_SYSTEMS.md` where they differ.**

| Key | Shipped value | Script default / note |
|---|---|---|
| `[RemasterCombat] TargetLockSwitchCooldown` | **0.25 s** | script default 0.5 s (`GAME_SYSTEMS` 2.7 said 0.5) |
| `JumpCooldown` | 0.3 | setter only; no script default found |
| `LandAddCoef` / `LandAddTimeCoef` / `LandAddTimeCoefFast` | 1 / 1 / 2 | run landing scale factors (`SetLandAdd*` in `explorationSharedData.ws`) |
| `LandAddCoefWalk` / `LandAddTimeCoefWalk` | 0.7 / 1.75 | walk landing |
| `UseNewGapClosers`, `GapCloserUseNewAnimations` | true, true | `GapCloserPredictTime` 0.8 |
| `UseNewAnimations`, `RemasterLadderFeatures`, `RemasterLadderAnims` | true, true, true | |
| `ClimbDistance` 2, `ClimbNewSlide` true, `ClimbUseDestinationMotionBlend` true, `ClimbNewProbe` true, `ClimbReverseFeet` true | as listed | the matrix's preset "new_climb" has the same values; "legacy_climb" turns them off (`ClimbDistance` 0). `AutoClimbObstacles` and `...WithoutSprint` are false in both presets. The climb probe takes the new code path when `ClimbNewProbe` is true |
| `[Gameplay] CombatStyle` | **1 = Modern** (0 = Standard) | the combat input rules in `GAME_SYSTEMS` section 2.2 describe the standard style; modern combat (`SetModernCombat`) changes attack aiming and is the shipped default |
| `TargetLockStyle` | 1 = Modern | `TargetLockCameraSpeed` 1 (fast lock camera) |
| `UseMovementForKBM` | true | keyboard movement drives targeting |
| `EnableUberMovement` | true | menu option "movement response alternative"; disabled by the matrix when modern combat is on (`disableIfModernCombat` tag) |
| `AutoCameraCenter`, `SoftLockCameraAssist` | true, true | |
| `EnableAlternateExplorationCamera` | **2 = modern** (0 original, 1 close) | see section 4 |
| `EnableAlternateCombatCamera` | 2 = dynamic (1 close, 0 original) | `EnableAlternateHorseCamera` 0, `EnableAlternateSignCasting` 0 |
| `[Controls] LeftStickSprint` | true | gamepad only |
| `AutomaticFinishersEnabled` | true | `LowHPAutoHealThreshold` 50, `LowHPAutoHealMultiplier` 50 (accessibility preset 2 = custom) |
| `[RemasterExplCam] EnableNewExplCam` | false | the legacy debug camera; see section 4 |

Unchanged from the script text (so `GAME_SYSTEMS.md` stands): `targetLockSwitchMinSwipeDist` 350 (no config key), the exploration state constants, speeds, stamina and damage constants.

## 3. Speed table [V]
`player-speed` (reads `gameplay\abilities\speed_config.xml`, the file the entity points at with key `player`):

| key | walk abs | slow run abs | fast run abs | sprint abs | rel (walk, slow, fast, sprint) |
|---|---|---|---|---|---|
| `player` | **2.0** | **5.38** | **5.38** | **6.66** | 0.6, 0.99, 1.0, 1.5 |
| `horse` | 1.775 | 3.19 | 6.12 | 12.08 | 1, 2, 3, 4 |
| `man` | 2.0 | 2.25 | 5.34 | 6.66 | 1, 2, 3, 4 |
| `woman` | 1.99 | 2.5 | 5.38 | 6.66 | 1, 2, 3, 4 |
| `wolf` | 1.24 | 6.0 | 6.1 | 6.2 | 1, 2, 3, 4 |
| `ghoul` | 2.6 | 7.9 | 7.91 | 7.92 | 1, 2, 3, 4 |

The player's slow run and fast run are the same absolute speed (5.38 m/s); only the relative value differs (0.99 vs 1.0). Metres per second.

## 4. Camera [V]
`gameplay\camera\new_camera.w2ent` re-dumped with `player-table`; every value in `GAME_SYSTEMS` section 1.5 that was checked matched: presets Default distance 3.3125, offset (0, 0, 0.225); Near 1.5, (0.2, 0, 0.3); Far 2.8, (0.2, 0, 0.5); manual rotation timeout 1.5 s; pivot position controllers (Default offset Z 1.3, damp 0.1, smooth Z 0.8, rope 1.25; Land Z 1.5; Meditation Z 0.5; VehicleAim Z 2.5); rotation controllers (Exploration -38..38 yaw damp 0.5, max velocity 300, acceleration 2000; ExplorationRun yaw damp 0.25; Sprint max yaw velocity 120, pitch velocity 50; Swimming -38..-5; Diving -45..45; Combat damp 1.5; Combat_OneOnOne 2; interior -30..30; AimThrow -40..40 velocity 70 acceleration 10000; SignChannel -60..60 damp 0.375 velocity 80 acceleration 500; Boat_RC -55..-3; VehicleAim -38..90; ClimbBoat -38..-20); distance controllers (Default 1.5..4.5 damp 0.25; AimThrow 1; Diving max 3; Boat_DC 4..20; SignChannel 0.5..4.5 damp 1; Jump 4..5; Meditation 3; ScriptedCombat 1.8..7 damp 0.4; ExplorationInterior 0.7..1.5 damp 0.35; VehicleAim 1.5..7). The three curve sets are named `slopePitch`, `slopeCamera`, `explorationPivotRotation` (CCurve data still not decoded).

New, from the scripts, because the shipped config selects it (section 2): with `EnableAlternateExplorationCamera` = 2 the **modern exploration camera** is on (`SetModernExplCamera`, `player\states\exploration.ws` ~665-760). It is code-driven, not the `new_camera.w2ent` Default preset: pivot distance 1.85 m with damp 0.5, a camera offset (X 0.55, Y -0.6, Z 0) taken from `[RemasterExplCam]` (in witcher-senses focus mode the code sets Y to 0.4 and adds 0.2 to X), field of view 67 (`ExplCamFov`; the original camera uses 60), pitch -10 (`ExplCamPitch`), jump handling constants `ExplCamJumpZ` 0.65, `ExplCamJumpUpTimeCoef` 1.31, `ExplCamJumpDtCoefDown` 1.1, smoothing algorithm 2. [R for the constants and the mode switch; how the final camera looks was not run.]

## 5. Geralt's base stats and abilities [V]

`ConGeralt` is the character ability; `all_PC_ability` is the global player ability that supplies the multiplicative 1. Command: `player-stats` (sums `base`, `add`, `mult` over abilities, children included, and prints `base * mult + add`).

Resource pools (level 1, no skills, no items), which equal the entity's `statPoints` maximums: vitality 3500, stamina 100, air 100, swimmingStamina 100, focus 3, toxicity 100, encumbrance 60. The agreement of the computed numbers with the stored maximums supports the aggregation model "mult starts at the sum of the abilities' mult entries (1 from `all_PC_ability`), value = base * mult + add" for the pools. [V for the match; the native sum for other attributes remains [A].]

Other values from `ConGeralt`: `critical_hit_chance` base 0.05; `critical_hit_damage_bonus` add 0.25; `vitalityRegen` add 1 and `vitalityCombatRegen` add 1; `airRegen` add 20; `swimmingStaminaRegen` add 5; `staminaRegen` base 1 mult 0.1; `staminaRegenGuarded` mult 0.1; `staminaOutOfCombatRegen` base 1 mult 1; focus drain on being hit: light 0.05, heavy 0.1, super heavy 0.3; resistances 0 except poison and bleeding percent 0.25; `flying_swarm_resistance` 1. The three stamina cost/delay groups are as in `GAME_SYSTEMS` 2.2 (all melee costs 0; delays parry 0.5, counter 0.5, swim 0.5, roll 1.0, sprint 0.5, jump 0.5; sprint cost 12.5 per second, jump cost 12.5, swimming 15 per second).

Caution when summing: `ConGeralt` and `all_NPC_ability` nest other abilities (`attack_light`, `attack_heavy`, the four `difficulty_Common*`), and `GeraltSkills` nests every skill. They are not all active at once, so `player-stats` does not include `GeraltSkills` by default and the `attack_power`, `focus_gain` rows it prints for the nested attack abilities are not a real total.

Level table (`player-levels`, abilities `Lvl2..Lvl50`): cumulative vitality base 3600 at level 2, 3900 at 5, 4300 at 10, 4900 at 20, 5380 at 30, 5675 at 40, 5925 at 50; cumulative `attack_power` additive 4 at level 2, 16 at 5, 31 at 10, 47 at 20, 57 at 30, 67 at 40, 77 at 50. XP: level 2 at 1000 total, +1000 per level to level 10 (9000), +1500 per level to 20 (24000), +2000 per level after (level 50 at 84000); 1 skill point per level; entries beyond 50 exist (100 definitions in the entity, the XML has a level -1 entry of 2000 XP). Level 1 stats: 3500 vitality.

### Difficulty multipliers [V data, N use]
`all_NPC_ability` and `all_PC_ability` both carry `damage_final_multiplier` add 1 and `health_final_multiplier` add 1. The difficulty abilities add to that: NPC health multiplier Easy 0.5, Medium 1.1, Hard 1.2, Hardcore 1.8; NPC damage multiplier Easy 1.0 (no entry), Medium 1.4, Hard 2.3, Hardcore 3.3. Hardcore also sets `staminaRegen` mult 0.2 and adds 0.1 percent resistance to force, burning, will and shock. This settles the question in `GAME_SYSTEMS` 2.5: the stored values are offsets from 1, the multiplier is `1 + value`. [The data shows the base of 1; how the native damage code uses the product is not visible in the scripts, which only name the attributes in `gameParams.ws`.] NG+ ("_plus") trees repeat the abilities with other numbers: not compared.

### Stamina scale (the open question) [V data, partly unresolved]
- Max stamina is 100 (entity `statPoints` and the XML agree). Each sign skill `magic_1..5` has `stamina_cost` add 100 and `stamina_delay` 0.5. `stamina_cost_modifier` is 0 on `all_PC_ability`. No script scales the cost: `GetStaminaActionCostInternal` → `CalculateAttributeValue` = base * mult + add, with base 0 for the sign skills, so the value stays 100, and `GetSkillStaminaUseCost` (`PlayerAbilityManager.ws`) only subtracts the per-level reduction attributes.
- `HasStaminaToUseSkill` allows the cast when current stamina is greater than or equal to the cost, so with these numbers a sign needs the full bar and spends all of it. The HUD (`hudModuleStatBars.ws`) passes current and max stamina straight to the bar, with no scaling; `FloorStaminaSegment` is empty in this build (the `STAMINA_SEGMENT_SIZE` 10 constant is dead).
- Regeneration (`regenEffect.ws`): points per second = additive + multiplicative * max stamina, times `(1 + armor bonus)`. In combat `staminaRegen` mult 0.1 gives 10 per second; out of combat `staminaOutOfCombatRegen` mult 1 gives 100 per second, so the bar refills in about one second after the 0.5 s delay. While guarding in combat `staminaRegenGuarded` mult 0.1 gives 10 per second (the base is 0, so the add part is 0).
- So the earlier "cost 100 vs max 100 looks wrong" is what the data says. What I could not confirm is whether the engine's native stat code scales the stored values; nothing in the scripts, the HUD or the XML does. A port that wants a 1/3-bar cast would have to invent it. The in-game UI shows the regeneration rate as `staminaRegen` mult divided by 0.34 (`characterMenu.ws`).

### `global_params` [V]
`W3GameParams.Init()` reads the custom definition node `global_params` into a private field, but that field is not used anywhere else in `gameParams.ws` (the only two mentions are the declaration and the assignment). A search for the text in every `.xml` (460), `.csv` (153) and `.redgame` file in the bundles (UTF-8 and UTF-16), and in the loose `ini`, `xml`, `csv` files of `bin` and `content`, found nothing. Conclusion: the node is not in this install as text and the scripts do not read anything from it. The constants stay the script defaults.

## 6. Still open
- The native attribute aggregation for attributes other than the pools (it is consistent with the pools; nothing contradicts it).
- Whether `cookedfinal.redscripts` carries exactly the loose scripts' defaults (identifier match only).
- Hit windows, combo timings, parry/counter windows: in behaviour graphs and animation events, not in this data.
- The `CCurve` chunks of the camera (slope, combat tables).
- NG+ (`abilities_plus`, `items_plus`) differences.

## Commands used (all in `Tw3.Tool\PlayerDataProbe.cs`)
```
player-chunks <path>                      chunk index, type, parent and property names
player-dump <path> [chunk type] [max]     typed tree, arrays printed in full
player-table <path> <chunk type> [skip]   one line per matching chunk, scalars flattened (the compact form)
player-find <path> <text>                 properties whose name or value contains the text
player-ability <name>...                  an ability's attributes and nested abilities (gameplay/abilities/*.xml)
player-stats [--level N] [--diff Easy|Medium|Hard|Hardcore] [--filter s] [ability...]
                                          base/add/mult sums over abilities (default all_PC_ability + ConGeralt)
player-speed, player-levels, player-difficulty
player-xml <path> [element]               elements of a bundle XML, attributes inline
player-grep <text> [ext]                  bundle files of an extension (default .xml) containing the text
```
Examples: `player-table characters/player_entities/geralt/geralt_player.w2ent ConeAttackRange`, `player-table gameplay/camera/new_camera.w2ent CCustomCamera guid`, `player-stats --level 10 --filter vitality`.
