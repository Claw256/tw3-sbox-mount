# Blurry textures (props and terrain) - investigation plan

User report: many textures look blurry on placed props/buildings and on terrain ground. Texture Quality = 3 (Ultra), so the mount's size cap is 4096 and does NOT explain it (verified: mount log "capped at 4096 px"; sampler is Anisotropic in tw3_standard, generated shaders and terrain).
User accepts crash risk when testing real caps/4096.

## Hypotheses (ordered by cost to test)
H1. Mip chain wrong for 2D textures: engine sample the wrong (too small) mip, because `Dds.Build`/`FromDds` reverses cache mip order (smallest first) - an off-by-one or order bug would blur everything. Test: read back mip sizes/means in engine vs offline decode.
H2. Engine streamer drops top mips of DDS-built textures (earlier note: 4096 DDS hang; "streamer dropping mips"). Test: tex.Width/Height/Mips as the engine reports vs file; screenshot close-up.
H3. Source data itself: game textures fed to tiles at low res (e.g. terrain colour/control maps 1 mip, default `res` 256 in tw3_terrain; macro map bilinear; terrain tiling scale). Test: terrain at res 512/1024, compare with ground slice size.
H4. Materials bind a low-res texture (wrong slot, e.g. mask/detail instead of diffuse; texture chosen with ResidentMipIndex / "resident" smaller entry) or `.xbm` inline-pixel textures (872) that only carry small mips.
H5. Normal maps / specular noise reading as blur; DLSS/TAA in the editor view (not a mount bug).
H6. Texture arrays upload mip-less -> alias; terrain uses `.slice<n>` 2D textures, check those get full mip chain.

## Steps
1. Live agent (sbox MCP, owns the editor): measure H1/H2/H4 on 5 props (engine texture Width/Height/Mips vs cache entry), close-up screenshots, toggle `maxtex`/`maxmips` switches? (switch file), terrain res compare. Report numbers + findings. Rules: never save scene, never kill editor, play_stop to clean, report crash exactly.
2. Offline agent (no editor): sweep the cache: size distribution of textures used by placed meshes (White Orchard), Dds.Build/CapSize mip arithmetic check vs FromDds expectations, find textures where mount uploads fewer mips/lower size than the cache entry, `.slice` textures mip counts, terrain map sizes per level. Report only numbers.
3. Lead: merge findings -> decide fix (wave 2 coder agent, Sonnet 5.5), re-test live.

## Status
- [ ] step 1  - [ ] step 2  - [ ] step 3

## Update (user: "we are using the sbox-dev editor")
Lead queried the editor: r_texture_stream_max_resolution=-1 (no cap; mount's video.json Ultra->4096 is irrelevant in the editor), r_texture_pool_size=14185 MB, r_texture_budget_dynamic=1, stream_mip_bias=0, resolution_bias=1.0, r_texture_lod_scale=1.0, r_texture_nonstreaming_load=1.
New hypotheses: H7 engine streamer picks a lower mip than expected for mount textures (screen-size estimate / over-budget / DDS-built textures treated as streaming with only low mips resident); tools: `r_textures_list_all` (resident textures), `r_validate_texture_streaming`, `r_texture_stream_mip_bias -N`, `r_texture_lod_scale`, `r_texture_nonstreaming_load 0/1`, `r_texture_eager_eviction`.
