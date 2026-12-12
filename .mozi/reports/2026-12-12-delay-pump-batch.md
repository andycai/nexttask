# Delay pump 批量暂存（提速候选 2）执行报告

状态：已执行
基线：`0f45cc9`
执行者：agent（2026-12-12）

## 目标与判据

- 目标：20 万条同 token、未到期的 `Delay(1h, Realtime)`，稳态 pump 中位数与 P95 各到基线的 1/100。
- 基线（宿主 Release，`-- delaypump`，100 次 pump）：中位 **3.134 ms** / P95 **3.367 ms**。
- 通过线：中位 ≤ **31.3 µs**、P95 ≤ **33.7 µs**。

## 设计（实际实现）

- 新增内部接口 `IDeferredPollItem`（`Runtime/PlayerLoopHelper.cs`）：`TryGetDeferral(out notBefore, out clock)` + `DeferralToken`。
  只有 `DelayPromise` 实现它：`!deadlinePending && initialFrame != NextTaskClock.Frame` 时才允许被暂存，即「已解析 deadline、已过创建帧」。
- `PlayerLoopRunner` 增加 `deferredItems`（runner 私有，不进 `pendingItems`）与按 `(clock, token)` 分组的 `deferredGroups`。
- 每帧在 gate 内做一次批量判定 `CanSkipDeferred()`：所有分组 token 未取消、且各自 `Now(clock) < min(notBefore)` 时整批跳过（O(组数)，通常 1）；否则把整批放回扫描，逐项重新判定并重建分组。
  这样混合时钟/多 token 只是退化成改动前的逐项轮询，不会出错；分组上限 16，超出后不再暂存（保证每帧成本有界）。
- 语义保持：到期项仍在该帧完成（先扫暂存批、再扫本帧新项，保持创建顺序）；`Clear()` 会连同暂存批一起 Drop（走 `OnLoopDropped`），泄漏路径与之前一致；异常路径同样回收暂存批。
- 创建帧跳过（`initialFrame == Frame`）与「deadline 未解析」都不暂存，因此原有首帧语义未变。

## 证据

- 宿主单测（`dotnet run -c Release --project src/NextTask.NetCoreTests`）：**ALL TESTS PASSED**；新增 `src/NextTask.NetCoreTests/Tests.Deferral.cs` 10 断言：
  - 5 万条共享 token 长延时，4 次 pump 的 `TotalItemsRun` 增量 **0**（改动前 200000）；
  - 50 ms 延时仍在 64 ms 帧完成（完成帧未推迟）；
  - 暂存批存在时 `DelayFrame(1)` 依然完成；
  - 两个 token 分组各自取消、互不影响；
  - teardown `ClearTiming` 丢弃整批（dropped ≥ 200）且任务保持 Pending。
- `-- delaypump` 复测（同一命令、同一机器）：1k/10k/200k，shared token 与 None 全部 **中位 0.000 ms / P95 0.000 ms**（<1 µs）。
  20 万条从 3.134 ms → <1 µs，超过 1/100 目标。
- Unity EditMode/PlayMode 套件结果见 `docs/COMPATIBILITY.md` 与本次提交说明。

## 补充验收（同日，回归前补齐）

- **常驻成本（`-- delaymem`，200k 条 1h）：** 入队 +245 B/任务；暂存批形成后再 +4095.8 KiB，
  即 **+20.0 B/等待**（`LoopSlot` 数组按 262144 槽增长，不随批释放收缩）。取消后批次释放；
  「released」行的堆增量受 `TaskPool.MaxPoolSize = 65536` 保留 6.5 万对象影响，不作为泄漏指标。
- **混合负载命中率（`-- mixpump`）：** 稳态 5k 个 `WaitUntil(() => false)` + 每帧 200 个 `Delay(16ms)`，
  中位 **0.091 ms**；再叠 50k 暂存长延时后 **0.098 ms（+7 µs/帧）**。旧的逐项轮询在同一负载上要多付
  `50k × 43 ns ≈ 2.15 ms`，因此暂存批在混合帧里仍跳过约 **99.7%** 的代价，其余 0.3% 是一次时钟读与
  分组检查。
- **既有链路无回退：** `./scripts/bench.sh compare` 通过（每行两次运行最小值差 <10%）；
  `./scripts/bench.sh vs 0f45cc9` 26 行全部 `same` / 无回退，分配列未上升（`B/op` 只允许下降）。

## 边界与未做

- `DelayFrame`、`WaitUntil/WaitWhile`、`Yield`、`WithCancellation` 等仍逐帧轮询：它们要么按帧计数、要么每帧必须求值，暂存会改变语义。
- 分组超过 16 个 `(clock, token)` 组合时退化为逐项轮询，不做无界分组表。
- 暂存批不计入 `PendingCount`/`TotalItemsRun`（它们没有被运行）；统计口径未改。
