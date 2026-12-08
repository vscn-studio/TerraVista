# Contributing to TerraVista · 贡献指南

[简体中文 README](README.md) · [English README](README_en.md)

## 报告问题 / Report an issue

在 GitHub Issues 中描述预期结果、实际结果，以及能触发问题的最短步骤。对于远景问题，请注明 Vintage Story 和 TerraVista 版本、单人或多人、原版视距、远景半径、预加载距离和服务端协作状态。若只在首次加载、返回旧区域或高空俯视时出现，也请注明。性能报告可附 GPU、分辨率及 `.terravista` 的输出。

In a GitHub issue, describe what you expected, what happened and how to reproduce it. For terrain issues, include the game and mod versions, singleplayer or multiplayer, vanilla view distance, LOD radius, preload distance and server assistance setting. Mention whether the cache was empty or warm and whether camera direction or altitude mattered. For performance reports, include the GPU, resolution and output of `.terravista`.

## 构建与回归 / Build and test

使用 .NET 10 SDK 或更新版本，设置 `VINTAGE_STORY` 指向已安装的 Vintage Story 1.23.0-pre.3，并从仓库根目录运行。Release ZIP 位于 `artifacts/terravista_1.0.0-rc.1.zip`。

Use the .NET 10 SDK or later and point `VINTAGE_STORY` at a Vintage Story 1.23.0-pre.3 installation. Run these commands from the repository root. The Release ZIP is written to `artifacts/terravista_1.0.0-rc.1.zip`.

```powershell
$env:VINTAGE_STORY = 'D:\Vintagestory'
dotnet build TerraVista.csproj -c Release
dotnet run --project tests/GeometryChecks.csproj -c Release
dotnet run --project tests/GeometryChecks.csproj -c Release -- --check-server-load artifacts/terravista_1.0.0-rc.1.zip $env:VINTAGE_STORY
dotnet run --project tests/GeometryChecks.csproj -c Release -- --radius-32768
```

第一项回归检查几何、缓存和区块交接。`--check-server-load` 检查专用服能否在缺少 `OpenTK.Graphics` 时从发布包加载服务端模组系统。最后一条命令检查 32,768 格半径内的覆盖面积。渲染对比请记录相同的机位、世界和设置，并标出实际测量区域。

The first test covers geometry, caching and transitions between native chunks and LOD meshes. `--check-server-load` checks that the packaged server mod system can load without `OpenTK.Graphics`. The last command checks the covered area at a 32,768-block radius on the CPU. For visual comparisons, use the same camera, world and settings, and identify the area you measured.

## 游戏内性能测试 / In-game benchmarks

在 Windows PowerShell 7 中运行。每次测试创建独立数据目录。步行从新建的原版生存世界和空缓存开始。俯视和飞行用 SQLite 备份读取指定存档，飞行另读取该世界在 `.TerraVista` 中的缓存。使用与游戏运行时兼容的 MVL 离线启动器 `VSRun.dll`。默认原版视距为 128 格，阴影质量为 1，计时为 60 秒。

Use PowerShell 7 on Windows with an offline MVL `VSRun.dll` compatible with the game runtime. Each run creates a separate profile. Walk creates a survival world with an empty cache. Overview and Flight take SQLite snapshots of the supplied save. Flight also snapshots the matching world cache under `.TerraVista`. Defaults are native view distance 128, shadow quality 1 and a 60-second measurement. [MVL](https://github.com/scgm0/MVL)

```powershell
$run = @{
    GamePath = $env:VINTAGE_STORY
    VSRun = 'D:/Tools/VSRun/VSRun.dll'
    OutputRoot = 'D:/TerraVistaBench'
    Seconds = 60
}
./tests/Run-Route.ps1 @run -Route Walk
./tests/Run-Route.ps1 @run -Route Overview -Save 'D:/Worlds/generated.vcdbs'
./tests/Run-Route.ps1 @run -Route Flight -Save 'D:/Worlds/ridge.vcdbs' `
    -CacheRoot 'D:/Worlds/.TerraVista' -FlightStart 12800,285,12800
```

| 路线 / Route | 验证与输出 / Measurements |
| --- | --- |
| Walk | 沿已加载的干燥地面按 W 前进，遇到台阶按空格跳跃，遇水、落差或持续受阻时转向。记录实际起跳、落地、涉水帧和最长停滞时间。 The walker checks dry footing across its width and landing distance, jumps at obstacles and turns away from water. A wet gameplay frame fails the run. `movement.csv` records input and takeoffs. `walk-skyline.csv` flags vertical reversals after correcting for camera pitch and roll and identifies airborne frames for inspection. A wet or enclosed spawn can be repositioned on verified dry ground before timing starts. |
| Overview | 先核对独立副本的原版地图列，再俯视整张地图，关闭雾和云，检查原版阴影阶段、深度纹理与光照强度。 `loading` covers the time to full ownership, and `covered` times the complete footprint. The capture attributes each interior pixel to LOD or native terrain and compares sampled positions with the native save after play so seasonal and other simulated block updates are included. An incomplete source fails the audit. |
| Flight | 在同一存档的暖缓存中锁定水平飞行。起始高度至少高于世界高度两格，保证全程飞越水面。70° 视场飞行后停住，缩至 25° 并恢复飞行，再扩大至 95°。 Flight holds altitude above the world ceiling while the camera looks toward terrain. `flight-lod.csv` follows fixed visible columns across zoom, `refinement.csv` reports time to a finer uploaded mesh, and `flight-ahead.csv` samples coverage along the flight path. A tile step of zero means no LOD owner. Profile step is the widest sampled footprint in the uploaded column, in blocks. Zero means no measured footprint. Repacking identical profiles into smaller tiles does not count as refinement. |

`frames.csv` 记录每帧耗时，`timings.csv` 分阶段记录 P50、P95、P99、最慢帧、超出 16.67 ms 的帧数和连续慢帧数。加 `-RequireStable60` 可让任一游戏帧超出预算时返回失败。`joining` 单列首次进入世界的渲染帧，步行和飞行也记录启动至可以移动的时间。俯视可用 `-CameraAltitude 1127` 指定高度，以配置的视场角复测同一接缝。报告显卡、实际分辨率、地图尺寸和覆盖列数。

`frames.csv` contains frame times and `timings.csv` reports percentiles, worst frame, slow-frame counts and the longest run over the 60 FPS budget per phase. Pass `-RequireStable60` to fail a route if any gameplay frame exceeds the budget. Startup frames appear under `joining`. Overview accepts `-CameraAltitude` for comparisons at a fixed altitude and FOV. Report the GPU, actual framebuffer size, map dimensions and covered columns. For a selected area, `Run-Overview.ps1 -Area X,Z,Width` also accepts a camera offset. [Route script](tests/Run-Route.ps1) · [Overview script](tests/Run-Overview.ps1)

## 提交修改 / Open a pull request

围绕一个改动提交 PR，说明对玩家的影响和实际完成的验证。构建包放在本机的 `artifacts/`，发布时可作为 GitHub Release 附件上传。需要展示问题时，可将截图附在 Issue 或 PR 中。`docs/`、测试图片和运行输出保留在本机。引入第三方代码或素材时，请注明来源、版本和许可证，并保留上游署名。

Keep a pull request focused and describe the player-visible change and the checks you ran. Local packages belong in `artifacts/` and can be attached to a GitHub Release. Attach screenshots to an issue or PR when they help explain a change. Keep `docs/`, test images and run output local. If you introduce third-party code or assets, identify their source, version and license and retain the upstream notices. [Project license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
