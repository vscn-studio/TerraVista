# TerraVista changes / 更新日志

## 1.0.0-rc.1 · 2026-12-10 · 几何与近景交接优化 / Geometry and native handoff

### 中文

- 几何暂存数组只统计并上传本次实际生成的记录，复用缓冲区的未初始化尾部不再占用 GPU 预算。重复模型几何回归通过，原始顶点、UV、光照和归属数据保持一致。
- 远景遮挡深度归约将 8 层降为 3 次 GPU 调度。RTX 4070 Laptop、1080p 的阶段计时中位数从 35.2 微秒降至 21.3 微秒。9 种画面尺寸的每一级深度结果均与 CPU 参考一致。
- 已采集的完整地形剖面只有在材质、空隙和上下轮廓通过逐列验证，且投影误差不超过 1 像素时才允许降采样。动态模型和近原版视距地形保留细节，接近或放大视角时重新细化。
- 原版区块只有在当前 LOD 下所有启用的可见材质通道均已绘制后才接管对应远景列。关闭的 Meta 通道不再阻挡接管。低显存压力扫描中，推近候选从 1,724/29,529 降至 4/28,493。扫描只覆盖三条横线，不代表全屏重叠错误率。
- **验证。** Vintage Story 1.23.0-pre.3 完整几何回归和专用服务器 ModSystem 发现检查通过。常规 512 MiB 隔离飞行加载 117 个新列，6,390 个深度样本没有缺失。GPU 几何预留峰值达到 512 MiB，6,204 次预留中有 112 次未即时取得空间，但该路线没有出现深度缺口。
- **性能。** 同一路线先后单次运行中，前进、普通后退、缩放后退、广角后退和返回阶段分别为 91.5/53.7/61.0/74.6/83.8 FPS 与 88.7/54.9/59.6/73.7/81.0 FPS。两次样本不足以证明帧率变化。后退和缩放阶段未稳定达到 60 FPS。
- **压力边界。** 测试专用的 64 MiB 上限路线仍未通过。6,600 个样本中有 1,289 个缺失，GPU 几何预留失败 10,430 次。低预算饱和下的完整覆盖仍需处理。

### English

- GPU geometry staging now counts and uploads only records written by the current mesh. Unused tails in pooled buffers no longer consume GPU budget. Repeated-model regression preserves all source positions, UVs, lighting and ownership data.
- Horizon occlusion depth reduction now uses 3 GPU dispatches instead of 8 for an 8-level pyramid. On an RTX 4070 Laptop at 1080p, median stage time fell from 35.2 to 21.3 microseconds. Every level matched the CPU reference across 9 viewport sizes.
- Complete captured terrain profiles can downsample only after per-column checks preserve material intervals, openings and silhouette within a one-pixel projection error. Dynamic models and terrain near native range retain detail. Approaching or zooming in requests finer geometry again.
- Native chunks take over a distant column only after every enabled, visible material pass for the active LOD has drawn. Disabled Meta pools no longer block handoff. In the low-memory scan, candidate depth overwrites fell from 1,724/29,529 to 4/28,493. The scan samples three horizontal lines and does not estimate full-screen overlap errors.
- **Validation.** Full geometry regression and dedicated-server ModSystem discovery pass against Vintage Story 1.23.0-pre.3. A normal 512 MiB isolated flight streamed 117 new columns with no missing depths across 6,390 samples. GPU geometry reservation peaked at 512 MiB. 112 of 6,204 requests could not reserve space immediately, while the route retained complete sampled coverage.
- **Performance.** Single runs on the same route measured 91.5/53.7/61.0/74.6/83.8 FPS before and 88.7/54.9/59.6/73.7/81.0 FPS after, for outbound, normal retreat, zoomed retreat, wide-FOV retreat and return. One run each is insufficient to establish an FPS change. Retreat and zoomed retreat did not sustain 60 FPS.
- **Pressure limit.** The test-only 64 MiB geometry-budget route still fails. It had 1,289 missing samples out of 6,600 and 10,430 GPU reservation failures. Complete coverage under this constrained budget remains unresolved.

## 1.0.0-rc.1 · 2026-12-10 · 远景流送与低显存预算 / Horizon streaming and low-memory budgets

### 中文

- 修复低显存预算下细化网格被持续降级的问题。网格替换预留空间改为 GPU 几何预算的八分之一，最高 80 MiB，避免 64 MiB 回退预算仍试图保留 80 MiB 而拒绝所有增长中的非轻量网格。
- 视角改变时保留仍在当前请求范围内的待发地形列，按新视角重新排序，并更新详细、缺口、普通和前方队列。越出请求范围的列才会撤销并等待后续重试，已发出的请求继续完成。
- **验证。** Vintage Story 1.23.0-pre.3 完整几何回归和专用服务器 ModSystem 发现检查通过。隔离客户端沿缓存边缘向东飞行 120 秒，124 个新采集地形列进入流送，6,275 个深度样本没有缺失候选或重复缺失，最长无移动区间为 0.05 秒。GPU 几何预留峰值为 414.1/512 MiB，预留失败为 0。
- **性能。** 该飞行的普通前进平均 91.5 FPS，后退 53.7 FPS、P99 71.65 ms，缩放后退 61.0 FPS，广角后退 74.6 FPS，返回平均 83.8 FPS。后退跑图阶段没有稳定达到 60 FPS，尚无同路线修改前后对比，因此不宣称帧率提升。

### English

- Fixed detail meshes being repeatedly reduced under low geometry budgets. Replacement headroom now scales to one eighth of the GPU geometry budget, capped at 80 MiB. This prevents the 64 MiB fallback budget from reserving 80 MiB and rejecting every growing non-lightweight mesh.
- View changes retain queued terrain columns that remain in request range, reprioritize them for the new view, and reclassify detail, gap, ground and ahead work. Only out-of-range queued work is canceled for retry. Requests already sent remain in flight.
- **Validation.** The full geometry regression suite and dedicated-server ModSystem discovery pass against Vintage Story 1.23.0-pre.3. A 120-second isolated flight east from the cache edge admitted 124 newly captured terrain columns. Across 6,275 depth samples there were no missing or repeated-missing candidates. The longest interval without movement was 0.05 seconds. Peak reserved GPU geometry was 414.1/512 MiB with zero reservation failures.
- **Performance.** The flight averaged 91.5 FPS outbound, 53.7 FPS while retreating (71.65 ms P99), 61.0 FPS during zoomed retreat, 74.6 FPS at wide FOV, and 83.8 FPS on return. Retreating did not sustain 60 FPS. No same-route before/after comparison is available, so this does not establish an FPS gain.

## 1.0.0-rc.1 · 2026-12-10 · 远景轮廓与原版天气 / Horizon silhouettes and native weather

### 中文

