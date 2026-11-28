# Environment: sun, sky, fog and exposure by time of day

Status: offline decode plus a JSON export served by the mount (`Sandbox.Mounting.Witcher3\EnvLoader.cs`, `Tw3.Core\Formats\EnvExport.cs`, `W2EnvCurves.cs`). **Not yet rendered in the engine.** Tags: [run] = checked by running code on the real files, [assumed] = inference.

## How the game defines it
- A world (`.w2w`, CGameWorld `environmentParameters`, SWorldEnvironmentParameters) names `environmentDefinition` (one `.env`), `scenesEnvironmentDefinition`, `weatherTemplate` (a csv), sun/moon/skybox meshes and materials, and `globalLightingTrajectory` [run, prolog_village]. White Orchard: env `environment/definitions/env_prologue/env_prolog_colors_v1_b_sunset.env`, weather `engine/environments/weather_prolog.csv`, skybox `environment/skyboxes/skybox_2.w2mesh`, sun/moon `environment/skyboxes/sun/{sun,moon}.w2mesh`.
- `globalLightingTrajectory`: `yawDegrees` (242), `sunCurveShiftFactor` (8), `moonShaftsBeginHour/EndHour` (22 / 3.15) and five SSimpleCurve day curves: `sunHeight`, `moonHeight`, `lightHeight`, `lightDirChoice`, `skyDayAmount` [run]. Curve time is the day fraction (hour = t*24) [assumed; the sunHeight samples cross zero near 3.6 h and 21 h, which fits a dawn/dusk]. sunHeight in White Orchard: -0.22 at 0 h, 0.26 at 7.6 h, 0.40 at 12 h, 0.17 at 17.8 h, -0.15 at 22.5 h. Meaning (sine of elevation?) is [assumed]; noon elevation would then be 23.6 degrees, low but plausible for the prologue's autumn look.
- The `.env` is a tree of 31 parameter groups of SSimpleCurve day curves (see S4_WORLD.md). Used here [run, dumped]: `m_globalLight.sunColor` (SCT_ColorScaled, 22 points), `m_globalLight.envProbeBaseLightingAmbient.colorAmbient`, `m_sky.skyColor`, `m_sky.skyColorHorizon`, `m_globalFog.fogColorMiddle/fogDensity/fogFinalExp`, `m_sunAndMoonParams.moonColor`, `m_toneMapping.exposureScale`. Colour points are RGB 0..255 plus W (a brightness scale; sunColor W is a constant 85.08 in this env, so its meaning is unknown). Left out: m_bloomNew, m_sunAndMoonParams.sunColor (disc), m_globalFog aerial/custom, m_sky sun/moon in-sky colours and sizes, water, ssao, dof, final colour balance (it references two balance-map textures), shadows.
- Weather: the csv (`name;probability;windScale;blendTime;skybox;...;envPath;envBlend;occurenceTime;N_effect...`) lists weather types (WT_Clear, WT_Rain_Storm, WT_Light_Rain ...) each with its own `.env` and particle (`.w2p`) cloud layers, e.g. `fx/environment/cloud/clear_layer_mesh.w2p`. The export lists the csv's env paths only.
- Sky look: `skybox_2.w2mesh` uses material graph `environment/shaders/special/sky_layered.w2mg`, which has the parameter `stars_cube` bound to `fx/textures/cloud/stars_cubemap/stars2.w2cube` (1024 px cube, in texture.cache) [run]. Moon material `moonmat.w2mg` takes normal map `environment/skyboxes/sun/moon_n.xbm`; the sun material has no texture. Cloud textures in `environment/skyboxes/textures/` (`clouds_noise_m.xbm`, `fakecloudshadow.xbm`, `fakecloudsshadow_array.texarray`); real clouds are particle layers per weather type.
- Ambient/reflection probes are captured at runtime (SHADER_LIGHTING.md section 5); no baked sky probe ships for the open world.

## Unknown
Curve interpolation codes (curveType 1 everywhere seen; export uses linear, cyclic); the unit and exact formula of sunHeight and how the azimuth moves (export: yaw at noon, 360 deg per day, moon opposite) and sunCurveShiftFactor; the meaning of the colour W scale (raw is exported); the HDR scale of the colours (sun intensity); blending between weather envs; interior envs; dlc worlds not checked; the sky dome shading itself (`sky_layered` is a shader to port).

