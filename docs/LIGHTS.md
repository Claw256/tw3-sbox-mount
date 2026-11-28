# Placed light sources (torches, candles, fires, cooked static lights)

Where the lights of a world come from, how they are decoded, the served JSON and the game-side spawner. Code: `Tw3.Core\Formats\LightExport.cs` (`LightExport.Build`, `ToJson`, `LightRecord`, `LightStats`; no engine dependency), `Tw3.Tool\LightProbe.cs` (`light-survey`, `light-export`), `Sandbox.Mounting.Witcher3\LightLoader.cs` (`LightData`, serves `data/lights/<world>.json`), `thewitcher3\Code\Tw3Lights.cs` (spawner).

Tags: **[V]** verified by running the probe over the install (2026-11-12); **[I]** inferred from statistics over the whole install, not confirmed against the game; **[A]** assumed; **[O]** open.

## 1. Sources

| Source | What | White Orchard [V] | Whole install [V] |
|---|---|---|---|
| Cooked sector lights | CSectorData object type 5 (point light, 116 data bytes) and type 6 (spot light, 128 bytes) in the layers. The component they were cooked from is not in the layer. | 47 point + 6 spot in 10 layers | 2,454 + 996 in all 34,627 `.w2l`; 2,960 of them in the 10 worlds' layer folders |
| Template lights | `CPointLightComponent` / `CSpotLightComponent` of the `.w2ent` a layer entity instantiates (after include and first-appearance resolution with `EntityLibrary.Resolve`) | 202 point + 62 spot from 38 templates (campfire_01 32, candle_small_group_melted_b_complex 32, ..._melted_complex 21, candle_small_group_melted_b 20, torch_wall_metal 17, ...) | 1,075 light components in the 24,097 templates (629 point, 446 spot) |
| Layer-own lights | light chunks under a template-less layer entity, or in its `streamingDataBuffer` | 0 | 125 `CPointLightComponent` layer chunks (bob 120, skellige 2, novigrad 1, 2 elsewhere), 0 streamed |

Not emitters, counted only: sector type 4 (dimmer box, 68 bytes; WO 612, install 22,258), `CDimmerComponent` (WO 163 streamed, install 1,917 + 8 that the typed reader cannot read: embedded CR2W version 156, `levels/wyzima_castle/env_probe_interior/dimmers/dimmer_garden_shading.w2l`), `CGameplayLightComponent` (the Ignite / Extinguish switch of a light entity; WO 159), `CPersistentLightComponent`, `CFlareComponent`.

Sector lights and template lights are two disjoint sets [V]: no template light lies within 5 cm of a sector light (WO 264, Novigrad 11,227 checked), and the 125 layer-chunk lights have no sector twin either. So the cooker turned editor-placed light entities into sector records and kept lights of templates (gameplay-controlled fires, candles) as entities.

Per world (`light-survey all`, 0 layer failures in every world) [V]: bob 12,768 (template 11,548, sector 1,100, layer 120), novigrad 12,299, skellige 5,140, kaer_morhen 532, **prolog_village 317**, wyzima_castle 158, prolog_village_winter 130, the_spiral 107, island_of_mist 22, world (reference level) 13. The 490 sector lights in `dlc/ep1/levels/novigrad/...` (Hearts of Stone additions) and `dlc/bob/levels/novigrad/q701` are outside every world's layer folder and are not exported [O].

## 2. Cooked sector light layout

Offsets in the object's data block (`SectorObject.Data`). Sizes and the transform rule are [V] on all 3,450 objects (row position = translation in every one; type 6 matrices are rotations, det 1.00 for 975 of 996; type 5 matrices carry scale, det up to 65,803, so only their direction is used).