- 树叶和植物按屏幕占用从原始透明纹理过渡到分区覆盖率，再降到每种材质的平均颜色和覆盖率。草皮顶面与侧面各自保留颜色及覆盖率。模型沿用采集到的几何轮廓。移除远景半径最外圈的随机像素剔除，纹理缓存等整组 mip 可用后再发布。
- 修复远景投影重复应用光源视图矩阵。原版远级联现在按阴影质量、贴图分辨率和地形范围扩展。细地形就绪后，重叠的粗地形让出投影。原版视距 128 格的固定机位中，低档和高档分别在 327 和 613 格处测到远景投影；实际可见距离随场景变化。
- **V → 地形** 的云层/天气选项默认开启。简单云和体积云现在扩展原版天气网格，新增范围沿坐标轴最多延伸至半径 1,600 格。缺少区域天气数据时沿用附近已知天气，雨雪粒子使用原版局部范围。
- **Ctrl+V** 优先打开左下角性能 HUD。打开时保持鼠标锁定和移动控制，单按 **V** 仍打开设置。GPU 计时仅在 HUD 打开时每八帧采样；显存统计按实际几何记录字节数计算。
- 按模型、地形矩形和阴影投射分别编译绘制阶段。视口或 FOV 改变时，后台按新视角重排缓存细化任务，保留首轮地形覆盖和每帧上传预算。

**验证。** 使用 Vintage Story 1.23.0-pre.3 隔离客户端。43 张原版树叶贴图每张测试 4,096 个位置，每像素覆盖整张贴图时，透明判定的相邻翻转由 1,184 次降至 0 次。原版视距 32 的俯视测试中，扩展开关按关、开、关切换，原云图边界外的扫描线像素在简单云模式为 0、167、0，在体积云模式为 0、103、0。Ctrl+V 的鼠标锁定、W 移动和 HUD 视口边界验证通过。

**性能。** RTX 4070 Laptop、1080p、原版视距 128、远景半径 16,384 格，同一缓存存档的两次最终晴空飞行中，普通飞行平均 157.7 和 219.5 FPS，宽 FOV 平均 70.1 和 101.7 FPS。修改前同路线分别为 226.1 和 64.4 FPS。最终包三次飞行的新增缓存目标全部就绪，最长分别为 1.30 和 3.54 秒（晴空）以及 2.72 秒（体积云）。后两次超过 2 秒目标。一次缩放飞行出现与 .NET 全代压缩回收同时发生的 1,541 ms 长帧。45 秒新世界步行平均 215.8 FPS，P99 为 8.27 ms，最慢 61.21 ms；12 次自动跳跃，全程未落水，140 个合格近处表面均有深度。逐帧稳定 60 FPS 仍未达成。

### English

- Foliage transitions from authored cutouts to regional coverage and then to each material’s mean color and coverage as it shrinks on screen. Grass tops and sides retain separate colors and coverage. Captured model outlines stay intact. Removed the stippled outer radius and fixed publication of partially built texture mip chains.
- Fixed a duplicated light-view transform. The native far shadow cascade now scales with shadow quality, map resolution and terrain reach. Coarse tiles yield to the finer surface when casting shadows. With native distance 128, the fixed-camera test detected LOD shadows at 327 blocks on low quality and 613 on high. Reach depends on the scene.
- The default-on **V → Terrain** cloud/weather option now extends the native weather grid for simple and volumetric clouds, up to a 1,600-block radius along each axis. Missing weather regions use a nearby known weather pattern. Rain and snow particles keep their native local range.
- **Ctrl+V** opens a lower-left performance HUD while mouse look and movement remain active. **V** opens settings. GPU timings are sampled every eighth frame while the HUD is visible. Geometry memory figures count allocated geometry records in bytes.
- Specialized the model, terrain and shadow drawing paths. Changes in FOV or viewport reorder queued refinement work while preserving initial coverage priority and the frame upload budget.

**Validation.** Tested in an isolated Vintage Story 1.23.0-pre.3 client. Across 43 native leaf textures with 4,096 positions each, neighbouring opacity decisions changed 1,184 times before filtering and zero times when one screen pixel covered a whole texture after filtering. At native distance 32, cycling the cloud extension off, on and off produced 0, 167 and 0 scanline pixels beyond the original grid for simple clouds, and 0, 103 and 0 for volumetric clouds. HUD bounds, mouse capture and forward movement passed in-game checks.

**Performance.** On an RTX 4070 Laptop at 1080p, native distance 128 and LOD radius 16,384, two clear-sky flights with the final build averaged 157.7 and 219.5 FPS in normal flight, and 70.1 and 101.7 FPS at wide FOV. The baseline on the same cached save averaged 226.1 and 64.4 FPS respectively. All newly visible cache targets became ready within 1.30 and 3.54 seconds in clear skies and 2.72 seconds with volumetric clouds. Two runs exceeded the 2-second target. A 1,541 ms zoomed-flight frame coincided with a blocking compacting generation-2 GC. A 45-second fresh-world walk averaged 215.8 FPS with an 8.27 ms P99 and a 61.21 ms worst frame. All 12 automatic jumps took off, the player stayed dry and all 140 eligible nearby surface samples had depth. Sustained 60 FPS on every frame remains an open target.

## 1.0.0-rc.1 · 2026-12-10 · 1.23 UI compatibility, cloud reach and GPU timings

### 中文

- 修复 1.23-pre.3 打开服务端预生成设置时的 `MissingMethodException`。此前构建环境误引用 1.22.7 API，`SetValue(string, bool)` 的返回类型与 1.23 API 不同。项目现在会拒绝错误 API 版本，并以 1.23-pre.3 API 重建。
- 调试信息改为 `Ctrl+V` 切换，在左下角按视口比例显示。覆盖层不接收键盘或鼠标事件，不再依赖 `Ctrl+F3` 状态反射。
- V 键地形设置页新增默认开启的原版远景云层/天气效果选项。它将当前天气下的原版云层和远景水面雨滴效果延伸至 TerraVista 地形范围。雨雪粒子仍由游戏按原版距离渲染。
- Ctrl+V 调试信息新增非阻塞 OpenGL 时间戳查询，分别显示不透明、透明和阴影阶段最近完成的 GPU 耗时；设备不支持时会标明不可用。查询结果只在 GPU 完成后读取。

验证：Vintage Story 1.23.0-pre.3 Release 构建零警告/错误，完整 `GeometryChecks` 与专服 ModSystem 类型发现通过。使用 1.22.7 API 的构建会按版本检查失败。OverviewProbe Release 构建通过，其非增量编译曾报告 3 个既有 `Caller.Caller()` 弃用警告。RTX 4070 Laptop / i7-12800HX、1920×1080、原版视距128的30秒隔离单人飞行中，宽 FOV opaque GPU 时间均值/P95 为 **7.78/9.98 ms**。尝试让颜色阶段复用深度预通过滤命令后变为 **9.58/12.86 ms**，该优化已撤回；两轮完整帧平均分别为 **98.8/90.2 FPS**，第二轮还有 **1.475 秒 GC 长帧**。两次路线均因 `sampled_targets=0` 未通过细化断言，因此这些计时仅用于探索，不能证明 LOD 回归通过或稳定60 FPS已达成。

### English

- Fix the `MissingMethodException` when opening server pregeneration settings on 1.23-pre.3. The build environment had referenced the 1.22.7 API, whose `SetValue(string, bool)` return type differs from 1.23. The project now rejects the wrong API version and builds against 1.23-pre.3.
- Toggle diagnostics with `Ctrl+V`. The overlay uses proportional lower-left viewport bounds and receives no keyboard or mouse input. It no longer reflects the `Ctrl+F3` state.
- Add a default-on native distant-cloud/weather option to the V-key terrain settings page. It extends native clouds and rain-on-water effects over TerraVista terrain using current weather state. Rain and snow particles remain at the game's normal rendering distance.
- Add nonblocking OpenGL timestamp queries to Ctrl+V diagnostics for the latest completed opaque, transparent and shadow GPU timings. Unsupported devices report the feature as unavailable. Results are read only after the GPU completes them.

