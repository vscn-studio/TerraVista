# TerraVista

简体中文 · [English](README_en.md)

TerraVista 是 Vintage Story 的体素地形远景（LOD）模组。在原版视距之外，它按世界坐标读取区块数据，用不同精度的网格绘制远山、海岸和植被。远景半径可以独立调整，碰撞、实体和方块交互仍由游戏按原版视距处理。

**适用游戏** Vintage Story 1.22.7 · **版本** 1.1.0 · **作者** HansJack · **模组 ID** `terravista`

## 安装与使用

1. 发布包名为 `terravista_1.1.0.zip`。发布后可从本仓库的 **Releases** 下载，或按下方步骤从源码构建。将 ZIP 原样放入游戏**数据目录**的 `Mods/`，替换旧版 TerraVista。
2. 进入世界后按 **V** 打开“TerraVista 远景设置”。调整渲染半径和预加载距离，点击“应用”保存。快捷键可在游戏的按键设置中修改。
3. 单人游戏默认由内置服务端提供未探索地形。多人游戏中，客户端和服务端都安装 TerraVista 并开启地形协作后，玩家可加载尚未到访的区域。仅客户端安装时，远景来自游戏已经发给该客户端的区块和本地缓存。

## 远景与地图

- **按视角加载。** 原地转身会优先加载新方向。高空斜视时优先加载视线落点附近，垂直俯视时从脚下向四周补齐。常规视图还会沿视线预取半径外的地形。
- **方块细节。** 取得三维数据后，近处远景可以保留单格台阶、洞口和悬挑。更远处会合并相近的面，窄沟、枝叶和小型建筑可能被简化。已有网格在新网格就绪后交接，重访区域时可从缓存恢复地形。
- **M 世界地图。** 羊皮纸和彩色地图都可在原版探索层下方显示已缓存的地形。“地形”图层控制显示。若 **M** 无法打开地图，可检查按键绑定、世界的 `allowMap` 设置和玩家地图权限。

| 聊天栏命令 | 用途 |
| --- | --- |
| `.terravista` | 查看原版视距、远景覆盖列数、服务端协作状态和地形缓冲用量。 |
| `.terravista distance 16384` | 将远景半径设为 16,384 格。按 V 可调整同一设置。 |
| `.terravista overview on` | 以相机为中心，按当前半径作为半边长加载方形区域，关闭地形雾。 |
| `.terravista overview off` | 恢复常规圆形视图和天气雾。 |

高空观察模式在本次世界会话内生效。云层由游戏的图形设置单独控制。

## 配置与缓存

配置文件位于游戏数据目录的 `ModConfig/`。距离以格为单位，每列区块宽 32 格。

| 文件 | 设置 | 默认值 | 作用 |
| --- | --- | --- | --- |
| `terravista.json` | `HorizonDistanceBlocks` | `3072` | 渲染半径，256–32,768 格 |
| `terravista.json` | `PreloadDistanceBlocks` | `512` | 半径外预取距离，0–4,096 格，0 关闭预取 |
| `terravista.json` | `UseServerAssistance` | `true` | 向服务端请求地形 |
| `terravista-server.json` | `EnableWorldgenAssistance` | `true` | 允许服务端响应地形请求 |
| `terravista-server.json` | `GenerateMissingColumns` | `true` | 通过原版生成队列补全尚未存档的列 |
| `terravista-server.json` | `MaxDistanceBlocks` | `32768` | 服务端允许的水平请求半径，256–32,768 格 |
| `terravista-server.json` | `ConcurrentColumns` | `2` | 单列请求并发数，1–6 |

缓存按世界保存在 `Cache/TerraVista/<世界标识哈希>/surface-v1.sqlite`。首次访问时，地形随服务端读取或生成区块逐步补齐。关闭 `GenerateMissingColumns` 后，存档与缓存中均无数据的位置会留空。服务端半径也限制预加载和方形观察范围。从边长 25,000 格的世界中心看到四角，需要服务端半径至少 17,678 格。

### 远景纹理分辨率

在客户端的 `ModConfig/terravista.json` 中加入或编辑以下配置，然后重启客户端。将 `Enabled` 设为 `true` 可启用。下列值为默认值。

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