## Export: `mount://witcher3/data/env/<world>.json`, `data/env/index.json` (worlds)
Lazily generated Text, one per world, keyed by the **name of the `.w2w`'s folder**, not its file stem: `data/env/prolog_village.json` = `levels/prolog_village/prolog_village.w2w`, `data/env/prolog_village_winter.json` = `levels/prolog_village_winter/prolog_village.w2w` (both files are called `prolog_village.w2w`, which is why the stem was not unique). Other keys: `novigrad`, `skellige`, `kaer_morhen`, `island_of_mist`, `wyzima_castle`, `the_spiral` (`levels/the_spiral/spiral.w2w`), `world` (`engine/reference_level/world/reference_level.w2w`, formerly keyed `reference_level`), `bob` (`dlc/bob/data/levels/bob/bob.w2w`). 10 keys in all, each once. Rooted object:
- `version` 1 (2 since 2026-11: adds `keys[].sky`, `weather`, `cloudLayers` and the sky graphs, see "Sky" below); `world`; `envDefinition` (depot path of the .env used); `units` (text); `sunYawDegrees`, `sunCurveShiftFactor`; `weatherEnvs` (other .env paths from the weather csv).
- `sky`: `starsCube`, `cloudTextures[]`, `moonNormal`, `skyboxMesh`, `sunMesh`, `moonMesh` as depot paths (forward slashes); load a texture/cube/model as `mount://witcher3/<path>` (textures: the texture.cache path form, which is the depot path; `.w2cube` loads as a cube).
- `keys[]`: 48 keyframes at 0.5 h steps over 0..24 h (cyclic; interpolate linearly between neighbours, wrap 24 -> 0). Each: `hour`; `sunDir`, `moonDir` (unit vector pointing TO the light, engine axes x,y,z = game (y, -x, z)); `sunColor`, `moonColor`, `ambient`, `skyTop`, `skyHorizon`, `fogColor` ([r,g,b], 0..1 raw as authored, not gamma converted); `sunColorScale`, `moonColorScale`, `ambientScale`, `fogColorScale` (the W components); `fogDensity`, `fogFinalExp` (raw; units unconfirmed), `exposure` (exposureScale), `skyDayAmount` (0 night .. 1 day).
Lengths are not exported, so no inch conversion applies yet (game metres -> engine inches would be x39.37 and the axis swap above).

`data/env/index.json`: `{ worlds: [ { name, path, source } ] }`, sorted by name, one entry per world key; `path` is the mount resource to load (`data/env/<name>.json`, used as `mount://witcher3/<path>`), `source` the depot path of the `.w2w`. Written by `EnvData.Register` from the bundle table of contents (no decode).

Checks [run]: `Tw3.Tool envx-json prolog_village` serializes (62,159 bytes, 48 keys, envDefinition `env_prolog_colors_v1_b_sunset.env`); `envx-json prolog_village_winter` (61,660 bytes, 48 keys, envDefinition `env_winter_epilog.env`, no weather envs). The tool's `envx-json` matches the stem, so for the winter folder it needs the folder match (a snapshot copy with that change was used to get the second line; the repo's `EnvExportProbe.cs` still matches by stem and is ambiguous for `prolog_village`); sun colour is amber at 6 h (0.94,0.77,0.53), near white at noon (0.79,0.77,0.68), orange at 18 h, dark blue at night; the sun is below the horizon at 0 h and 21 h, above from about 4 h to 21 h. `Tw3.Tool envx-curves <w2w|env> [filter]` lists every curve point. Not checked against the real game's picture.

## For a game-side Tw3Environment
Keep a clock (hour 0..24), blend two neighbouring keys, set the directional light rotation to look along -sunDir (use moon when the sun is below the horizon, `skyDayAmount` < 0.5), light colour = `sunColor`, with intensity an artistic scalar until the scale is understood (do not multiply by the raw 85); ambient light = `ambient` * modest scale; sky gradient from `skyTop`/`skyHorizon`; fog colour/density from the fog fields (tune density); apply `exposure` as a post exposure start point; stars from the cube at night (fade by `skyDayAmount`). Treat all intensities as tunable.

## Sky (version 2 export, tw3_sky.shader, Tw3Sky), 2026-11
Tags as above: [run] = checked by running code on the real files, [assumed] = inference. Nothing here has been run in the engine yet.