Validation: the Vintage Story 1.23.0-pre.3 Release build has zero warnings/errors. All `GeometryChecks` and dedicated-server ModSystem discovery pass. A build using the 1.22.7 API is rejected by the version check. OverviewProbe also builds, and its non-incremental compile reported three pre-existing `Caller.Caller()` deprecation warnings. A 30-second isolated single-player flight on an RTX 4070 Laptop / i7-12800HX at 1920×1080 and native distance 128 measured **7.78/9.98 ms** mean/P95 opaque GPU time in the wide-FOV phase. An experiment reusing depth-prepass cull commands in the color pass increased that to **9.58/12.86 ms** and was reverted. Whole-phase average frame rates were **98.8/90.2 FPS**, and the second run included a **1.475-second GC stall**. Both route runs failed the refinement assertion with `sampled_targets=0`, so these readings are exploratory. They do not establish a passing LOD regression or stable 60 FPS.

## 1.0.0-rc.1 · 2026-12-09 · Native rendering pipeline revision

### 中文

- 移除 TAAU、历史帧缓冲及 V 键开关，避免其时间重建带来的叶片/阴影闪烁。
- 远景改用 Vintage Story 1.23-pre.3 原版 `applyLight`、雾、阴影贴图、水下效果和 SSAO 几何缓冲接口；删除额外天空截图混合、远距地形阴影估算和植被自制 AO。远景投影阴影仍受原版阴影级联范围限制。
- 将采集到的天光写入普通地形面的顶点属性。未采集到天光时使用世界配置的开放天空亮度。
- 雕刻/微方块按世界坐标读取原版动态网格和 UV，不使用占位立方体；雕刻实例仍是客户端会话缓存，现有 SQLite/服务器调查数据不包含每个实例网格。
- 在同存档、同机位、1920×1080、9:00、原版视距512与 TerraVista/原版视距32下比较 577,771 个共同地表像素。最终截图平均亮度比为 **1.081**，仍比原版参考高约 **8.1%**；这次改动没有消除亮度差异。比较使用相同原版光照/雾/阴影接口，不添加自定义曝光补偿。

验证：完整几何回归、主模组与 OverviewProbe Release 构建、无 OpenTK.Graphics 的专用服务器类型发现通过。最终包 SHA256：`C91AB7661868FCA3C2EE7FAB93C384333AF1D263B24AFB9E3C94D24AC345F804`。本次固定机位画面对比不测帧率，稳定 60 FPS 及级联阴影外的真实投影阴影仍未验证。

### English

- Remove TAAU, temporal history buffers and the V-key toggle to eliminate flicker introduced by temporal reconstruction.
- Use Vintage Story 1.23-pre.3 native `applyLight`, fog, shadow-map, underwater and SSAO G-buffer interfaces for distant terrain. Remove the extra sky-framebuffer blend, estimated far-terrain shadows and custom foliage AO. Projected shadows remain limited by the native shadow cascades.
- Carry captured skylight on ordinary terrain faces, falling back to the world's configured open-sky level when samples are unavailable.
- Resolve chiseled/microblock shapes and atlas UVs from native dynamic meshes keyed by world position instead of placeholder cubes. Per-instance meshes remain session-cached because the existing SQLite/server survey format stores no instance mesh.
- Compare 577,771 common surface pixels from the same save and camera at 1920×1080, 09:00, native view distance 512 versus TerraVista with native distance 32. Final screenshot mean-luminance ratio is **1.081**, about **8.1% brighter** than the native reference. This revision did not remove the brightness difference. The comparison uses the same native lighting/fog/shadow interfaces and adds no exposure compensation.

Validation: full geometry regressions, main-mod and OverviewProbe Release builds, and dedicated-server type discovery without OpenTK.Graphics pass. Final package SHA256: `C91AB7661868FCA3C2EE7FAB93C384333AF1D263B24AFB9E3C94D24AC345F804`. The fixed-camera image comparison is not an FPS test. Stable 60 FPS and real projected shadows beyond native cascades remain unverified.

## 1.0.0-rc.1 · 2026-12-09 · Temporal foliage, lighting and capture slices

### 中文

- 修正原版模型远景的天空光归一化，按实际光照曲线最大值保留顶点遮蔽，再应用当前室外亮度和环境光，避免模型绕过地形的亮度处理。真实客户端截图确认昼夜变暗生效；原版阴影级联范围外仍使用简化地形遮蔽，不等同于全距离原版投影阴影。
- TAAU 低分辨率颜色通道保留镂空边缘；后备采样增加深度限制，减少树叶借用背景颜色。静止镂空表面继续积累历史，移动时降低历史权重，并给历史裁剪保留小范围余量，减少闪烁。私有响应标记与原版树叶标记分离，最终还原原版 SSAO 标记。
- 两张 TAAU 历史纹理由 RGBA32F 改为 RGBA16F，以倒数深度维持重投影校验精度。1080p 下这两张缓冲的存储从 **63.3 降至 31.6 MiB**；不是整体显存或 TAAU 耗时减半。
- 间接绘制选择未变化时复用分组和 GPU 元数据；变化时减少分簇遍历，保留分页、材质通道和绘制顺序。新增选择复用与上传字节统计。
- 远景缓存编码直接写入最终字节数组，移除中间副本，保持 v4 字节格式兼容。相同 24,776 字节样例的编码分配从 **90,376 降至 24,904 B/op（约 72.4%）**；仅为编码微基准，不代表整体帧率提升。
- 客户端体素快照的统一值检查、调色板构建和位流打包改为可恢复步骤，每步最多处理 1,024 个体素，步骤之间释放世界查询锁并退让。补读区块也采用此流程，取消时归还临时缓冲；保留逐方块精度，不将真实轮廓扩成大立方体。
- 增加半精度深度、编码兼容、选择复用和分片打包回归；测试探针增加固定镜头闪烁分类、计时后的昼夜/阴影截图，以及长方法的帧号和时间。飞行初始化等待真实物理状态稳定，并将测试工具的同步缓存目标查询移至计时前，避免误报首帧加载墙。

验证：完整几何回归、Release 零警告/错误、无 OpenTK.Graphics 的专服类型发现、真实 OpenGL 4.3 上的远景各通道及 TAAU 着色器编译通过。未导入 Voxy 代码或依赖。最终包 SHA256：`55EF6F6A2836BEDEF3BC27131592E0965BC812DD70429819FC364A3F1A24638F`。

固定镜头对比中，树叶响应区域的平均帧间颜色变化为 **2.2746→0.8122**，变化超过 8 的像素比例为 **7.316%→2.675%**（指标为 0–255 色调映射后最大通道差）。暗色不透明区域的代理指标为 **4.7234→3.0622**，它不是精确阴影标签。前后分别 1,653 / 1,425 帧对、约 8,335 / 8,302 个树叶像素/帧；镜头固定但遮罩并非完全相同，不能证明所有移动或风动场景已消除闪烁，也不用于整体 FPS 对比。

新世界行走 60 秒、原版视距 32、双级阴影、1080p、TAAU：约 **177 格**、15 次自动跳跃全部起跳、涉水 0；平均 **105.9 FPS**、P99 **15.364 ms**，37 帧超预算，最慢 **413.212 ms**。该长帧包含约 **401.766 ms Capture** 和 **5.266 ms GC**，内部步骤计时尚不能定位主要间隙。849 次附近面比较保留 **1 个初始缺面候选**，下一帧整体深度恢复，其余 848 次无候选，重复候选为 0；不能宣布所有缺面已解决。最大已记录打包步骤为 2.658 ms，慢日志有阈值，不能视为所有步骤的严格上界。系统内存负载约 15.9–16.2 GB，超过运行时高压阈值 15.2 GB。

