# NextTask 修复候选验收判据

- 日期：2026-10-25
- 状态：本判据绑定的候选 SHA 记录在交付 receipt 的 `candidate.sha` 里，不在正文里自我引用（自我钉 SHA 必然过期）；门禁按 `## 验收判据` 小节读取，正文改动即判据新版本
- 范围：`nexttask-repair-report.md` 中 R-07（P1）、R-09（P2）、R-11（P2）的实现，以及 R-12/R-13/R-14 的文档边界修正

## 验收判据

- C-1：`./scripts/verify.sh il2cpp` 退出码 0：宿主默认、未初始化独立进程探针、`NEXTTASK_TASK_TRACKING` 专项、`ENABLE_IL2CPP` 条件路径全部通过。
- C-2：`./scripts/bench.sh` 退出码 0，且 `yield`、`whenall` 2/3/4 元、`whenany` 各档 bytes/op 仍为 0（`whenall: typed array-of-3` 允许 40 B/op 的结果数组）。
- C-3：`python3 docs/mozi/scripts/check.py` 与 `./scripts/release-check.sh` 均退出码 0。
- C-4：R-07：协程里 `yield return someAsyncOperation` 被驱动而不是抛 `NotSupportedException`；操作运行期间不恢复、`isDone` 后恰好恢复一次、已经完成的操作仍占一个 tick、`ResourceRequest` 子类与嵌套协程同样成立、取消后不再恢复且不再需要该操作完成。
- C-5：R-09：败者策略三档（`Ignore` 默认不发布不计数、`Count` 只计数并记录 `LastLoserFaultType`、`Publish` 经 player loop 延迟且只发布一次）；`OperationCanceledException` 无论经 `TrySetCanceled` 还是 `TrySetException` 都只进取消计数、永不发布；胜者结果不受影响；败者仍被消费不泄漏池实例。
- C-6：R-11：外部 `SetPlayerLoop` 后创建的任务确实永久 `Pending`；`IsInstalled` 报告 false；`EnsureInstalled()` 返回 true 并修复；重装前已排队的工作在重装后完成；健康 loop 上 `EnsureInstalled()` 返回 false 且不改动；只缺一个 runner 的部分替换也能被识别并修复。
- C-9：失败的修复不留半初始化：缺全部 header、只缺第二个 header、`SetPlayerLoop` 被引擎拒绝三种形态下，`Initialize`/`EnsureInstalled` 都必须不静默成功，且之后创建任务仍报「未初始化」——由独立进程探针 `-- looprepair` 验证（共享进程里 `runners` 已被填满，看不见这个状态）。
- C-10：失联期间发布的未观察异常在修复后被补发一次；`OperationCanceledException` 仍按既有规则过滤。
- C-7：文档与代码行为一致：README / `docs/USAGE.md` / `docs/COMPATIBILITY.md` / `docs/MIGRATION.md` 中关于 `AsyncOperation` yield、败者策略、PlayerLoop 重装、`WaitForEndOfFrame` 近似与移动端后台语义的表述，不超出源码与测试证据。
- C-8：真机相关声明保持诚实：IL2CPP / ARM64 / HybridCLR / 移动后台语义仍标为未验证，未因本次修复被升级为「已支持」。

## 记录

- 判据 C-1～C-3 由 A 段与 B 段分别执行同一命令。
- C-4～C-6 的证据来自宿主用例（`src/NextTask.NetCoreTests/Tests.UnityAwaiters.cs`、`Tests.Diagnostics.cs`、`Tests.PlayerLoop.cs`）与 Unity PlayMode（`EnumeratorSemanticsTests.cs`）。
- C-7～C-8 为文档与矩阵审查项，证据是可对照的文档段落与源码位置。