### What White Orchard's sky is made of [run]
- `prolog_village.w2w` `SWorldSkyboxParameters`: `skyboxMesh` `environment/skyboxes/skybox_2.w2mesh` (a unit hemisphere, 145 vertices, z -0.22..1, one local CMaterialInstance without overrides on `environment/shaders/special/sky_layered.w2mg`), `sunMesh` / `moonMesh` `environment/skyboxes/sun/{sun,moon}.w2mesh` (spheres of radius 0.41 on `sun.w2mg` / `moonmat.w2mg`, both RBM_Addtive), `fakeCloudsShadowTexture` `environment/skyboxes/textures/fakecloudsshadow_array.texarray`. The `skybox` layer group (`levels/prolog_village/skybox/clouds.w2l`, `skybox.w2l`) holds no entities.
- `sky_layered.w2mg`: sort group RSG_Unlit, one parameter `stars_cube` = `fx/textures/cloud/stars_cubemap/stars2.w2cube`. Everything else the shader reads is per-frame constants (cb12 rows) set from the env.
- `sun.w2mg`: one parameter `lightDiffuseFactor` (0.05). `moonmat.w2mg`: `normal` = `environment/skyboxes/sun/moon_n.xbm`, 1024 x 512 BC3, a longitude/latitude map (rgb normal, a albedo).
- Clouds are **not** in the sky shader. They are weather effects (`.w2p` particle systems) listed per weather type in `engine/environments/weather_prolog.csv`. White Orchard's `WT_Clear` draws `fx/environment/cloud/clear_layer_mesh.w2p`: emitter "altocumulus", a CParticleDrawerMesh with `fx/mesh_particle/clouds/cloud_dome.w2mesh` (49.6 x 49.6 x 3.4 units, planar top-down UVs u = 0.5 - x / 49.6, v = 0.5 + y / 49.6, fit residual 3e-4, `Tw3.Tool sky-dome-uv`) and a material instance on `fx/environment/cloud/cloud_layer_thin.w2mg` (clouds = `fx/textures/cloud/cirrus_cover_normal_new.xbm`, rgb normal + a density; coverage = the graph default `fx/textures/cloud/cloud_cover_tiled.xbm`; tex_coord (6, 8), tex_speed (0.001, 0), coverage_A 1, coverage_B 2, ...). Other weathers use more cloud_layer_thin layers, cloud_layer_storm layers and sprite particles (`cumulus_*`, CParticleDrawerSphereAligned), which are not handled.

### The sky_layered pixel shader (forward tag 0x21) [run: traced, and the port checked numerically]
Source: `Tw3.Tool shader-dump "environment\shaders\special\sky_layered" 21 ps` (794 instructions) and `shader-gen ... 21 <scratch dir>`. shader-gen reports PARTIAL because it cannot map the cb12 rows or the cube, but its `.expr.json` is still an exact reference (round trip 8.9e-8). In words, for view direction d (unit, from the camera) and h = normalize( d.xy ):
- Horizon tints: `t50 = 1 - d.z^2`. The colour starts at the horizon colour [196]. It moves toward lerp( moon back [201], moon horizon [200], dot( h, moon.xy normalised ) / 2 + 1/2 ) by t50 * sat( moonInfluence [206.y] ), then toward lerp( sun back [198], sun horizon [197], the same with the sun ) by t50 * sat( sunInfluence [206.x] ).
- Vertical: weight `1 - sat( 1 / max( 1e-4, att [203.z] * 0.001 * ( camera z + 710 + 1000 d.z ) + 0.1 ) )^2.8` toward the zenith colour [195] (camera z in game metres).
- Moon area: toward [202] by `sat( dot( moon, d ) )^moonSize [205.x] * sat( moonInfluence )`. Sun area: toward [199] by `sat( sunInfluence ) * sat( dot( sun, d ) )^sunSize [204.x]`. In rows 204 / 205, x = exponent and yzw = direction.
- The result is multiplied by [203.x] * [203.y].
- Stars are added: `(1 - cb0[9].w) * 10 * sat( ( s1^2.2 * s2^2.2 * (1 - sat( dot( moon, d ) )^50) )^2.5 )`. s1 and s2 are two samples of the star cube at the view direction in a frame built from the moon direction, so the stars turn with the moon. The first sample is offset by a twinkle noise: a hash of the sky mesh UV columns and time, times 2^-42, so at most 2^-11. The dump prints that scale as "* 0".
- Sky fog colour: the middle colour [40], blended toward front [39] or back [41] (picked by the sign of t3 = dot( fog light dir [38], d )) by t3^2 * sat( [42].z * 0.002 - 0.3 ).
- Sky fog amount: `( 1 - prod_{k=1..16} ( 1 - sat( t5 / ( max( 0, t6 ( t8 + k t7 ) ) + 1 ) ) ) )^[42].w * sat( ( [42].z - [48].y ) [48].z )`, and 0 below [48].y. Here t5 = [42].z / 16 * [44].x, t6 = lerp( [44].z, [44].y, sat( ( t3 + [42].x ) / ( [42].x + 1 ) ) ), t7 = d.z [42].z / 16 and t8 = [42].y + camera z + d.z [22].z.
- A custom colour [189].rgb is mixed into the fog colour by sat( [190].x amount + [190].y ), and the fog amount is reshaped by [189].w with [190].zw.
- Not ported (taken as off): a second blend behind [193].x > 0, and weather-blend branches behind the per-draw flags cb2[0].xy == 1.
- Output: lerp( dome, fog colour, fog amount ), alpha 1.