修正探针初始化后的最终 90 秒飞行约 **1,488 格**，3,257 个已显示缓存列未记录远离覆盖丢失。普通/放大停留/放大飞行/宽 FOV 平均 **245.2 / 176.4 / 130.3 / 228.8 FPS**，P99 分别 **9.117 / 11.897 / 14.772 / 8.519 ms**；仍有 45 帧超预算，最慢 **1298.437 ms**，其中 **1292.402 ms 为 GC 暂停**。另一次 **442.520 ms** 帧包含 **435.589 ms GPU 空间预留调用**，GC 仅 4.781 ms，仍待进一步定位驱动/分配等待。最大已记录体素打包步骤 2.575 ms。移动停滞指标仍有 0.927 秒，包含长帧影响，不能据此宣布原版加载墙消失。宽 FOV 新进入的 152 个已有缓存目标全部就绪；放大目标起初已是最高精度，本轮不能证明粗到细切换延迟。

实测平台为 Vintage Story 1.23.0-pre.3 / .NET 10.0.15、RTX 4070 Laptop / i7-12800HX / 16 GB。最终路线证据目录为 `D:\TerraVistaPerfValidation\Flight-20261209-124819-315dea87` 和 `Walk-20261209-122043-1169312c`。有限路线不能代表 GTX 1650 或整张 25,000² 地图；当前光照截图不足以确认投影阴影、黑雪和全部水面接缝。**全程稳定 60 FPS 仍未达标。**

### English

- Normalize distant native-model skylight against the actual lighting-curve maximum, preserve vertex occlusion, and apply current outdoor and ambient lighting. Client screenshots confirm day/night dimming. Beyond native shadow cascades, terrain visibility remains an approximation rather than full-distance native cast shadows.
- Preserve cutout holes in the low-resolution TAAU colour pass and constrain fallback samples by depth to reduce background colour bleeding through leaves. Accumulate static cutout history, reduce its weight during motion, and allow a small history-clipping margin. Keep the private reactive flag separate from the native leaf/SSAO marker.
- Store both temporal history textures as RGBA16F instead of RGBA32F, using reciprocal depth to retain reprojection validation. Their combined 1080p storage falls from **63.3 to 31.6 MiB**; this does not halve overall VRAM or TAAU time.
- Reuse unchanged indirect-draw selection groups and GPU metadata. Reduce cluster traversals on actual changes while preserving page, material-pass and draw ordering; expose reuse/upload-byte counters.
- Encode distant-cache records directly into the final byte array without intermediate copies, retaining byte-for-byte v4 compatibility. An identical 24,776-byte sample drops from **90,376 to 24,904 allocated B/op (72.4%)**. This encoding microbenchmark is not an overall FPS gain.
- Slice client snapshot uniform scans, palette construction and bit packing into resumable steps processing at most 1,024 voxels each. Yield and release the world lookup lease between steps, including deeper reads; return scratch buffers on cancellation. Preserve one-block fidelity and actual contours.
- Add reciprocal-depth, encoding compatibility, selection reuse and sliced-packing checks. Probes classify stationary temporal variation, capture day/night/shadow screenshots after timing, and record frame/time for slow methods. Flight setup waits for stable physics and finishes synchronous test-target discovery before timing so it cannot create an artificial first-frame loading wall.

Validation: full geometry regressions, a Release build with zero warnings/errors, dedicated-server type discovery without OpenTK.Graphics, and horizon/TAAU shader compilation on a real OpenGL 4.3 context pass. No Voxy code or dependency was imported. Final ZIP SHA256: `55EF6F6A2836BEDEF3BC27131592E0965BC812DD70429819FC364A3F1A24638F`.

Stationary-camera A/B: reactive foliage mean frame-to-frame colour delta **2.2746→0.8122**, fraction above 8 **7.316%→2.675%**, measured as the maximum tone-mapped channel difference on a 0–255 scale. Dark-opaque proxy delta **4.7234→3.0622** is not a confirmed shadow metric. Runs contain 1,653 / 1,425 frame pairs and approximately 8,335 / 8,302 foliage pixels per frame; masks differ slightly. This does not establish flicker elimination in all moving/windy scenes and is not an overall FPS comparison.

Fresh 60-second walk, native distance 32, shadow quality 2, 1080p and TAAU: about **177 blocks**, 15 successful automatic jumps, no water entry; **105.9 FPS** average, **15.364 ms P99**, 37 over-budget frames and **413.212 ms maximum**. That frame includes about **401.766 ms Capture** and **5.266 ms GC**; internal stage timing does not yet locate the main gap. Preserve **one initial missing-face candidate** among 849 eligible comparisons; overall depth recovers next frame, the other 848 comparisons have no candidates, and repeated candidates are zero. This does not prove all holes fixed. The largest recorded packing step is 2.658 ms; thresholded logs do not establish a strict bound for every step. System memory load is about 15.9–16.2 GB, above the runtime's 15.2 GB high-pressure threshold.

Final 90-second flight after correcting probe initialization: about **1,488 blocks**, with 3,257 displayed cached columns and no recorded retreat coverage losses. Normal/zoom-hold/zoom-flight/wide FOV average **245.2 / 176.4 / 130.3 / 228.8 FPS**, P99 **9.117 / 11.897 / 14.772 / 8.519 ms**. There are still 45 over-budget frames; the **1298.437 ms** maximum contains **1292.402 ms of GC pauses**. Another **442.520 ms** frame contains a **435.589 ms GPU reservation call** and only 4.781 ms GC; driver/allocation waiting remains to be isolated. The largest recorded voxel-packing step is 2.575 ms. Movement-stall telemetry still reaches 0.927 seconds and includes long-frame effects, so native loading walls cannot be declared fixed. All 152 newly visible cached wide-FOV targets are ready; zoom targets were already at finest detail, so this run does not measure coarse-to-fine refinement latency.

Runtime: Vintage Story 1.23.0-pre.3 / .NET 10.0.15, RTX 4070 Laptop / i7-12800HX / 16 GB. Final evidence folders: `D:\TerraVistaPerfValidation\Flight-20261209-124819-315dea87` and `Walk-20261209-122043-1169312c`. Limited routes do not validate GTX 1650 or a full 25,000² world. Current lighting screenshots do not establish correct cast shadows, snow/ice darkness or every water seam. **Stable 60 FPS throughout loading remains unmet.**

## 1.0.0-rc.1 · 2026-12-09 · Preserve measured shapes while retreating

### 中文

