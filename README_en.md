# TerraVista

[简体中文](README.md) · English

High-performance voxel terrain LOD rendering for Vintage Story. TerraVista draws hills, shorelines and vegetation beyond the game's view distance using chunk data from their actual world coordinates. You can adjust the terrain radius independently. The game handles collisions, entities and block interaction within its normal chunk range.

**Game** Vintage Story 1.22.7 · **Version** 1.2.1 · **Author** HansJack · **Mod ID** `terravista`

## Install and play

1. The release package is `terravista_1.2.1.zip`. Get it from this repository's **Releases** when published, or build it from source below. Place the ZIP in `Mods/` under your **game data directory**, replacing any older TerraVista package. Keep the file zipped.
2. Enter a world and press **V** to open **TerraVista settings**. Adjust the render radius and preload distance, then select **Apply**. You can rebind the key in the game's controls.
3. In singleplayer, the integrated server supplies unexplored terrain by default. In multiplayer, install TerraVista and enable terrain assistance on both the client and server to see places you have yet to visit. A client-only installation draws from chunks the game has sent to that client and its local cache.

## Terrain and world map

- **Loading follows the camera.** Turning in place gives the new direction priority. An angled view prioritizes the ground under your line of sight. Looking straight down fills the view outward from below the camera. Normal view also preloads terrain ahead of the render radius.
- **Block detail.** Where 3D data is available, nearby LODs preserve single-block steps, cave openings and overhangs. Farther out, the renderer merges similar faces and may omit narrow channels, branches and small structures. Meshes take over as replacements become ready. Returning to an area restores terrain from cache.
- **World map (M).** Both parchment and color maps can display cached terrain beneath the game's exploration layer. The **Terrain** layer controls visibility. If **M** does not open the map, check the key binding, the world's `allowMap` setting and the player's map permissions.

| Client chat command | Effect |
| --- | --- |
| `.terravista` | Show the game's view distance, covered columns, server assistance status and terrain buffer usage. |
| `.terravista distance 16384` | Set the terrain radius to 16,384 blocks. The V dialog controls the same setting. |
| `.terravista overview on` | Load a square centered on the camera, using the current radius as its half-width, and turn off terrain fog. |
| `.terravista overview off` | Restore the circular view and weather fog. |

Overview mode lasts for the current world session. Clouds have a separate graphics setting.

## Configuration and cache

Settings live in `ModConfig/` under the game data directory. Distances are in blocks. Each chunk column is 32 blocks wide.

| File | Setting | Default | Effect |
| --- | --- | --- | --- |
| `terravista.json` | `HorizonDistanceBlocks` | `3072` | Render radius, 256–32,768 blocks |
| `terravista.json` | `PreloadDistanceBlocks` | `512` | Preload 0–4,096 blocks past the radius. Set to 0 to disable. |
| `terravista.json` | `UseServerAssistance` | `true` | Request terrain from the server |
| `terravista-server.json` | `EnableWorldgenAssistance` | `true` | Allow the server to answer terrain requests |
| `terravista-server.json` | `GenerateMissingColumns` | `true` | Generate unsaved columns through the game's generation queue |
| `terravista-server.json` | `MaxDistanceBlocks` | `32768` | Maximum horizontal request radius, 256–32,768 blocks |
| `terravista-server.json` | `ConcurrentColumns` | `2` | Concurrent single-column requests, 1–6 |

Each world has its own cache at `Cache/TerraVista/<world-id-hash>/surface-v1.sqlite`. On a first visit, terrain fills in as the server reads or generates columns. With `GenerateMissingColumns` disabled, areas absent from both the save and the cache stay empty. The server radius also limits preload and overview requests. Reaching all four corners from the center of a 25,000-block square world requires a server radius of at least 17,678 blocks.

### Distant texture resolution

Add or edit the following object in the client's `ModConfig/terravista.json` and restart the client. Set `Enabled` to `true` to opt in. The defaults are shown below.

```json
{
  "TextureOptimization": {
    "Enabled": false,
    "MaxTextureResolution": 32,
    "MinTextureResolution": 4,
    "DistanceBasedScaling": true,
    "GenerateMipmaps": true,
    "CacheProcessedTextures": true
  }
}
```

TerraVista copies eligible opaque block-face textures into a separate GPU atlas, up to two sprites per frame. Once a sprite is ready, all horizon meshes using it share the same copy. The default resolution caps are 32×32 texels below 512 blocks of horizontal distance, 16×16 at 512–2,047, 8×8 at 2,048–8,191 and 4×4 from 8,192 onward. Smaller source textures start at their original resolution. With mip filtering enabled, faces that occupy fewer screen pixels can use coarser levels.