**Row roles to env curves [assumed, by role and name order].**
- Dome: 195 skyColor, 196 skyColorHorizon, 197 sunColorHorizon, 198 sunBackHorizonColor, 199 sunColorSky times sunColorSkyBrightness, 200 moonColorHorizon, 201 moonBackHorizonColor, 202 moonColorSky times moonColorSkyBrightness (clamped at 0).
- 203: x = globalSkyBrightness, y unknown (taken as 1), z = horizonVerticalAttenuation. 204.x = sunAreaSkySize (about 120), 205.x = moonAreaSkySize (about 34), 206 = sunInfluence / moonInfluence, cb0[9].w = skyDayAmount.
- Fog: 38 = the sun direction; 39/40/41 = fogColorFront/Middle/Back; 42 = (fogVertDensityRimRange, fogVertOffset, fogDistClamp, fogFinalExp); 44.x = fogDensity * fogSkyDensityScale; 22.z = 0; 48.y = fogAppearDistance; 48.z = 1 / fogAppearRange; 189 = fogCustomColor + fogCustomAmountScale; 190 = (1/fogCustomColorRange, -fogCustomColorStart/range, 1/fogCustomAmountScaleRange, -fogCustomAmountScaleStart/range).
- 44.y/z = **minus** fogVertDensity * fogVertDensityLightFront/Back * fogSkyVertDensityLightFront/BackScale. fogVertDensity is negative in the file. With the stored sign every max( 0, ... ) term is 0 and the whole sky turns to fog, so the sign is flipped here [assumed].
- Unused: sun/moonColorHorizonHorizontalScale (no row was found for them).
- Colours are passed raw (byte / 255, no gamma), because the shader does not decode them [assumed].

### Verification [run]
- `Tw3.Tool sky-ref-check <sky_layered_21.expr.json> 3000` compares `SkyProbe.SkyModel` with the game expression evaluated by `GenEval`. SkyModel is a line-by-line C# copy of `Tw3SkyFog` / `Tw3SkyDome` in tw3_sky.shader. The test used 3,000 random sets of frame constants, mapped through the row roles above. Result: **9,000 comparisons, max relative error 3.4e-5**, 99th percentile 1e-6.
  - The twinkle offset is taken from the traced lookups, because the shader approximates it with its own noise. Without that, the stars differ by up to 1.2e-3 relative.
  - This checks the transcription and the row roles inside the shader. It does **not** check which env curve feeds a row.
- `dxc -T ps_6_0 -E MainPs -HV 2021` compiles the shader's input declarations, the code between `TW3SKY-BEGIN` / `TW3SKY-END` and MainPs with a stub prelude. The `Fog::ApplySky` branch is left out, and dxc is not the s&box compiler.
- `Tw3.Tool sky-eval prolog_village` uses the same mapping as Tw3Sky. It gives a blue zenith by day (raw 0.2..0.9, 2.0..2.3, 3.2..3.6 before the brightness multiplier), a warm horizon toward the sun at 5-7 h and 18-20 h, a fully fogged horizon, and a dark night (zenith 0.1..0.6). These are numbers only; nothing was looked at.
- `envx-json prolog_village` (version 2, 292,026 bytes): 48 keys, each with 44 sky channels. `sky.skyboxGraph`, `sunGraph` and `moonGraph` are filled, `starsCube` comes from the graph and `moonNormal` from moonmat. 7 weather rows; 17 mesh-drawn emitters from 12 effects.