- 修复远离时从精细数据选取单条纵向采样并扩成宽柱的问题。优先使用已有最高精度轮廓，只合并完全一致的纵向占用和共面面片；保留台阶、悬空结构、细小凸起以及树叶、冰的原版模型位置，不把已知模型扩成大方块。
- 新采集的完整地形按逐方块精度写入远景缓存。旧缓存若已有完整数据，会首次转换并保存精细远景记录，避免反复解码、转换；无需清空 `.TerraVista`。只有粗采样的旧数据无法凭空恢复原始细节。
- 本地远景网格生成与服务端协作开关分离，修复未启用服务端协作时，新采集地形离开近处细化范围就缺少远景网格的路径。补齐完整体素网格的精度标记；替换和释放同时检查版本、覆盖及实际精度，保留可用旧网格，并阻止同版本旧缓存恢复已删除的地形。
- 将单个远景网格任务限制在 256×256 范围，近处继续使用较小任务。精确轮廓缓存相同区域的合并结果；当距离变化不影响原版模型细节档位时复用现有几何，减少重复重建，跨档位的区域继续更新。
- 已显示部分地形的网格收到空白列数据时，进入首次覆盖队列，不再与画质升级一起等待节流。逐列区分完整模型与待烘焙模型，完整缓存可以补齐旧网格的缺口，未齐全的替换继续保留旧网格。
- GPU 空间暂时不足时保留一份已完成 CPU 网格并退避重试，允许其他较小网格继续上传；回收不参与显示的重复网格，并分帧恢复等待队列。正在显示的旧网格保留到替换上传完成，回收后清除后台完成标记以支持后续重新调入，不提高显存预算。
- 矩形材质映射表使用有容量上限的线程工作缓冲，支持嵌套构建并清理旧属性。相同几何的分配微基准从 8,351,872 降至 94,848 字节（约 98.9%）；这不是整体内存或帧率提升比例，不修改全局 GC 设置。
- 客户端采集改为非阻塞获取原版全局区块索引、方块、光照及压缩锁；繁忙时保留请求并退让，解包交给最多一个后台任务。每次采集切片结束即释放索引锁，颜色读取已烘焙图集，避免颜色回调再次查询或解包区块。深层补读也使用分段私有快照；关闭世界不等待解包任务。
- 增加真实后台采集—远离 2304 格—返回回归，以及冷缓存、精细数据持久化、覆盖交接和近远形状一致性检查。飞行测试改为持续朝向刚探索的地形，使用实际 GPU 深度核对远处表面；零目标或没有足够远处样本不能通过。

验证：完整 CPU 回归、Release 零警告/错误、无 OpenTK.Graphics 的专服类型发现通过。最终包 SHA256：`F0CF17BCE4F98D8BCE031558865DC9CFF16A907529519F24E56AF76D99D58E6D`。未导入 Voxy 代码或依赖。

实测环境为 Vintage Story 1.23.0-pre.3 / .NET 10.0.15、RTX 4070 Laptop / i7-12800HX / 16 GB、1080p、双级阴影、TAAU。原版视距 128 的 180 秒飞行约 3,780 格，334 个新采集列，10,117 次 GPU 地形采样中缺面及 CPU 覆盖缺失均为 **0**，其中 4,934 次在 512 格以外。采集最长游戏耗时由前次诊断的 557.733 ms 降为本次 10.584 ms。普通/放大/宽 FOV/返回平均 **237.3 / 151.9 / 98.6 / 105.5 FPS**；宽 FOV 的 P95/P99 仍为 **23.536 / 35.745 ms**，两次长帧 **1474.828 / 1038.190 ms** 主要为 GC 暂停。原版加载墙指标仍有 1.480 秒，**全程稳定 60 FPS 尚未达标**。增加空间分簇的实验在真实路线中降低性能，已撤回。

同包新世界行走 60 秒、原版视距 32：约 138 格、自动跳跃成功 35 次、涉水 0；1,135 次附近面核对缺面为 **0**。平均 **92.2 FPS**，P99 **16.057 ms**；仍有 41 帧超预算，最慢 **1484.809 ms**，其中 **1474.218 ms** 为 GC 暂停。以上是有限路线、单台机器结果，不代表整张地图、GTX 1650 或所有水面及第三方模型。既有远端 survey 删除/撤回语义限制尚未修复；本地更新回归不能证明远端删除正确。

### English

- Stop expanding a single selected vertical ray into a wide pillar when exact terrain is already available. Prefer the finest cached contours and merge only identical occupied profiles and coplanar faces. Preserve terraces, overhangs, small outcrops and original tree/ice model positions.
- Persist complete new observations at one-block spacing. Promote older complete surface data to reusable exact survey rows on first access, avoiding repeated decoding and conversion. Existing `.TerraVista` caches remain usable; coarse-only data cannot reconstruct discarded detail.
- Separate local distant-mesh production from server assistance. Locally captured terrain now has a distant rendering path even without server assistance. Mark complete voxel meshes with their measured fidelity; replacement and retirement compare revision, coverage and fidelity, retain usable geometry, and prevent same-revision stale caches from resurrecting withdrawn terrain.
- Bound distant mesh jobs to 256×256 patches, retaining smaller nearby jobs. Cache equal-profile groups and reuse exact geometry when camera distance does not change model detail; patches crossing detail thresholds still update.
- Promote newly filled columns in partially displayed tiles to the first-coverage queue instead of throttling them as quality upgrades. Per-column model completion admits complete cached replacements while retaining existing geometry when replacement models are still pending.
- Retain one completed CPU mesh across temporary GPU allocation failure, retry with backoff and allow smaller uploads to continue. Reclaim duplicate meshes that own no visible coverage and resume waiting requests across frames. Keep visible fallback geometry until replacements finish uploading and invalidate worker completion markers after eviction so later views can restore it, without increasing the GPU budget.
- Reuse bounded per-thread rectangle material tables with nested-builder isolation and stale-attribute checks. An identical-geometry allocation microbenchmark drops from 8,351,872 to 94,848 bytes (98.9%); this is not an overall memory or FPS improvement percentage. Global GC settings are unchanged.
- Acquire native world-index, block, light and compression locks without waiting on the client thread. Busy observations retain their retry; at most one background task performs native unpacking. Release the world-index lease after every capture slice and read baked atlas colours rather than callbacks that can look up or unpack live chunks. Deeper reads use sliced private snapshots too, and world shutdown does not join the unpack worker.
- Add actual background ingestion, 2,304-block retreat/return, cold-cache persistence, ownership handoff and shape invariance checks. The flight probe faces newly explored terrain and checks GPU depth; empty or insufficient distant samples cannot pass.

Validation: full CPU regressions, a Release build with zero warnings/errors, and dedicated-server type discovery without OpenTK.Graphics pass. Final ZIP SHA256: `F0CF17BCE4F98D8BCE031558865DC9CFF16A907529519F24E56AF76D99D58E6D`. No Voxy code or dependency was imported.

Runtime: Vintage Story 1.23.0-pre.3 / .NET 10.0.15, RTX 4070 Laptop / i7-12800HX / 16 GB, 1080p, shadow quality 2 and TAAU. A 180-second collision-enabled flight at native distance 128 covered about 3,780 blocks and 334 new observations. All **10,117 GPU ground samples** had zero missing pixels or CPU ownership gaps, including 4,934 samples beyond 512 blocks. The longest gameplay capture sample fell from 557.733 ms in the preceding diagnostic run to 10.584 ms. Normal/zoom/wide/return phases averaged **237.3 / 151.9 / 98.6 / 105.5 FPS**, but wide FOV p95/p99 remain **23.536 / 35.745 ms**. Two **1474.828 / 1038.190 ms** frames were dominated by GC pauses. Native loading-wall telemetry still totals 1.480 seconds; **stable 60 FPS throughout loading remains unmet**. Extra spatial clustering regressed the real route and was reverted.