- `MaxTextureResolution` accepts 4–64 and `MinTextureResolution` accepts 1 up to that maximum. Both round down to a power of two. Setting `DistanceBasedScaling` to `false` removes the distance bands. Setting `GenerateMipmaps` to `false` disables screen-footprint filtering while retaining the selected distance levels. Setting `CacheProcessedTextures` to `false` disables the texture cache.
- Nearby terrain, baked model UVs, foliage cutouts, animated liquids and grass overlays on topsoil use the game's atlas. The cache holds up to 256 square sprites. If all eight atlas samplers are in use, TerraVista samples the original sprites.
- The cache allocates additional GPU memory alongside the game's atlas. The `texture cache` entry in `.terravista` reports the sprite count and allocated KiB.

## 1.2.1 release notes

Distant terrain now selects a measured block column using the height error allowed at the current zoom. When a steep slope, a tall crown or a cave opening splits an 8×8-block footprint, its children still use the projected size to choose detail. Zooming in restores smaller steps. Water, ice and changes in water level keep their boundaries. This optimization is automatic.

Each configuration ran once on a roughly 90-second route in an offline Vintage Story 1.22.7 save on an i7-12800HX and RTX 4070 Laptop GPU. The route included a fixed camera, turning, lateral travel, approaching the ridge and changing the weather. Both versions used a 128-block vanilla view distance, a 32,768-block horizon, level-one shadows and the distant texture cache, with clouds and SSAO off. The 720p run used cached terrain. The 1080p run also enabled integrated-server assistance, generation of missing columns, a 4,096-block preload and an 8,192-block server radius with two concurrent column requests.

| Full route | 1.1.0 | 1.2.1 |
| --- | ---: | ---: |
| 720p mean FPS / P99 frame time | 210 / 10.26 ms | 323 / 7.63 ms |
| 1080p with assistance, mean FPS / P99 frame time | 201 / 13.22 ms | 254 / 10.48 ms |
| 1080p with assistance, frames over 16.67 ms | 68 / 17,904 | 38 / 22,811 |
| 1080p with assistance, longest frame | 1,225.84 ms | 1,401.46 ms |

The 720p fixed camera covered all 1,536 target columns. From 1.2.0 to 1.2.1, resident meshes fell from 77 to 51 MiB and GPU terrain buffer allocation from 93 to 66 MiB. Their depth buffers contained 2,674 and 2,668 terrain pixels beyond 10,000 blocks respectively. The vanilla reference showed sky at those coordinates and recorded a full-route P99 of 2.48 ms.

At 1080p, the two versions covered 1,024 and 1,536 target columns respectively by the end of the initial 25-second loading window. In 1.2.1, a process-wide garbage collection pause overlapped 1,398.61 ms of the longest frame. At 720p, 24 of 28,829 frames exceeded 16.67 ms, with a 1,404.60 ms peak during lateral travel. Both runs still experienced frame drops.

A separate camera looked at the same tree canopy, lake ice and shallow water from 208 blocks away with level-one shadows. Vanilla used a 512-block view distance. Version 1.2.1 used a 128-block vanilla distance and a 1,024-block horizon. In the tile-draw compatibility renderer, the mean absolute per-channel RGB differences from vanilla over the three fixed sample regions were 9.59, 4.66 and 4.41 respectively on a 0–255 scale.

## 1.2.0 release notes

- Terrain detail follows the projected size of a block. Distant, gently varying terrain can use 2-, 4- or 8-block footprints. Shorelines, lake ice, prominent cave openings, steep slopes and tall canopy edges retain finer samples. Zooming in restores detail.
- Distant slopes use measured terrain heights and the current sun direction. With game shadows enabled, slopes in four directions approximate how much terrain blocks low-angle sunlight. In normal view, distant ridges gradually take on the color of the sky behind them. Overview mode keeps its clear view.
- The indirect renderer builds compact terrain rectangles directly and culls groups by location and material pass. Large mesh uploads span multiple frames, with a limit of 128 or 512 KiB of geometry per frame based on the previous frame time. The previous mesh stays visible until the replacement is ready.
- The client spreads complex model baking over several frames and updates changed coverage regions as the camera moves. Cloud grid size follows the game's view distance. Existing terrain caches remain compatible.

