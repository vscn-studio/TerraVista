# TerraVista changes / 更新日志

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