A fresh 60-second walk with the same package at native distance 32 covered about 138 blocks, completed 35 automatic jumps and never entered water. All **1,135 nearby face comparisons** had zero missing candidates. Average **92.2 FPS**, **16.057 ms P99**; 41 frames exceeded the budget, with a **1484.809 ms** maximum including **1474.218 ms GC pause**. These finite, single-machine routes do not validate a full map, GTX 1650, all liquids or third-party models. Existing remote-survey deletion/withdrawal limitations remain; local update checks do not establish remote deletion correctness.

## 1.0.0-rc.1 · 2026-12-09 · Measured boundaries and bounded streaming

### 中文

- 修复精细体素边缘遇到未知相邻列时被错误删面的行为：保留已测量方块的真实侧面，相邻实体到达后再剔除内部面；粗采样仍不向未知区域生成深柱侧墙。
- 尚未完成模型烘焙、没有可绘制面的列不再抢占旧网格。区分“暂时无可用网格”和“明确撤销地形”，避免新版本或父级网格尚未准备好就抹掉已有覆盖；保留真正删除及新数据恢复的处理，不改变磁盘缓存格式。
- 服务端等待补生成的请求不再占用已有存档读取槽位；增加有上限、带票据的等待队列。多个等待项同时就绪时仍遵守采集并发上限，过期或离线请求正常清理。
- 检查原版尚未移交生成线程的请求及快速加载队列，采用非阻塞读取，让额外远景生成等待原版任务；不调用阻塞式优先区域生成，也不绕过原版未加载区块的移动限制。
- 客户端分段复制区块，快照压缩移出原版读锁；即使采集队列已满或快照在等待后台接收，地形变化仍会使快照失效并保留重试。空气连通分析复用受限工作缓冲，最终缓存数组保持独立。
- 模型属性上传缓冲改为按相近容量复用，避免长度微小变化不断分配大数组；维持 32 MiB 暂存池上限。新增带污染填充区的混合模型/矩形解码回归，检查缓冲复用和 GPU 页搬移后所有顶点、材质及相对地址正确，不改变真实形状。
- 行走测试增加附近不透明地形深度检查；飞行加载墙测试改为保留碰撞的创造飞行，记录当前/前方区块就绪状态，并跟踪两种缓存表的远离覆盖。此前旁观飞行数据不能证明普通飞行加载墙已解决。新建世界测试支持明确生成种子，并记录真实运行时；测试启动器必须与游戏的 .NET 主版本一致。

验证：完整几何回归、混合属性地址/复用、队列饱和及原版队列适配检查通过；Release 构建零警告/错误，无 OpenTK 的专用服务器类型发现通过。未导入 Voxy 代码或依赖。

最终飞行实测使用 **.NET 10.0.15**、Vintage Story 1.23.0-pre.3、RTX 4070 Laptop / i7-12800HX / 16 GB、1080p、视距 128、双级阴影、TAAU，保留碰撞飞行 120 秒、约 **1846 格**；700 个已显示缓存列未记录到远离覆盖丢失。路线仍出现 94 次当前或前方区块未就绪采样，不能据此宣布所有原版加载墙已解决。普通/放大停留/放大飞行/宽视角平均 **155.0 / 241.8 / 162.7 / 189.2 FPS**，63 帧超过 16.67 ms；最慢 **1603.758 ms**，其中 **1596.108 ms** 为 GC 暂停。属性池调整前的同运行时单轮对照最慢为 1547.242 ms，平均帧率相近，**没有证据表明整体性能明显提升，全程稳定 60 FPS 仍未达标**。

最终同包新世界行走 60 秒（视距 32、相同运行时与画质）：约 134 格，自动跳跃成功 35 次、涉水 0；875 次可核对的近处面采样，缺面候选及重复候选均为 0，天空线反转候选为 0。平均 **92.9 FPS**、P99 **15.732 ms**，最慢 **71.944 ms**，36 帧超过预算。生成种子为 1375158430；出生点和路线仍可随新世界变化，因此不将不同新世界的 FPS 差异作为优化比例。

这些测试使用有限缓存路线，未验证整张 25,000² 地图或 GTX 1650 表现。附近深度检查仅覆盖已加载的不透明 Cube/TopSoil 面，排除透明和自定义模型；单次路线无缺面候选不等于所有缺面问题都已解决。此前使用 .NET 11 测试启动器的结果另行保留，不与本节 .NET 10 数据直接作性能比较。

### English

- Keep measured voxel boundary faces while adjacent columns are unknown, then cull internal faces when actual opaque neighbours arrive. Coarse sampled profiles still avoid inventing deep boundary curtains.
- Prevent unresolved model-only columns from claiming drawable coverage. Distinguish pending meshes from explicit terrain withdrawals so newer or parent meshes cannot erase usable fallback geometry before they are ready. Preserve real deletions and subsequent updates without changing the cache format.
- Separate deferred generation from saved-terrain read slots. Bound and ticket the deferred queue, respect capture concurrency when several waiting columns become ready together, and expire stale/offline requests.
- Inspect native pending and fast-load queues without waiting on their lock. Optional LOD generation yields to native work; it does not invoke blocking priority-area generation or bypass movement restrictions at unloaded chunks.
- Slice client block copies and pack private snapshots outside native block locks. Preserve invalidation and a retry even when the capture queue is full or publication is backpressured. Reuse bounded air-connectivity scratch storage while keeping cached results independent.
- Bucket model attribute staging capacities so small length changes can reuse arrays within the existing 32 MiB pool. Mixed model/rectangle checks poison recycled padding and verify every vertex, material and relative address after reuse and GPU-page relocation; real geometry is unchanged.
- Add nearby opaque-terrain depth checks and collision-enabled creative flight with native chunk readiness telemetry. Track both surface and survey-column cache coverage while retreating. Earlier spectator flights do not validate normal-flight loading walls. Fresh walks accept an explicit generation seed, log the runtime, and require the runner to match the game's .NET major version.

Validation: the full geometry suite, mixed attribute/address reuse, saturated capture queues and native queue adapter checks pass. Release builds without warnings/errors, and dedicated-server type discovery without OpenTK passes. No Voxy code or dependency was imported.

Final flight: **.NET 10.0.15**, Vintage Story 1.23.0-pre.3, RTX 4070 Laptop / i7-12800HX / 16 GB, 1080p, native distance 128, shadow quality 2 and TAAU. A collision-enabled 120-second route covered about **1,846 blocks** and tracked 700 displayed cached columns without recorded retreat coverage loss. There were still 94 samples with current/forward native chunks unavailable; this does not establish that all loading walls are fixed. Normal/zoom-hold/zoom-flight/wide phases averaged **155.0 / 241.8 / 162.7 / 189.2 FPS**, with 63 frames over 16.67 ms. The worst frame was **1603.758 ms**, including **1596.108 ms of GC pauses**. A same-runtime run before attribute bucketing had a 1547.242 ms maximum and similar average FPS: **no material overall performance gain is established; stable 60 FPS throughout loading remains unmet**.

Final fresh-world walk with the same package: 60 seconds at native distance 32, otherwise the same runtime and quality, about 134 blocks, 35 successful automatic jumps and no water entry. All 875 eligible nearby face comparisons had zero missing/repeated candidates; skyline reversal candidates were also zero. Average **92.9 FPS**, **15.732 ms P99**, **71.944 ms maximum**, and 36 over-budget frames. Generation seed was 1375158430; fresh-world spawn points/routes still vary, so cross-world FPS differences are not reported as speedups.

