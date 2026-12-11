# 归因：整链差距落在 DelayFrame 路径，不在 runner

状态：调查完成，等待是否继续优化。基线 `main` = `a2a0998`（0.3.1）。上一份报告只给出结论「NextTask 比
UniTask 慢 1.37–1.78×」，这里回答「慢在哪」。全部数字来自同一台 Apple Silicon 机器、同一 Unity 编辑器会话、
batchmode 无图形。

## 方法

临时 harness（未提交，脚本在 `/tmp/prof-bench.sh`）：每次在一个 Player 帧里创建 20 万个任务，各变体交替跑
3 轮，取第 2、3 轮（第 1 轮是 JIT/GC 暖机）。每个变体测两个阶段：

- **spawn**：同步创建阶段，`Process.TotalProcessorTime` 差分；
- **pump**：5 个帧里把任务推完（每任务 5 次 await/resume），同样差分，另记 `GC.GetTotalMemory` 与 gen0 次数。

空闲帧成本实测 0.15–0.54 ms/帧，已从结论中剔除；`Application.targetFrameRate = -1`、`vSyncCount = 0`。

变体：`Yield`（只有 runner + continuation）与 `DelayFrame(1)` / `NextFrame()`（再加 promise、每帧重排、
超时/取消检查）；外加只 spawn 不 await 的一对比。

## 数字（实测，p1/p2 两轮）

| 变体 | spawn µs/任务 | pump µs/次 resume | spawn 分配 B/任务 |
| --- | --- | --- | --- |
| NextTask `Yield` | 0.64 / 0.70 | 0.245 / 0.469 | 178 / 306 |
| UniTask `Yield` | 0.65 / 0.64 | 0.185 / 0.397 | 29 / 97 |
| NextTask `DelayFrame(1)` | **1.31 / 1.36** | **1.12 / 1.01** | 211 / 352 |
| UniTask `NextFrame` | **0.90 / 0.77** | **0.65 / 0.50** | 102 / 104 |

比值：

- `Yield` 路径（runner + continuation）≈ **1.18–1.32×**，基本持平；
- `DelayFrame` 路径每条 resume ≈ **1.7–2.0×**，spawn ≈ **1.5–1.7×**，分配 ≈ **2–3×**。

pump 列本身的轮间波动可达 ±25%（同一变体 0.245 vs 0.469），所以结论只用到「同轮内两库的比值」，不读绝对值。
第 1 轮不可用：同样的 spawn 工作量报 425 ms 与 147 ms，是 JIT 与 gen0 的暖机效应。

## 结论

1. **差距集中在 DelayFrame/Delay 这条路径**，不是 async 状态机/runner 机制。`Yield` 已经接近 parity，
   说明 builder、continuation、池、player-loop 入口都没有严重问题。
2. Delay 路径每帧比 Yield 多做的事：promise 的 rent/return（`TaskPool` 每次一次 CAS gate）、
   `PlayerLoopHelper.AddAction` 的 `lock (gate)`（`PlayerLoopHelper.cs:145`）、每帧重排一次（同样是 `Add`），
   以及 `LoopPromise.MoveNext` 的虚调用链与 `NextTaskCompletionSourceCore.TrySetResult`。
3. 分配 2–3× 指向同一处：promise 与每帧重排的 slot 都在分配/复用边界上，而 UniTask 的 `NextFrame` 更瘦。

## 下一次实验（如果要继续）

最小、可判定的一步：把 `PlayerLoopRunner.Add` 的「生产者在 runner 未运行」分支换成无锁追加（单写者快路径，
运行时分支保持现状），然后以同一 harness 与 `./scripts/parity-bench.sh` 复测。

- 通过：`DelayFrame` 每条 resume 降到 ≤0.8 µs（当前 1.0–1.1），或整链 CPU 比值 ≤1.4×。
- 停止规则：改动后整链 CPU 改善 <10% 就回退并把这页留档——那说明差距不是锁，继续挖需要真 profiler
  （Unity Profiler marker 或 mono log profiler），成本另算。

风险：`Add` 是线程安全边界（跨线程 continuation 会从别的线程进来），无锁化必须保住「运行中入队进 waitQueue」
的既有语义；`Tests.PlayerLoop` 与 1000 项并发用例是回归网。