| Offset | Field | Evidence |
|---|---|---|
| 0..35 | 3x3 matrix, rows = images of local X, Y, Z (row-vector, scale folded in) | [V] same as mesh objects |
| 36..47 | translation (RED metres) | [V] equals the row position |
| 48..51 | u32 flags; byte 50 is 1 (2,370 points, 632 spots), 3 (84 points) or 0 (364 spots). Mesh objects carry the same field (0x0004 / 0x0005 / ...), so it is not an enabled flag | raw in `sectorRaw` [O] |
| 52..55 | u32, unique per object (an id or hash) | [O] |
| 56..59 | colour R, G, B, A bytes | [I] underwater lights come out blue-green, fire lights orange; alpha 255 on 3,449 of 3,450 |
| 60 | radius (m) | [I] values match template radii (3, 4, 5, 8, 10); the row Param is never below it |
| 64 | brightness | [I] value set matches template brightness |
| 68 | attenuation | [I] 0..1, 1 on 55 % |
| 72 | shadowFadeDistance | [I] value set (5, 15, 10, 8, 30) matches templates' shadowFadeDistance |
| 76 | autoHideRange | [I] weakest guess: 0 on 86 %, else 15, 30, 10, 20 |
| 80 | shadowFadeRange | [I] 5 on 90 %; the odd value -0.4 appears 17 times here and exactly once among all template shadowFadeRange values |
| 84 | shadowBlendFactor | [I] 1 on 99 %, else 0.6..0.96 |
| 88, 92, 96 | flicker positionOffset, flickerStrength, flickerPeriod | [I] same value sets as the templates' SLightFlickering (period 0.2 = default) |
| 100 | shadow casting mode: 0, 1, 2, 3 = LSCM_None, Normal, OnlyDynamic, OnlyStatic | [I] the four enum names seen in templates; order assumed to be declaration order |
| 101 | 0x3F on every point light, 0 on every spot (6 bits: cube faces, likely the dynamic shadow face mask) | [V] values, [A] meaning |
| 102 | env colour group index (raw, `ECG#n`) | [I] all fire lights in WO have 9, matching ECG_FX_FireLight on fire templates |
| 104, 105 | spot: byte 104 0 or 4; byte 105 0..8 (usage mask?) exported raw as `LUM#0x..` | [O] |
| 108 | u32 0 / 112 float 1.0 | [V] constant on all |
| 116, 120, 124 | type 6 only: innerAngle, outerAngle, softness (degrees, full cone [A]) | [I] 30 / 2 are the defaults (never stored in templates), outer up to 359.9 |

The object row's `Param` (u16) is kept as `streamingDistance`: it is >= the radius in all 3,450 [V] and equals radius + 20 for 1,234 [V]; its exact formula is open (it is the light's streaming / hide distance [A]).

## 3. Template light properties and defaults

Properties read (CR2W names): `transform`, `isEnabled`, `shadowCastingMode`, `shadowFadeDistance`, `shadowFadeRange`, `shadowBlendFactor`, `radius`, `brightness`, `attenuation`, `color`, `envColorGroup`, `autoHideDistance`, `autoHideRange`, `lightFlickering {positionOffset, flickerStrength, flickerPeriod}`, `allowDistantFade`, `lightUsageMask`; spot: `innerAngle`, `outerAngle`, `softness`. Absent properties have the class default. **Defaults used [I]:** a value that never occurs explicitly in any of the 1,075 template light components and is the most common cooked sector value: isEnabled true (only 0 is ever stored), radius 5, brightness 1, attenuation 1, shadowCastingMode LSCM_None, shadowBlendFactor 1, flicker 0 / 0 / 0.2, innerAngle 30, softness 2, envColorGroup ECG_Default, colour white [A]. outerAngle default 45 [A]. shadowFadeDistance, shadowFadeRange, autoHideDistance and autoHideRange have no known default: exported as null when absent.

World transform = component chain (`ResolvedPart.Matrix`) combined with the entity's EngineTransform, the same rule as mesh placement [V for meshes, PLACEMENT.md]. Check [V]: template lights sit 0.50 / 0.95 / 1.17 m above the terrain under them (quartiles), 93.9 % between 0 and 6 m. Sector lights: median -6.1 m, because 25 of 53 are in `env_global_pbr/underwater.w2l` (the well cave under the Claer house area, z -12..+9) and 4 are the distant Wyzima glow (`wyzima_city_lights/lights.w2l`, radius 63..84 m, z -4..-21).

Spot direction: the light's local **+Y** axis [I]. Evidence: in White Orchard the well light shaft (`mq0003_well_area/claer_house/env_light.w2l`) points straight down (0.11, 0.09, -0.99) from 17.7 m; the tavern window spots at y 2..7 point north toward the inn candles at y 10; of 996 sector spots, 37 point their local Y straight down and 5 their local X (most others are yaw-only, shining horizontally); the template "fake shadow" candles turn a 240..260 degree spot by pitch 90 so local Y points up (lighting everything but the cone under the holder). Not confirmed in a render.

Gameplay state: an entity whose template has a `CGameplayLightComponent` gets `gameplayLightOn` (`isLightOn`, absent = false) and `gameplayAction` (Extinguish = starts lit, Ignite = starts unlit). In WO: 220 lit, 33 unlit (all 33 also have isEnabled false), 11 with no switch [V].

## 4. Served JSON: `mount://witcher3/data/lights/<world>.json`