These limited-cache routes do not validate a full 25,000² world or GTX 1650 performance. Nearby depth checks cover loaded opaque Cube/TopSoil faces, excluding transparency and authored models; no candidates on one route is not proof that every missing-face bug is solved. Earlier .NET 11 runner results are retained separately and are not directly compared with these .NET 10 timings.

## 1.0.0-rc.1 · 2026-12-09 · Retreat LOD and streaming pressure

### 中文

- 修复远离时漏排粗 LOD 网格：祖先区域存在于驻留集合，不再被误认为该区域已生成可接替的网格。新增独立的概览选择集合，切换到父级时从现有缓存安排构建。
- 接替网格必须有实际可绘制的面；只有未就绪模型、没有任何面输出的列不再占据覆盖归属。释放细网格前确认父级已经上传，保留未完成交接的旧网格。
- 允许远离后的完整轻量网格替换旧精细网格，修正原先一律拒绝轻量替换、令资源难以回收的分支；继续检查覆盖完整性与数据版本。近景原版模型仍受保护。
- 服务端远景补生成改用普通区块队列。在线时等待原版生成队列空闲 750 ms，再最多追加一列；预生成共享此预算。已保存地形的读取继续进行，离线预生成保留较高并发。此策略减少竞争，不取消原版未加载区块的移动限制；连续跑图时远景补生成会主动延后。
- 32 MiB 几何暂存池满时逐项淘汰旧数组，保留热数组，并复用相近大小的几何缓冲；体素网格面缓存改为每线程复用。未复制 Voxy 代码或增加其依赖。
- 增加冷缓存靠近—远离交接、空模型覆盖、旧版本保护、生成队列压力及缓冲池淘汰回归；新增地表高速飞行模式，记录已显示缓存列远离后的覆盖状态。

验证：几何回归通过。1080p、RTX 4070 Laptop / i7-12800HX / 16 GB、1.23.0-pre.3、视距 128、双级阴影、TAAU 开启，使用同一有限缓存存档进行 60 秒地表飞行。最终路线约 **930 格**，309 个已显示缓存列未记录到远离覆盖丢失；上一版在这条短路线同样未复现丢失，因此不能据此宣称所有虚空问题已解决。更大距离的父级交接由合成冷缓存回归覆盖。

与上一提交的单轮对照：普通飞行 **247.0→243.2 FPS**（没有提升）；宽视角 **99.9→104.1 FPS**，不透明远景 GPU 平均区间 **7.42→5.96 ms**。最终仍有 **1617.481 ms** 长帧，其中记录到 **1601.284 ms GC 暂停**，未达到全程稳定 60 FPS。采样还显示，在本轮缓冲池修改前后，几何数组累计分配约 **2227→1173 MiB**；该采样不是峰值内存，运行阶段长度和就绪时序存在差异，不能作为严格同比。

最终新世界行走 60 秒（视距 32、双级阴影）：平均 **162.4 FPS**、P99 **10.613 ms**、最慢 **68.735 ms**，9 帧超出预算；自动跳跃 21 次、涉水 0、天空线反转候选 0。不同世界种子不能直接比较帧率。无 OpenTK 的专用服务器类型发现检查通过。

### English

- Schedule newly selected survey parents from cache when retreating. Resident ancestors no longer count as already built survey meshes.
- Require actual drawable faces before a survey column claims coverage, and an uploaded parent before retiring children. Preserve incomplete handoffs and reject stale replacements.
- Allow complete distant lightweight meshes to replace old detail; retain native-model protection near the player and coverage/version checks.
- Put optional server generation on the ordinary engine queue. With players online, wait for 750 ms of quiet native generation before admitting at most one column; share that allowance with preloading. Saved reads continue and offline preloading retains concurrency. This reduces competition without bypassing movement restrictions at unloaded chunks; optional generation is deferred during continuous exploration.
- Evict individual idle allocations from the bounded 32 MiB staging pool instead of flushing the whole pool; reuse nearby geometry sizes and per-thread voxel-face scratch space. No Voxy code or dependencies were imported.
- Add cold-cache retreat, drawable coverage, stale-data, generation-pressure and pool-eviction checks, plus a lower-altitude streaming-flight mode with persistent coverage tracking.

Geometry regressions pass. A 60-second flight on the same limited cached fixture covered about **930 blocks**, tracking 309 displayed cached columns with no retreat coverage losses. The previous version also passed this short route, so it does not prove every reported void is fixed; larger parent transitions have synthetic cold-cache coverage.

On a 4070 Laptop / i7-12800HX / 16 GB at 1080p, native distance 128, shadow quality 2 and TAAU: normal flight averaged **247.0→243.2 FPS** (no improvement), wide FOV **99.9→104.1 FPS**, with mean opaque horizon GPU intervals **7.42→5.96 ms**. The final run still contained a **1617.481 ms** frame with **1601.284 ms recorded GC pauses**. Stable 60 FPS throughout streaming remains unmet. Sampled cumulative geometry allocations before/after this turn's pool changes were roughly **2227→1173 MiB**, not peak memory; trace duration/readiness differences limit this comparison.

The final 60-second fresh-world walk (native32, shadows2) averaged **162.4 FPS**, with **10.613 ms P99**, **68.735 ms maximum** and 9 over-budget frames. It completed 21 jumps without entering water; no skyline reversal candidates were detected. Different seeds prevent direct FPS comparisons. Dedicated-server type discovery without OpenTK also passes.

## 1.0.0-rc.1 · 2026-12-09 · Visibility and streaming

### 中文

- 修复原版可见性双缓冲索引被固定读取的问题；按实际光学视点进行背面剔除和原版覆盖距离判断，避免低视距下错误隐藏面。
- 根据已就绪几何的范围分配远景归属图，随着远处数据到达继续扩展；保留旧网格的渐进交接。不再因为摄像机整数高度变化而重建周围所有远景概览，复用一个空闲 GPU 几何页。
- 对完整的逐方块测量数据建立空气连通缓存，仅过滤确认封闭的内部面和模型。保留洞口、竖井、透明材质后的空间、未知边界和近景交接带；跨区块连通洞穴仍保留。缓存最多 128 项 / 8 MiB，不修改磁盘地形数据，也不将真实模型替换为大方块。
- 去除随合并矩形变化的人工坡面亮度；使用原版着色器包含文件逐像素计算阴影级联权重，减少大合面因顶点插值产生的明暗边界。原版阴影覆盖范围外仍采用简化地形遮蔽，不等同于全地图原版阴影。
- 降低移动时 TAAU 历史混合权重，减少拖影；增加低视距、双缓冲切换、光学视点剔除、封闭洞室及稀疏覆盖扩展回归。

几何回归通过，封闭洞室样例 **18→6 个三角形**，开放洞穴保持可见。1.23.0-pre.3 实际客户端通过可见性双缓冲、12 个朝向测试面、GPU 深度层级和 V 键 TAAU 开关检查。未导入 Voxy 代码或依赖。

低视距 32、双级阴影、1080p、TAAU 开启的新世界行走 60 秒：自动跳跃 18 次，涉水 0，平均 253.6 FPS，P99 6.478 ms，8 帧超过 16.67 ms。最慢帧仍为 **1442.228 ms**，其中记录到 **1405.581 ms GC 暂停**；另有 347.712 ms 长帧。覆盖图上传最大记录约 4.17 ms，材质准备仍有 27.54 ms 尖峰。测试机器为 RTX 4070 Laptop / i7-12800HX / 16 GB，不能代表 GTX 1650；不同种子行走结果不能直接当成优化比例。**全程稳定 60 FPS 尚未达标。**

