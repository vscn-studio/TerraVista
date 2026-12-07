# Contributing to TerraVista · 贡献指南

[简体中文 README](README.md) · [English README](README_en.md)

## 报告问题 / Report an issue

在 GitHub Issues 中描述预期结果、实际结果，以及能触发问题的最短步骤。对于远景问题，请注明 Vintage Story 和 TerraVista 版本、单人或多人、原版视距、远景半径、预加载距离和服务端协作状态。若只在首次加载、返回旧区域或高空俯视时出现，也请注明。性能报告可附 GPU、分辨率及 `.terravista` 的输出。

In a GitHub issue, describe what you expected, what happened and how to reproduce it. For terrain issues, include the game and mod versions, singleplayer or multiplayer, vanilla view distance, LOD radius, preload distance and server assistance setting. Mention whether the cache was empty or warm and whether camera direction or altitude mattered. For performance reports, include the GPU, resolution and output of `.terravista`.

## 构建与回归 / Build and test

使用 .NET 10 SDK 或更新版本，设置 `VINTAGE_STORY` 指向已安装的 Vintage Story 1.22.7，并从仓库根目录运行。Release ZIP 位于 `artifacts/terravista_1.3.0.zip`。

Use the .NET 10 SDK or later and point `VINTAGE_STORY` at a Vintage Story 1.22.7 installation. Run these commands from the repository root. The Release ZIP is written to `artifacts/terravista_1.3.0.zip`.

```powershell
$env:VINTAGE_STORY = 'D:\Vintagestory'
dotnet build TerraVista.csproj -c Release
dotnet run --project tests/GeometryChecks.csproj -c Release
dotnet run --project tests/GeometryChecks.csproj -c Release -- --check-server-load artifacts/terravista_1.3.0.zip $env:VINTAGE_STORY
dotnet run --project tests/GeometryChecks.csproj -c Release -- --radius-32768
```

第一项回归检查几何、缓存和区块交接。`--check-server-load` 检查专用服能否在缺少 `OpenTK.Graphics` 时从发布包加载服务端模组系统。修改视距、边界或面积计算时，可用最后一条命令验证最大半径。渲染对比请记录相同的机位、世界和设置，并标出实际测量区域。

The first test covers geometry, caching and transitions between native chunks and LOD meshes. `--check-server-load` checks that the packaged server mod system can load without `OpenTK.Graphics`. The last command checks the maximum radius on the CPU and is useful for changes to distance selection, boundaries or coverage. For visual comparisons, use the same camera, world and settings, and identify the area you measured.

## 离线高空测试 / Offline overview test

在 Windows 的 PowerShell 7 中使用独立单人测试数据目录，将发布 ZIP 放入其中的 `Mods/`。下面的示例使用预先生成好目标区域的原版自然世界。`-World` 填写 `Saves/` 下的文件名，省略 `.vcdbs`。冻结快照必须来自同一世界，便于逐格核对。脚本会传送玩家并调整游戏模式、时间和天气。

Use PowerShell 7 on Windows with a dedicated singleplayer profile. Put the mod ZIP in its `Mods/` folder and generate the sample area in a vanilla natural world first. Pass the save filename from `Saves/` without its `.vcdbs` extension. Take a snapshot of the same save before launching. The script moves the player and changes the game mode, time and weather.

```powershell
.\tests\Run-Overview.ps1 -Profile 'D:\TerraVistaTest' -World 'TerraVistaNatural' `
    -Area 386,386,9 -CameraOffsetX 768 -Radius 16384 `
    -ReferenceSave 'D:\TerraVistaSnapshots\TerraVistaNatural.vcdbs'
```

脚本默认从相邻 MVL 项目的 Release 构建中加载 VSRun，也可通过 `-VSRun` 指定 DLL。示例测量 9×9 列，记录和图片写入测试数据目录的 `TerraVistaOverview/`。对 25,000 格方形世界做全图测试时，先生成全部 781×781 列，再省略 `-Area` 和 `-CameraOffsetX`。

The script defaults to the VSRun Release build in the adjacent MVL project. Pass `-VSRun` to select another VSRun DLL. The example measures 9×9 columns and writes logs and images under `TerraVistaOverview/` in the test profile. For a full 25,000-block square world, generate all 781×781 columns first and omit `-Area` and `-CameraOffsetX`. [Test script](tests/Run-Overview.ps1) · [MVL](https://github.com/scgm0/MVL)

## 提交修改 / Open a pull request

围绕一个改动提交 PR，说明对玩家的影响和实际完成的验证。构建包放在本机的 `artifacts/`，发布时可作为 GitHub Release 附件上传。需要展示问题时，可将截图附在 Issue 或 PR 中。`docs/`、测试图片和运行输出保留在本机。引入第三方代码或素材时，请注明来源、版本和许可证，并保留上游署名。

Keep a pull request focused and describe the player-visible change and the checks you ran. Local packages belong in `artifacts/` and can be attached to a GitHub Release. Attach screenshots to an issue or PR when they help explain a change. Keep `docs/`, test images and run output local. If you introduce third-party code or assets, identify their source, version and license and retain the upstream notices. [Project license](LICENSE) · [Third-party notices](THIRD_PARTY_NOTICES.md)