### Export additions (version 2; version 1 members unchanged)
- `keys[].sky`: `{ "<group>.<curve>": [...] }` for the curves in `EnvSkyExport.Channels` (m_sky.*, m_sunAndMoonParams sun/moon size and colour, the m_globalFog sky fog curves). Colour curves are `[r, g, b, W]` (byte / 255 as stored, W the stored scale) and scalars `[v]`. Curves with no points are left out.
- `sky`: adds `skyboxGraph`, `sunGraph` and `moonGraph` (the first CMaterialGraph import of each mesh). `starsCube` and `moonNormal` now come from those graphs, falling back to the old constants.
- `weather[]`: `{ name, probability, windScale, blendTime, envPath (null = the world's), effects[] }`, read from the csv by header name.
- `cloudLayers[]`: every mesh-drawn emitter of every weather effect, as `{ effect, emitter, graph, mesh, values { name: [..] }, textures { name: path } }`. Values are the graph's parameter defaults (an omitted scalar is 1.0), overridden by the emitter's material instance. Colours are byte / 255.

### Engine side (thewitcher3 game project) [assumed until run live]
- `Assets/shaders/tw3_sky.shader` is a SkyBox2D sky shader on the skeleton of the engine's `atmosphere_sky.shader`: the same VS, render states and `sky` attribute. SkyBox2D only accepts a material whose shader name contains "sky".
  - Inputs are material inputs: the `g_vTw3*` vectors, `g_tTw3Stars` (a cube, via `CreateInputTextureCube`), `g_tTw3Moon`, `g_tTw3Clouds` and `g_tTw3CloudCoverage`.
  - Exact part: the dome, the stars and the sky fog (above).
  - **Approximations:**
    - The twinkle noise.
    - The sun disc. It keeps sun.w2mg's sphere limb `sat( ( N.V - 0.5 ) * 2 )`, its horizon cut `1 - ( 1.04 - d.z )^7`, fog and `pow( x, 2.2 )`, but its size and colour normalisation are guesses: the game places the sun mesh on the CPU.
    - The moon disc: the longitude/latitude albedo and normal map on an analytic sphere, with moonmat.w2mg's rotating phase light, its rim term and its elevation fade `sat( 3.5 d.z - 0.8 )^2`.
    - The cloud layer: cloud_layer_thin's tiling, scroll, coverage threshold `clouds.a + coverage - 1`, and sun front/behind and normal terms, on the measured dome mapping. Its light colours come from env rows 244/277/278/248, which are not decoded; the sun colour and ambient stand in for them.
- `Code/Tw3Sky.cs` and `Tw3Environment` add the properties `GameSky`, `Weather`, `SkyIntensity`, `SkyFog`, `StarScale`, the disc and cloud tunables, and `SkyIndirectLighting`. At runtime they:
  - create `Material.Create( "tw3_sky_runtime", "shaders/tw3_sky.shader" )` and a GameObject "tw3 sky" with its own SkyBox2D. `SkyIndirectLighting` is false by default because the material has no `g_tSkyTexture`.
  - disable the scene's other SkyBox2D components while the sky lives.
  - load the textures as `mount://witcher3/<path>.vtex`.
  - set the inputs ten times a second and the scroll time every frame.
  - fall back to the old SkyBox2D tint when the data is version 1 or the shader does not load.

### Check live
- The shader compiles in the editor (the cube input, `Fog::ApplySky` with three arguments).
- SkyBox2D accepts the runtime material and draws it behind everything.
- The stars cube loads as a cube through `Texture.Load(...vtex)`, and whether it is read sRGB-decoded (the shader expects raw values).
- Brightness against the scene (`SkyIntensity`, exposure).
- Sun and moon disc sizes and positions against the directional light.
- How the clouds look.
- Whether losing the default sky's reflection probe matters.
- The cost of the per-frame `Material.Set`.

### Open
- Row 203.y and the HorizontalScale curves.
- The colour space of the sky colours.
- The sun mesh's distance and scale, and the disc colour normalisation (cb0[10], cb2).
- The moon's UV mapping on its mesh, and the phase origin (the game's day counter, cb0[0].y).
- Env rows 244/277/278/248 (cloud light colours) and the vertex fog of the clouds.
- The other weathers' layers (cloud_layer_storm, sprite clouds) and weather env blending.
- `fakecloudsshadow_array` (cloud shadows on the ground).
