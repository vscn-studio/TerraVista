# TerraVista

[简体中文](README.md) · English

High-performance voxel terrain LOD rendering for Vintage Story. TerraVista draws hills, shorelines and vegetation beyond the game's view distance using chunk data from their actual world coordinates. You can adjust the terrain radius independently. The game handles collisions, entities and block interaction within its normal chunk range.

**Game** Vintage Story 1.22.7 · **Version** 1.0.1 · **Author** HansJack · **Mod ID** `terravista`

## Install and play

1. The release package is `terravista_1.0.1.zip`. Get it from this repository's **Releases** when published, or build it from source below. Place the ZIP in `Mods/` under your **game data directory**, replacing any older TerraVista package. Keep the file zipped.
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

## 1.0.0 test coverage

An offline singleplayer run used a vanilla view distance of 128 blocks. After a 180° turn in place, a column 288 blocks ahead was drawn and terrain 576 blocks ahead was written to cache. Looking straight down from 2,560 blocks gave coverage of all 241 columns intersecting a horizontal radius of 256 blocks.

A separate run used a natural 25,000 × 25,000-block world, an 8 GB GPU and a render radius of 16,384 blocks. Starting with an empty cache, the central 9×9 columns had draw coverage in 13.2 seconds. Across those 81 columns, 82,944 surface samples and 16,011,264 detail voxels matched a snapshot of the same world taken before launch. A separate CPU regression checked selection across all 609,961 columns.

## Build and contribute

Use the .NET 10 SDK or later. Set `VINTAGE_STORY` to your Vintage Story 1.22.7 **installation directory** and run the following PowerShell commands from the repository root. The build writes `artifacts/terravista_1.0.1.zip`.

```powershell
$env:VINTAGE_STORY = 'D:\Vintagestory'
dotnet build TerraVista.csproj -c Release
```

Use GitHub Issues to report bugs and pull requests to propose changes. The contribution guide covers reproduction details, regression commands and the in-game overview test. [Contribution guide](CONTRIBUTING.md)

## License and credits

TerraVista's original code and documentation are MIT licensed. Copyright © 2026 HansJack. Vintage Story assets and third-party components retain their respective licenses. [MIT license](LICENSE) · [Third-party notices and technical references](THIRD_PARTY_NOTICES.md)
