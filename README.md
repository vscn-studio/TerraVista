# TerraVista

简体中文 · [English](README_en.md)

TerraVista 是 Vintage Story 的体素地形远景（LOD）模组。在原版视距之外，它按世界坐标读取区块数据，用不同精度的网格绘制远山、海岸和植被。远景半径可以独立调整，碰撞、实体和方块交互仍由游戏按原版视距处理。

**适用游戏** Vintage Story 1.22.7 · **版本** 1.0.1 · **作者** HansJack · **模组 ID** `terravista`

## 安装与使用

1. 发布包名为 `terravista_1.0.1.zip`。发布后可从本仓库的 **Releases** 下载，或按下方步骤从源码构建。将 ZIP 原样放入游戏**数据目录**的 `Mods/`，替换旧版 TerraVista。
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

## 1.0.0 测试范围

在原版视距 128 格的离线单人测试中，玩家原地转身 180° 后，新方向 288 格处的区块列开始绘制，576 格处的地形已写入缓存。升至 2,560 格俯视时，与 256 格水平半径相交的 241 列全部覆盖。

另在 25,000 × 25,000 格的原版自然世界中，用 8 GB 显卡、16,384 格远景半径，从空缓存观察中心 9×9 列。81 列在 13.2 秒内全部绘制，82,944 个地表位置及 16,011,264 个细节体素与启动前的同一世界存档吻合。整图 609,961 列的选择范围另经 CPU 回归测试。

## 构建与贡献

使用 .NET 10 SDK 或更新版本，将 `VINTAGE_STORY` 指向 Vintage Story 1.22.7 的**安装目录**。在仓库根目录运行以下 PowerShell 命令，安装包会生成在 `artifacts/terravista_1.0.1.zip`。

```powershell
$env:VINTAGE_STORY = 'D:\Vintagestory'
dotnet build TerraVista.csproj -c Release
```

可通过 GitHub Issues 报告问题，通过 Pull Request 提交修改。复现信息、回归命令和高空观察测试步骤见[贡献指南](CONTRIBUTING.md)。

## 许可与署名

TerraVista 的原创代码和文档采用 MIT 许可证，版权所有 © 2026 HansJack。Vintage Story 的游戏资源及第三方组件适用各自的许可。[MIT 许可证](LICENSE) · [第三方版权与技术参考](THIRD_PARTY_NOTICES.md)