An offline Vintage Story 1.22.7 save was used to compare 1.1.0 and 1.2.0 on an i7-12800HX and RTX 4070 Laptop GPU at 1280×720. Both runs used a 128-block vanilla view distance, a 32,768-block horizon, level-one shadows and the distant texture cache. Clouds, SSAO, preloading and server assistance were off. Both versions drew all 1,536 cached columns in a 48×32-column mountain area about 10,800 blocks from the camera.

| Same route | 1.1.0 | 1.2.0 |
| --- | ---: | ---: |
| Average frame rate over approximately 90 seconds | 210 FPS | 224 FPS |
| P99 frame time across the route | 10.26 ms | 8.39 ms |
| P99 frame time at the fixed viewpoint | 10.19 ms | 6.62 ms |
| P99 frame time during 384 blocks of lateral travel | 13.54 ms | 9.94 ms |
| Resident mesh / allocated GPU terrain buffers at the fixed viewpoint | 163 / 169 MiB | 77 / 93 MiB |

In 1.2.0, 34 of 20,094 frames took longer than 16.67 ms. The longest was 86.72 ms. Loading, travel and weather transitions can still drop below 60 FPS. The fixed camera's depth buffer contained 2,674 terrain pixels beyond 10,000 blocks. Their mean per-channel RGB difference from a matching vanilla sky screenshot fell from 36.5 to 14.1 on a 0–255 scale.

## 1.1.0 release notes

- Distant lake ice and water use the game's transparency pass so submerged blocks show through. Foliage uses the local climate, season and skylight. Enclosed foliage can be culled in distant canopies.
- The client captures chunks in slices and builds profiles for tall terrain on the cache worker. Opaque and transparent geometry have separate draw ranges. GPU culling results are reused while the camera and native chunk visibility stay the same.
- Added optional distance-based texture resolution for horizon meshes. It is off by default. The `.terravista` command reports the number of cached sprites and allocated texture memory.
- Includes the 1.0.1 dedicated-server loading fix. The server can discover the terrain assistance system without `OpenTK.Graphics`.

An offline Vintage Story 1.22.7 scene used an RTX 4070 Laptop GPU at 1280×720, a vanilla distance of 128 blocks and a horizon radius of 1,024. The camera faced the same trees, lake ice and shallow water from 208 blocks away. The vanilla reference used a 512-block view distance. GPU draw submissions at that camera position fell from 36 to 18. Across two 12-second steady-state samples per setting, P95 frame times were 1.55–2.30 ms in 1.0.1, 1.64–2.08 ms with 1.1.0 defaults and 2.09–2.17 ms with the texture cache enabled. The cache held 39 sprites and allocated an additional 1,365 KiB. First visits and teleports still produced occasional frame times above one second.

A separate measurement captured nine loaded chunk columns eight times each after warm-up. P95 for the longest uninterrupted main-thread slice per column fell from 3.206 ms to 0.943 ms. P95 total capture time per column fell from 3.206 ms to 1.088 ms.

## 1.0.0 test coverage

An offline singleplayer run used a vanilla view distance of 128 blocks. After a 180° turn in place, a column 288 blocks ahead was drawn and terrain 576 blocks ahead was written to cache. Looking straight down from 2,560 blocks gave coverage of all 241 columns intersecting a horizontal radius of 256 blocks.

A separate run used a natural 25,000 × 25,000-block world, an 8 GB GPU and a render radius of 16,384 blocks. Starting with an empty cache, the central 9×9 columns had draw coverage in 13.2 seconds. Across those 81 columns, 82,944 surface samples and 16,011,264 detail voxels matched a snapshot of the same world taken before launch. A separate CPU regression checked selection across all 609,961 columns.

## Build and contribute

Use the .NET 10 SDK or later. Set `VINTAGE_STORY` to your Vintage Story 1.22.7 **installation directory** and run the following PowerShell commands from the repository root. The build writes `artifacts/terravista_1.2.1.zip`.

```powershell
$env:VINTAGE_STORY = 'D:\Vintagestory'
dotnet build TerraVista.csproj -c Release
```

Use GitHub Issues to report bugs and pull requests to propose changes. The contribution guide covers reproduction details, regression commands and the in-game overview test. [Contribution guide](CONTRIBUTING.md)

## License and credits

TerraVista's original code and documentation are MIT licensed. Copyright © 2026 HansJack. Vintage Story assets and third-party components retain their respective licenses. [MIT license](LICENSE) · [Third-party notices and technical references](THIRD_PARTY_NOTICES.md)
