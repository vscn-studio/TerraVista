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

## 材质与渲染诊断 / Material and render diagnostics

`dotnet run --project tests/GeometryChecks.csproj -c Release -- --material-matrix D:/TerraVistaBench/Materials`
生成 1,080 个 CPU 网格案例：九种合成材质场景、五档距离、四个水平方向、两个俯仰角及三个 FOV。记录生成耗时、分配量、面数和上传字节数。它不测 GPU，也不代表所有原版或模组方块组合。

The material matrix measures CPU meshing and packing across nine synthetic scenes, five distances, four headings, two pitches and three FOVs. It is not a GPU benchmark or an exhaustive test of actual block combinations.

行走或飞行命令加 `-MaterialAudit`，会在帧率计时结束后分批读取当前游戏全部方块的默认模型，输出 `block-models.csv` 和 `entity-census.csv`。模型查询可能命中游戏缓存，不能将查询时间当作独立烘焙耗时；实体表仅统计当前已加载实体。TerraVista 不接管原版实体渲染。

Add `-MaterialAudit` to a Walk or Flight run to inspect every registered default block model after frame timing ends. `block-models.csv` records model sizes, directional triangles, lookup allocations and errors. Lookups may hit native caches; these are not isolated bake timings. `entity-census.csv` counts loaded entities, whose rendering remains owned by the game.

`render-costs.csv` 每八帧用异步 GPU 时间戳采样，分别记录 TerraVista 深度、不透明颜色和透明绘制，以及整个不透明/透明回调的 CPU 提交耗时和 GPU 区间。它不是逐方块 GPU 成本；GPU 区间可能包括驱动等待。`initially_finest` 表示起初已有最高精度的列，不能计作粗到细加载成功或零延迟细化。

`render-costs.csv` samples every eighth frame with deferred GPU timestamps for depth, opaque colour, transparency and complete render callbacks. CPU submission time and GPU intervals are separate; intervals can include driver waits. These are not per-block GPU costs. `initially_finest` columns start at full precision and do not establish coarse-to-fine latency.

默认仅在计时结束后截图。`-CaptureTransitions` 额外保存缩放/广角截图，但同步截图会产生长帧，不能将该次运行的最慢帧作为纯游戏性能。By default screenshots are saved after timing. `-CaptureTransitions` also captures zoom and wide views during play; synchronous capture introduces stalls, so its worst-frame results include capture overhead.

光照问题请使用 `-SsaoQuality 2 -Shadows 2 -LightingAudit` 复测。SSAO 默认值为 0，不能把关闭 SSAO 的性能结果直接用于开启后的场景。计时结束后，光照检查固定镜头切换昼夜、阴影和平滑阴影，并核对远景天空光基准及后台设置同步；截图不能单独证明移动时没有闪烁。

For lighting regressions use `-SsaoQuality 2 -Shadows 2 -LightingAudit`. SSAO defaults to 0, so those timings are not measurements with SSAO enabled. After route timing, the audit fixes the camera, changes daylight, cast shadows and smooth shadows, and checks the distant open-sky reference and worker settings. Still screenshots alone do not establish flicker-free movement.

飞行添加 `-TemporalAudit`，会在静止缩放阶段异步采样画面中心 256×128 像素，仅比较相机与地形深度不变的相邻帧。`temporal-frames.csv` 记录每像素最大 RGB 通道差的均值，以及差值超过 8/255 的比例；暗色分类只是亮度代理，并不代表已识别阴影。风、光照和资源更新仍可能影响结果，不是整张画面的闪烁判定。`-ModPackage` 可使用指定 ZIP 做旧版对照。

Flight `-TemporalAudit` captures a deferred 256×128 centre patch during stationary zoom. It compares consecutive frames only where the camera and terrain depth remain stable, reporting the mean per-pixel maximum RGB-channel delta and fraction above 8/255. Its dark-pixel category is a luminance proxy, not shadow detection. Wind, lighting and streaming still contribute; this is not a whole-screen flicker verdict. `-ModPackage` selects an older ZIP for comparison.

## 提交修改 / Open a pull request

围绕一个改动提交 PR，说明对玩家的影响和实际完成的验证。构建包放在本机的 `artifacts/`，发布时可作为 GitHub Release 附件上传。需要展示问题时，可将截图附在 Issue 或 PR 中。`docs/`、测试图片和运行输出保留在本机。引入第三方代码或素材时，请注明来源、版本和许可证，并保留上游署名。

Keep a pull request focused and describe the player-visible change and the checks you ran. Local packages belong in `artifacts/` and can be attached to a GitHub Release. Attach screenshots to an issue or PR when they help explain a change. Keep `docs/`, test images and run output local. If you introduce third-party code or assets, identify their source, version and license and retain the upstream notices. [Project license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
