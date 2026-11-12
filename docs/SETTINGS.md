# s&box user settings and the Witcher 3 port

Sources: engine source (`sbox-public\engine\Sandbox.Engine\Systems\Render\Settings\`, `game\core\cfg\quality_profiles.json`, newer than the install), plus read-only checks in the installed editor (`run_csharp`). "Observed" = read back from the running editor; everything else is from source.

## How the engine exposes settings

`RenderSettings` (internal singleton, stored in `config\video.json` via a CookieContainer) holds the menu choices. Quality groups are pushed into ConVars by `RenderQualityProfiles` from `quality_profiles.json`. `RenderSettings` is internal, so game code reads ConVars only (`ConsoleSystem.GetValue( name, default )`; the Tools-side `GetValueInt/Float` do not exist in the game API, observed).

| Menu item | Stored key / ConVar(s) | Notes |
|---|---|---|
| Texture Quality (Low/Med/High/Ultra) | `texture.quality`; sets `r_texture_stream_max_resolution` (1024/2048/4096/-1), `r_texture_stream_resolution_bias_min` (0.5/0.8/0.9/1.0), `r_max_anisotropy` (4/8/16/16) | Native convars: not readable via ConsoleSystem.GetValue in the editor (observed `<missing>`). Native streamer applies them. |
| Shadow Quality | `shadow.quality`; sets `r.shadows.quality` (1/2/3/3), `.maxresolution` (512/1024/1024/2048), `.csm.maxresolution`, `.csm.maxcascades` (1/2/3/4), `.csm.distance` (4000/8000/15000/20000), `.contact.enabled`, `.max` (16/64/256/256), `.size_cull_threshold` | Observed (Ultra in editor): quality 3, cascades 4, distance 20000, max 256. Distance unit assumed inches. |
| Volumetric Fog | `r_enable_volume_fog`, `volume_fog_width/height/depth` | native, not readable. |
| Ambient occlusion | `r_ao_quality` 0-3, `r_ao_resolution`, `r_ao_denoise_passes` | observed `r_ao_quality=3` |
| Depth of field | `r_dof_quality` 0-3 | observed 3 |
| SSR | `r_ssr_downsample_ratio` 0/4/2 | observed 2 |
| Bloom / motion blur / post process | `r_bloom`, `r_motionblur_scale`, `r_motionblur_quality`, `r_postprocess` | observed True / 1 / True. Applied by the PostProcess components that read them. |
| Upscaler (Off/FSR1/FSR3/DLSS), render scale | `r_upscaling`, `r_upscaler_render_scale` (0.4-1), `r_fsr3_quality`, `r_dlss_quality`, sharpness convars | native, not readable. |
| VSync, FPS limit, FOV, MSAA/CMAA | `vsync` (video.json), `fps_max`, `fps_max_menu`, `fps_max_inactive`, `default_fov`, AntiAliasQuality/Mode | applied by the window/frame pacer. |
| LOD, view distance | none. There is no LOD-bias or view-distance setting or ConVar in the engine source. | `ModelRenderer.LodOverride` is the only per-renderer LOD control (null = automatic). |

Applied by the engine itself: texture streaming caps and anisotropy (native texture system), shadow maps/cascades/distance for lights, AO, SSR, DoF, bloom, motion blur, upscaling, vsync, fps cap. Code must read: anything about how much world we create (radius, tiles per frame, far plane), and what resolution the mount uploads.

## Audit of what we hardcode

Mount (read-only audit, not modified):
- **Texture upload** (`Witcher3Mount.cs`): 2D textures are uploaded with their full mip chain from the .xbm/texture.cache and capped by `MaxTextureSize`, which is `StreamLimit`, read once from `config\video.json` `texture.quality` (Low 1024, Medium 2048, High/Ultra 4096; fallback 2048). So the mount already respects Texture Quality, with two caveats: it is cached for the process (changing the setting needs a restart/reload of the mount), and Ultra is capped at 4096 although the engine means unlimited. The cap exists because 4096 BC1/BC3 hung the GPU on Medium (see the code comment; an inference, not fully measured). The cap drops the top mips, so Low/Medium show lower-resolution textures by design.
- **Mip-less uploads**: texture arrays (`.WithMips( 1 )`), terrain control maps and solid-colour textures. Arrays are only mip 0, so ground textures do not minify smoothly (shimmer far away, sharp up close). This does not interact with the quality setting, because the native streamer only works with mip chains; mip-less textures are always fully resident at full size and are unaffected by Texture Quality (assumed, not tested).
- **Samplers**: `tw3_standard.shader` and generated shaders use `Filter( Anisotropic )`; the actual level comes from `r_max_anisotropy`, so it follows Texture Quality (assumed from the convar name, not measured). The terrain shader uses `SampleGrad` with explicit derivatives, anisotropic ground sampler, bilinear for macro/control maps. No mip bias or `SampleLevel` found in `tw3_standard`/generated shaders.
- **Blurry up close**: relevant findings only: (a) Medium Texture Quality (2048 cap, `r_texture_stream_resolution_bias_min` 0.8) halves the top mip of every 4096 W3 texture; (b) any mip-less texture is capped by nothing but also has no sharper source; (c) the game would show the same on High only if the native streamer holds back the top mip (bias 0.9). I did not measure these; the other agent's diagnosis in `plans\tw3-blurry-textures.md` should test with Ultra and `maxtex=` to separate them.
- **LOD**: the mount builds models with `WithLodDistance` from the game's own LOD distances; `onelod` is a debug switch. No `LodOverride` set anywhere in the mount or game (grep), so engine-automatic LOD is respected.
- **Shadows**: no `CastShadows`/`RenderType` set in the mount or `Tw3World.cs`; `ModelRenderer`s are created with defaults, so the engine's shadow quality applies. Shadow-only chunks are dropped (`IsShadowOnly`), so W3's shadow proxy meshes do not cast shadows; shadows come from the visible mesh.
- **Collision**: terrain uses collision LOD 2 by default (`TerrainLoader.CollisionLod`); not tied to any setting.
- **ConVars set by us**: none found in the mount or game.

Game:
- `Tw3Game.cs` sets `camera.ZFar = 200000` (about 5 km) regardless of settings.
- `Tw3WorldLoader`: `LoadRadius` 300, `UnloadRadius` 400, `TilesPerFrame` 1 fixed.

## Proposed handling

| Concern | Who | Proposal |
|---|---|---|
| Texture quality | engine plus mount | Keep the mount's `video.json` cap. Improvements: let Ultra raise the cap above 4096 only once the 4096 hang is understood; re-read the setting when it changes (needs `StreamLimit` to be invalidated on a timer); upload arrays with mips once the engine supports it. |
| Anisotropy | engine | Nothing to do (`Filter( Anisotropic )`). |
| Shadow quality/distance | engine | Nothing to create. Optionally skip shadowing lights beyond `Tw3Quality.ShadowDistanceMetres` and cap shadow-casting light count by `r.shadows.max`. Use `ModelRenderer.RenderType` only to turn shadows off for tiny props on Low. |
| LOD | engine | Do not set `LodOverride` (no LOD ConVar exists). |
| View distance | game | No engine setting: derive from the quality tier (`Tw3Quality.Tier`, from shadow cascade count): radius Low 200 m, Medium 300, High 400, Ultra 550; unload = radius + 100; far plane = radius + 150 m, at least 1500 m, at most 200000 in. |
| Tiles per frame | game | 1, 1, 2, 3 by tier. |
| Render scale/upscaling | game | If `r_upscaler_render_scale` is below 0.75 the radius is multiplied by 0.8. Not readable in the editor, so it falls back to 1. |
| VSync, FPS cap, FOV, AO, SSR, bloom, DoF, post | engine | Nothing; nothing of ours overrides them. Check `Camera` post-process components do not force values. |
| Volumetric fog | engine | Native; W3 fog is not yet mapped to it. |

## Implementation (game project)

`Code\Tw3Quality.cs`: static `Tw3Quality` (`Tier`, `ShadowQuality`, `ShadowDistanceInches/Metres`, `ShadowMaxResolution`, `RenderScale`, `StreamingRadiusMetres`, `UnloadRadiusMetres`, `TilesPerFrame`, `FarPlaneInches`, `Refresh()`, `Changed()` which checks once per second) and component `Tw3QualityApplier` (applies to the scene's `Tw3WorldLoader` and the camera at start and on change). Built with `dotnet build Code\thewitcher3.csproj` (0 errors). Not yet checked against the editor's whitelist compile or run in play mode.

Wiring to apply (not done, other agents own these files):
1. In `Tw3Game.cs`, remove `camera.ZFar = 200000` (line 72) or leave it (the applier overrides it in `OnStart`; order matters, so the removal is safer).
2. Add `Components.Create<Tw3QualityApplier>()` next to where `Tw3WorldLoader` is created, or add the component to that GameObject in the scene.

Caveat: the applier overwrites the Inspector values of `LoadRadius`, `UnloadRadius`, `TilesPerFrame`. Set `ApplyToWorld = false` to opt out.
