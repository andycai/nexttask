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

## 组件拆分（实测，宿主 Release，`-- probe`）

`src/NextTask.NetCoreTests/Probe.cs` 把 Delay 路径拆成可单独计时的部件（20 万次/轮，5 轮取中位）：

| 部件 | 成本 |
| --- | --- |
| `lock (obj) {}` 无竞争 | 21.8 ns |
| `PlayerLoopHelper.AddAction` | 36.6 ns（含 16 B/op 的数组摊还） |
| promise rent + return | 72.6 ns |
| `DelayFrame(20)` 创建 | 282.7 ns / 152 B |
| `DelayFrame(1)` 完整一次（创建+resume+续体） | 435.2 ns / 150.6 B |
| `Yield` 完整一次 | 274.8 ns / 86.1 B |

**锁的假设被推翻**：无竞争 `lock` 22 ns、`AddAction` 37 ns，合起来不到 Delay 单次 435 ns 的 15%，
改成无锁追加不可能带来 2× 改善。延迟路径比 Yield 多出的 ~160 ns 主要由 promise 租借/归还（73 ns）、
`AddAction`（37 ns）和 completion source 的复位/校验组成；Unity 编辑器把这段放大到 ~550 ns，因为
虚调用、try/catch 与分配在编辑器里更贵。

分配差（Unity spawn 211–352 B 对 UniTask 102–104 B）大部分不是每任务浪费，而是 runner 的
`pendingItems` 从 16 翻倍到 262144 个槽（16 B/槽）的摊还，加上 promise 槽位；宿主上 `AddAction`
的 16 B/op 就是同一件事。

## 结论（修正上一次的建议）

- 不进入「无锁 Add」实验：它按上面的数字最多省 37 ns/次，够不到通过标准，属于明知无效的改动。
- 差距是**每任务几十到几百纳秒的固定成本叠加**，没有单点十倍热点，也没有算法级问题。要再往下走只能上
  真 profiler（Unity Profiler marker 打进 `LoopPromise.MoveNext`/`Add`/`TrySetResult`），那是另一个量级的
  工作，收益仍是病态微基准上的常数因子。
- 如果以后要压缩它，按性价比排序：① runner 初始容量按预期批量预留（`pendingItems` 16 → 1024，省掉
  翻倍期间的复制）② promise 路径的虚调用/`try` 结构 ③ 取消检查的短路。但每条都要先证明比 37 ns 大。

## 旧的下一次实验（已作废，保留为记录）

最小、可判定的一步：把 `PlayerLoopRunner.Add` 的「生产者在 runner 未运行」分支换成无锁追加（单写者快路径，
运行时分支保持现状），然后以同一 harness 与 `./scripts/parity-bench.sh` 复测。

- 通过：`DelayFrame` 每条 resume 降到 ≤0.8 µs（当前 1.0–1.1），或整链 CPU 比值 ≤1.4×。
- 停止规则：改动后整链 CPU 改善 <10% 就回退并把这页留档——那说明差距不是锁，继续挖需要真 profiler
  （Unity Profiler marker 或 mono log profiler），成本另算。

风险：`Add` 是线程安全边界（跨线程 continuation 会从别的线程进来），无锁化必须保住「运行中入队进 waitQueue」
的既有语义；`Tests.PlayerLoop` 与 1000 项并发用例是回归网。