Text resource, `DeveloperOnly`, decoded on first load, compact camel-cased array of `LightRecord`; `data/lights/index.json` lists the worlds (`{ worlds: [ { name, path, source } ] }`, same keys as `data/env` and `data/npcs`: the `.w2w`'s folder name). A world that fails serves `[]` and logs one warning. `Tw3.Tool light-export prolog_village <out.json>` writes the same records indented (WO: 317 records, 303,202 characters as served).

| Field | Meaning |
|---|---|
| `kind` | `point` or `spot` |
| `source` | `sector`, `template` or `layer` |
| `layer`, `template`, `component`, `entityType` | layer path; entity template and component name (null for sector) |
| `x`, `y`, `z` | engine inches, RED (y, -x, z) * 39.37 |
| `redX`, `redY`, `redZ` | RED metres |
| `forward`, `up` | unit vectors in engine axes: images of the light's local +Y (spot direction [I]) and +Z |
| `color` | [r, g, b] 0..255 as authored |
| `radius` | RED metres |
| `brightness`, `attenuation` | raw RED values (unit unknown [O]) |
| `innerAngle`, `outerAngle`, `softness` | spot only, degrees as stored (full cone [A]); null for points |
| `shadowCastingMode`, `castShadows` | enum name (sector: from byte 100, [I]); castShadows = mode is not LSCM_None |
| `shadowFadeDistance`, `shadowFadeRange`, `shadowBlendFactor` | as stored; sector values from offsets 72 / 80 / 84 [I] |
| `autoHideDistance`, `autoHideRange` | templates; sector: autoHideDistance null, autoHideRange from offset 76 [I] |
| `streamingDistance` | sector only: the object row Param (m) |
| `flickerPositionOffset`, `flickerStrength`, `flickerPeriod` | SLightFlickering |
| `enabled` | isEnabled (sector: always true, see 48..51 above) |
| `gameplayLightOn`, `gameplayAction` | the entity's gameplay light switch, null when none |
| `envColorGroup`, `lightUsage` | enum names (sector: raw `ECG#n`, `LUM#0x..`) |
| `hiddenAtStart` | the layer is in an initially hidden layer group of the world (same rule as the placement loader); WO 78 (quest layers such as the burning houses of q505) |
| `boneAttached` | the template light hangs off a skeleton (rig pose needed; WO 0, novigrad 71) |
| `sectorRaw` | sector only: hex of data bytes 48..55 and 100..107 for later decoding |

## 5. Game side: `thewitcher3\Code\Tw3Lights.cs`

`Tw3Lights` (added to every playing scene by `Tw3LightsSystem`) loads the world's JSON through `Tw3GameData.LoadJson`, then each frame spawns the lights within `SpawnRadius` (80 m, 3D) of the `Tw3Player` and, with `UseGameHideDistance`, within the light's own autoHideDistance / streamingDistance; nearest first, `MaxSpawnsPerFrame` 8, `MaxAlive` 64; lights beyond `DespawnRadius` (100 m) are destroyed. Lights off at the start, hidden at the start, or with brightness or radius 0 are skipped unless `IncludeOff` / `IncludeHiddenAtStart`. WO with the defaults: 207 candidates (120 template points, 49 template spots, 32 sector points, 6 sector spots).

Mapping (all scales [A], to be calibrated live): `LightColor` = colour / 255 * brightness * `IntensityScale` (0.05); radius = RED radius * 39.37 * `RadiusScale`; `Attenuation` = RED attenuation * `AttenuationScale`; spot `ConeOuter` / `ConeInner` = half the RED full angles, clamped to 89; spots wider than `WideSpotAsPointAngle` (179) become point lights (41 of the 49 WO template spots at default settings); rotation `Rotation.LookAt( forward, up )` (an engine spot shines along its +X). Shadows only with `ShadowsEnabled` and a game shadow mode. Flicker is an approximation (new random intensity in [1 - strength, 1] and position jitter within positionOffset every period, linear in between). Spawned objects are flagged `NotSaved` and parented to the component's object. Console: `tw3_lights on|off|stats|scale <x>|radius <x>|shadows on|off`. Builds with `dotnet build Code\thewitcher3.csproj` (0 errors); not run in the engine.

## 6. Re-run

```
dotnet build Tw3.Tool -c Release
dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll light-survey prolog_village      (counts, height check)
dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll light-survey all                 (every world + raw sweep of all .w2l)
dotnet Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll light-export prolog_village out.json
```

## 7. Open

- Brightness unit and the engine intensity scale; RED attenuation versus the engine's quadratic attenuation; whether angles are full cone angles.
- Sector offsets 72 / 76 / 80 names, bytes 48..55, 102 (enum order of EEnvColorGroup), 104 / 105, and the Param formula; whether some sector lights are disabled at start.
- Spot direction (+Y) and the light colour space (sRGB bytes treated as linear here) need a look in the engine.
- Lights inside particle systems (`.w2p` fire effects) and dimmers (interior ambient dimming) are not exported; time-of-day switching of city lights (`isCityLight`), `ECG_*` colour groups driven by the environment, `LUM_IsInteriorOnly` / `IsExteriorOnly` and `ExcludeFromSceneRender` are exported but not applied.
- Template lights whose appearance is not the first one, and bone-attached lights (no pose applied).
- Hearts of Stone Novigrad layers (`dlc/ep1/levels/novigrad/...`) are not in any world's export.
