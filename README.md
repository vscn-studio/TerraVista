# TerraVista

简体中文 · [English](README_en.md)

TerraVista 根据世界中的真实区块数据，在 Vintage Story 原版视距之外绘制远山、海岸和植被。远景半径可独立调整，已缓存的地形也可在 **M** 世界地图的“地形”图层查看。

**适用游戏** Vintage Story 1.22.7 · **版本** 1.3.0 · **作者** HansJack

## 安装

将 `terravista_1.3.0.zip` 原样放入游戏数据目录的 `Mods/`，替换旧版。单人游戏使用内置服务端。多人游戏仅客户端安装时可显示已收到并缓存的地形。客户端和服务端都安装并开启地形协作后，还能请求尚未到访的区域。

## V 键设置

进入世界后按 **V**。切换页签会保留本次编辑，点 **应用** 保存，点 **取消** 或关闭窗口可放弃修改。

| 页签 | 可调整的设置 | 生效时间 |
| --- | --- | --- |
| 地形 | 远景半径（256–32,768 格）、预加载距离（0–4,096 格）、向服务端请求地形 | 当前世界 |
| 纹理 | 远景纹理优化、缓存、最大和最小分辨率、按距离缩放、Mipmap 过滤 | 当前世界 |
| 服务端 | 地形协作、缺列生成、最大请求半径、并发区块列数 | 重启服务器，或在单人游戏中重新进入世界 |

要**开启远景纹理缓存**，在 **V → 纹理** 同时打开 **启用远景纹理优化** 和 **缓存已处理纹理**，然后点 **应用**。默认分辨率范围为 4×4 至 32×32，仅用于远景。

客户端设置保存在 `ModConfig/terravista.json`。服务端页显示当前服务器的 `ModConfig/terravista-server.json`，拥有 `controlserver` 权限的玩家可以修改。旧版或未安装 TerraVista 的服务器会显示配置不可用。

## 常用命令

- `.terravista` 查看远景覆盖、服务端协作和纹理缓存占用。
- `.terravista distance 16384` 将远景半径设为 16,384 格。
- `.terravista overview on` 开启无地形雾的方形观察模式，`.terravista overview off` 恢复常规视图。

## 构建与许可

使用 .NET 10 SDK 或更新版本，将 `VINTAGE_STORY` 指向游戏安装目录，运行 `dotnet build TerraVista.csproj -c Release`。安装包位于 `artifacts/`。[贡献指南](CONTRIBUTING.md)

TerraVista 的原创代码和文档采用 MIT 许可证，版权所有 © 2026 HansJack。[MIT 许可证](LICENSE) · [第三方声明](THIRD_PARTY_NOTICES.md)
