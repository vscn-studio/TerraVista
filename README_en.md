# TerraVista

[简体中文](README.md) · English

TerraVista draws hills, shorelines and vegetation beyond Vintage Story’s native view distance using chunk data from the world. The horizon radius is adjustable. Cached terrain is also visible on the **Terrain** layer of the **M** world map.

**Game** Vintage Story 1.23.0-pre.3 · **Version** 1.0.0-rc.1 · **Author** HansJack

## Installation

Place `terravista_1.0.0-rc.1.zip` in `Mods/` under your game data directory, replacing any older version. Keep the file zipped. Singleplayer uses the integrated server. In multiplayer, a client-only installation draws terrain the client has received and cached. Install TerraVista and enable terrain assistance on both sides to request areas you have yet to visit.

The default 36,864-block radius reaches across the diagonal of a 25,600 × 25,600 world. On entry, TerraVista streams generated terrain and refines ridges, canopies and overhangs according to their projected size. Servers with missing-column generation enabled can extend the map one column at a time while idle.

Enable **Load distant terrain across the full map** under **V → Terrain** to calculate coverage from the player's position to the map boundaries and survey existing terrain in batches. This option requires TerraVista, terrain assistance, and a sufficient request radius on the server. Missing columns follow the server's generation setting.

## V key settings

Press **V** in a world. You can switch tabs while editing. Select **Apply** to save all edits. Selecting **Cancel** or closing the window discards them.

| Tab | Settings | Takes effect |
| --- | --- | --- |
| Terrain | Render radius (256–36,864 blocks), preload distance (0–4,096 blocks), server requests, full-map loading, TAAU | In the current world |
| Textures | Distant texture optimization, caching, maximum and minimum resolution, screen-space scaling, mipmap filtering | In the current world |
| Server | Terrain assistance, missing-column generation policy, maximum request distance, concurrent column requests | After restarting the server or reopening a singleplayer world |

Under **V → Textures**, enable distant texture optimization, caching and screen-space scaling. Set the minimum to **1×1**, the maximum to **Native**, then select **Apply**. These are the defaults. Readable faces use native textures and distant surfaces progressively use each material's own color. Foliage, ice and water retain native alpha, with separate colors for grass tops and sides. A fixed **1×1** maximum uses the material palette and skips the detail atlas.

Client settings are saved in `ModConfig/terravista.json`. The Server tab reads `ModConfig/terravista-server.json` from the connected server. Players with the `controlserver` privilege can edit it. Older servers and servers without TerraVista show an availability notice.

Under **V → Server → Map pregeneration**, enter **0** for the full map or a radius in blocks for a square around the map centre. **Start / resume** and **Pause** take effect immediately. The progress bar shows completed columns and the number in flight. All players can view progress. Admins can control the task, which continues when the window closes.

## Commands

**V → Terrain → TAAU** is enabled by default; click **Apply** to switch immediately. Opaque distant terrain is shaded at about 67% resolution and reconstructed using depth and previous frames. Native near terrain, UI and transparent water keep their existing paths. Motion may look temporarily softer and history buffers use additional VRAM. Unsupported drivers fall back automatically. The configuration key is `TaauEnabled`.

- `.terravista` shows terrain coverage, server assistance and texture cache usage.
- `.terravista distance 16384` sets the render radius to 16,384 blocks.
- Admins can run `/terravista preload start` for the full map or `/terravista preload start 2048` for a square within 2,048 blocks of the map center. Check progress with `/terravista preload status` and pause with `/terravista preload stop`. Enable missing column generation first. Active jobs save progress with the world and resume after restart.
- `.terravista overview on` opens a square, fog-free terrain view. Use `.terravista overview off` to return to the normal view.

## Build and license

Use the .NET 10 SDK or later. Set `VINTAGE_STORY` to the game installation directory and run `dotnet build TerraVista.csproj -c Release`. The package is written to `artifacts/`. [Contribution guide](CONTRIBUTING.md)

TerraVista’s original code and documentation are MIT licensed. Copyright © 2026 HansJack. [MIT license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
