# TerraVista

[简体中文](README.md) · English

TerraVista draws hills, shorelines and vegetation beyond Vintage Story’s native view distance using chunk data from the world. The horizon radius is adjustable. Cached terrain is also visible on the **Terrain** layer of the **M** world map.

**Game** Vintage Story 1.22.7 · **Version** 1.3.0 · **Author** HansJack

## Installation

Place `terravista_1.3.0.zip` in `Mods/` under your game data directory, replacing any older version. Keep the file zipped. Singleplayer uses the integrated server. In multiplayer, a client-only installation draws terrain the client has received and cached. Install TerraVista and enable terrain assistance on both sides to request areas you have yet to visit.

## V key settings

Press **V** in a world. You can switch tabs while editing. Select **Apply** to save all edits. Selecting **Cancel** or closing the window discards them.

| Tab | Settings | Takes effect |
| --- | --- | --- |
| Terrain | Render radius (256–32,768 blocks), preload distance (0–4,096 blocks), requests to the server | In the current world |
| Textures | Distant texture optimization, caching, maximum and minimum resolution, distance scaling, mipmap filtering | In the current world |
| Server | Terrain assistance, missing column generation, maximum request distance, concurrent column requests | After restarting the server or reopening a singleplayer world |

To **enable the distant texture cache**, open **V → Textures**, turn on both **Optimize distant textures** and **Cache processed textures**, then select **Apply**. The default resolution range is 4×4 to 32×32 and applies only to distant terrain.

Client settings are saved in `ModConfig/terravista.json`. The Server tab reads `ModConfig/terravista-server.json` from the connected server. Players with the `controlserver` privilege can edit it. Older servers and servers without TerraVista show an availability notice.

## Commands

- `.terravista` shows terrain coverage, server assistance and texture cache usage.
- `.terravista distance 16384` sets the render radius to 16,384 blocks.
- `.terravista overview on` opens a square, fog-free terrain view. Use `.terravista overview off` to return to the normal view.

## Build and license

Use the .NET 10 SDK or later. Set `VINTAGE_STORY` to the game installation directory and run `dotnet build TerraVista.csproj -c Release`. The package is written to `artifacts/`. [Contribution guide](CONTRIBUTING.md)

TerraVista’s original code and documentation are MIT licensed. Copyright © 2026 HansJack. [MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
