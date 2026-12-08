# TerraVista changes / 更新日志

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