同一有限缓存飞行路线（约 320 个输入缓存列，非全地图）、原版视距 128、双级阴影、计时期间无截图：普通/放大停留/放大飞行平均 **234.9 / 103.7 / 145.3 FPS**，宽视角阶段仍有 **437.781 ms** 长帧。32768 格半径的 CPU 平坦水域回归验证了 3,294,288 列的完整覆盖，不代表复杂世界 GPU 帧率或全地图加载实测。

### English

- Read the engine's current visibility-buffer index instead of capturing its initial value. Use the optical eye for backface culling and native coverage distance checks.
- Size ownership storage to ready geometry and expand it as distant data arrives, preserving progressive handoff. Avoid rebuilding every nearby survey after integer camera-height changes and retain one reusable empty GPU geometry page.
- Cache exact air connectivity and omit only confirmed sealed interior faces/models. Preserve entrances, shafts, translucent paths, unknown boundaries and the native handoff band. Cross-column caves remain conservative. The cache is limited to 128 entries / 8 MiB; persisted terrain and real model silhouettes are unchanged.
- Remove rectangle-dependent artificial slope lighting. Evaluate native shadow cascade weights per pixel through the game's shader includes. Beyond native shadow range, terrain occlusion remains approximate, not full-world native shadows.
- Reduce moving TAAU history weight and add visibility-buffer, optical-eye, sealed-cave and sparse-coverage regression checks. No Voxy code or dependencies were imported.

Geometry checks pass: the sealed-cave fixture drops from **18 to 6 triangles**, while open caves remain visible. The actual 1.23.0-pre.3 client passes rotating visibility buffers, 12 facing/backfacing planes, GPU depth hierarchy and TAAU dialog checks.

A 60-second fresh-world walk at native distance 32, shadow quality 2, 1080p and TAAU completed 18 jumps without entering water: **253.6 FPS average, 6.478 ms P99**, but 8 frames exceeded 16.67 ms. The worst frame was **1442.228 ms**, including **1405.581 ms of recorded GC pauses**; another frame took 347.712 ms. Coverage upload peaked at about 4.17 ms and material preparation still reached 27.54 ms. These RTX 4070 Laptop / i7-12800HX / 16 GB results do not establish GTX 1650 performance or a speedup across different world seeds. **Stable 60 FPS throughout loading is not achieved.**

The limited cached flight fixture (~320 input columns, not a full world), native distance 128 and shadow quality 2, without timed screenshots, averaged **234.9 / 103.7 / 145.3 FPS** in normal/zoom-hold/zoom-flight phases; wide FOV still contained a **437.781 ms** frame. A 32768-block-radius CPU flat-water regression verified all 3,294,288 columns; this is not a complex-world GPU or full-map gameplay benchmark.

## 1.0.0-rc.1 · 2026-12-09 · Allocation and geometry pipeline

### 中文

- 后台区块队列整轮尝试均无进展时，短暂让出线程，减少原版等待队列反复扫描产生的临时对象。成功生成阶段不延迟，渲染线程不等待；原版方法签名不兼容时自动跳过补丁。
- 重复模型面共享精确的局部形状，每个实例单独保存平移与四角属性索引。保留原始方块轮廓、UV、颜色、风动和归属信息，不将真实模型替换为大立方体。低重复率模型保留原编码，模板工作集有上限。
- 相近大小的几何上传数组复用同一尺寸档位；增加最多 8 MiB、1024 项的 LOD 轮廓转换缓存，按不可变源对象区分数据版本。
- 增加共享模型与回退路径的逐顶点回归、缓存身份验证，以及运行时队列/压缩计数。

实测环境：Vintage Story 1.23.0-pre.3、RTX 4070 Laptop、i7-12800HX、16 GB、1080p、原版视距 128、阴影质量 1、TAAU 开启。同一缓存飞行路线，FOV 70→25→95；输入仅约 320 个缓存列，不是整张 25,000² 地图测试。

对齐进程启动后第 45–65 秒的 EventPipe 分配采样：总计 **5434→1152 MiB（约 -79%）**，原版区块队列步骤 **3344→25 MiB**，几何数组 **359→174 MiB（约 -52%）**。这是累计分配量，不是常驻内存、显存或 FPS 提升；路线资源就绪状态仍有差异。

最终 45 秒飞行：普通飞行平均 274.8 FPS，放大停留 101.6 FPS，放大飞行 142.8 FPS。基线对应为 238.7、103.0、143.7 FPS。放大场景没有明显帧率收益，最终游戏过程最慢帧 42.98 ms，仍未达到全程稳定 60 FPS。加入世界阶段另有 775 ms 长帧，不能宣称加载卡顿已全部修复。

实际飞行中 59.5% 的打包模型面使用共享形状，累计减少约 107 MiB 原始几何记录（不含数组对齐和属性表，非峰值显存节省）。仍提交数百万索引，下一阶段应优先减少可见性判定前提交的模型工作量，并按细小更新维护网格；纹理降像素不能替代这些工作。未导入 Voxy 代码或依赖。

最终独占测试的新世界行走 30 秒：平均 110.3 FPS，P99 15.188 ms，最慢 109.600 ms，24 帧超出 60 FPS 预算；实际跳跃 14 次，涉水 0。天空线采样仍有 1 个反转候选，不能宣称所有闪烁已消失。

### English

- Yield the native background chunk worker briefly after a full attempted queue scan reports no progress. Successful generation stages and the render thread are not delayed. Skip the patch if native method signatures are incompatible.
- Share exact local model-face positions while retaining per-instance translations and four independent corner attributes. Preserve block silhouettes, UVs, colours, wind and ownership. Unique shapes keep the original encoding; scratch storage is bounded.
- Reuse similarly sized geometry staging arrays and cache immutable LOD profile reductions within an 8 MiB / 1024-entry limit.
- Add exact vertex reconstruction, unique-shape fallback and cache identity regression checks, plus runtime allocation-related counters.

On the same limited cached flight fixture, sampled allocations during process uptime 45–65 seconds fell from **5434 to 1152 MiB (~79%)**; native queue-step allocations fell from **3344 to 25 MiB**, and geometry arrays from **359 to 174 MiB (~52%)**. These are cumulative allocation estimates, not resident/GPU memory or FPS improvements. Readiness and route timing still vary between runs.

Final normal/zoom-hold/zoom-flight averages were **274.8 / 101.6 / 142.8 FPS**, versus **238.7 / 103.0 / 143.7** on the baseline. Zoom performance did not materially improve. Gameplay still contained a 42.98 ms frame, and joining contained a 775 ms frame. **Stable 60 FPS throughout loading is not achieved.** Results are from a 4070 Laptop at 1080p, not a GTX 1650 or a fully loaded 25,000² world.

Shared shapes covered 59.5% of packed model faces and saved roughly 107 MiB of cumulative raw geometry records, excluding padding and attributes. The remaining GPU work calls for fewer submitted model faces and incremental mesh updates, not texture reduction alone. No Voxy code or dependencies were imported.

The final isolated 30-second fresh-world walk averaged 110.3 FPS with a 15.188 ms P99, a 109.600 ms maximum and 24 over-budget frames. It completed 14 jumps and stayed dry. One skyline-reversal candidate remains; these checks do not establish that all flicker is resolved.