TerraVista 将符合条件的不透明方块面复制到自己的 GPU 图集，每帧最多处理两张，完成后供所有引用该纹理的远景网格复用。默认分辨率上限随相机水平距离变化。小于 512 格为 32×32，512–2,047 格为 16×16，2,048–8,191 格为 8×8，8,192 格起为 4×4。小于上限的原图从自身分辨率开始。启用 mipmap 后，屏幕上更小的面可以使用更粗的层级。

- `MaxTextureResolution` 范围为 4–64，`MinTextureResolution` 为 1 到最大值，两者向下取 2 的整数次幂。`DistanceBasedScaling: false` 关闭距离分档。`GenerateMipmaps: false` 关闭按屏幕大小过滤，已开启的距离档仍会生成。`CacheProcessedTextures: false` 关闭整个纹理缓存。
- 原版近景、烘焙模型的 UV、树叶与草的透明边缘、动态液体和表土的草皮覆盖层沿用游戏图集。缓存最多容纳 256 张方形纹理，原版图集占满八个采样槽时也沿用原版纹理。
- 缓存额外分配显存，原版图集仍由游戏使用。`.terravista` 中的 `texture cache` 会给出已缓存纹理数及实际分配的 KiB。

## 1.1.0 更新

- 远景湖冰与水面进入游戏的透明渲染阶段，可以透出下方的方块。树叶按所在地的气候、季节和天光着色，远处树冠内部被遮住的枝叶可跳过绘制。
- 客户端分片采集区块，后台处理高落差地形的剖面。不透明和透明网格分批提交，视角与原版区块可见性都未变化时复用 GPU 剔除结果。
- 新增可选的远景纹理分辨率优化。默认关闭，可在 `.terravista` 中查看已缓存的纹理数量和分配的显存。
- 包含 1.0.1 的专用服加载修复，服务器可在缺少 `OpenTK.Graphics` 时发现地形协作系统。

在 Vintage Story 1.22.7 独立单人世界中，用 RTX 4070 Laptop GPU、1280×720 分辨率、128 格原版视距和 1,024 格远景半径，从 208 格外观察同一组树、湖冰和浅水。原版参考图使用 512 格视距。同一机位的 GPU 绘制提交从 36 次降至 18 次。每种设置各取两次 12 秒稳态样本，1.0.1 的 P95 帧时间为 1.55–2.30 ms，1.1.0 默认设置为 1.64–2.08 ms，开启纹理缓存为 2.09–2.17 ms。该场景缓存 39 张纹理，额外分配 1,365 KiB 显存。首次加载和传送仍测到秒级长帧。

对 9 个已加载区块列各做 8 次预热后的采集。每列最长连续主线程占用的 P95 从 3.206 ms 降至 0.943 ms，整列采集耗时的 P95 从 3.206 ms 降至 1.088 ms。

## 1.0.0 测试范围

在原版视距 128 格的离线单人测试中，玩家原地转身 180° 后，新方向 288 格处的区块列开始绘制，576 格处的地形已写入缓存。升至 2,560 格俯视时，与 256 格水平半径相交的 241 列全部覆盖。

另在 25,000 × 25,000 格的原版自然世界中，用 8 GB 显卡、16,384 格远景半径，从空缓存观察中心 9×9 列。81 列在 13.2 秒内全部绘制，82,944 个地表位置及 16,011,264 个细节体素与启动前的同一世界存档吻合。整图 609,961 列的选择范围另经 CPU 回归测试。

## 构建与贡献

使用 .NET 10 SDK 或更新版本，将 `VINTAGE_STORY` 指向 Vintage Story 1.22.7 的**安装目录**。在仓库根目录运行以下 PowerShell 命令，安装包会生成在 `artifacts/terravista_1.1.0.zip`。

```powershell
$env:VINTAGE_STORY = 'D:\Vintagestory'
dotnet build TerraVista.csproj -c Release
```

可通过 GitHub Issues 报告问题，通过 Pull Request 提交修改。复现信息、回归命令和高空观察测试步骤见[贡献指南](CONTRIBUTING.md)。

## 许可与署名

TerraVista 的原创代码和文档采用 MIT 许可证，版权所有 © 2026 HansJack。Vintage Story 的游戏资源及第三方组件适用各自的许可。[MIT 许可证](LICENSE) · [第三方版权与技术参考](THIRD_PARTY_NOTICES.md)
