# Agent Note: 池前加线程本地自由表（TLS cache）——已实测否决

Status: rejected — 实现完整、测量完整，判决为净负收益，代码已回退

## 提案

[组合器改成池化订阅节点](../../implemented/architecture/2026-10-22-pooled-combiner-nodes.md)之后，`TaskPool<T>` 的每次租/还都要过一次
独占 `gate`：`Interlocked.CompareExchange(ref gate, 1, 0)` 加一次 `Volatile.Write`。一个组合器操作要租还要多
个实例，一次组合调用会摸六到八次 `gate`，于是提案在共享表前加一个每线程每闭合类型的小自由表：

- `LocalCapacity = 32`、`BatchSize = 8`：命中是一次字段交换；本地空/满时进 `gate` 一次搬 8 个。
- `Clear()` 用 `Interlocked.Increment(ref generation)` 让所有线程的槽位一次性失效；`Size` 遍历线程链并按
  generation 过滤，因此 `TaskPool.ClearAll()` 与 `PooledCount` 的语义不变。
- 18 处 `TryPop` / `TryPush` 调用点一行未改（返回值全部被忽略，故签名不变）。

实现完整且测试全绿（`verify.sh il2cpp` 2375 PASS），问题只出在收益上。

## 否决依据（实测）

**跨提交对照**：`./scripts/bench.sh vs 567cbc7` 两次复现一致，判决 `REGRESSED`。变慢最狠的两行恰好是
`ContinuationAction` 路径（它的 `MoveNext` 先把 `this` 推回池、再 `call.Invoke()`）：

| 行 | 基线 | 提案 | Δ |
| --- | --- | --- | --- |
| `runner: 50k continuations in one Update` | 37.3 ns | 62.8 ns | +68% |
| `pool overflow: 200k continuations over the cap` | 36.2 ns | 53.9 ns | +49% |
| `whenany: 10k x void list-of-3` | 54.4 ns | 64.0 ns | +18% |
| `whenall: 10k x void list-of-3` | 56.1 ns | 65.5 ns | +17% |

**同一二进制内部 A/B**（临时开关 `NEXTTASK_POOL_LOCAL=0` 让同一次构建同时含缓存版与原门版，`off on on off`
交错各取两趟最小值，对照行 `pump-only` 只差 0.2%）：25 行里 **21 行缓存版更慢**（+7% ~ +68%），只有
`yield: 100k awaits` 快 9%。跨提交表里「typed 组合器 −19%」是跨二进制比较的假象（代码布局/内联决策差异），
换到同二进制比较就反号。

**为什么不再试**：M2 上无争用的 `gate` 只有约 2 ns，缓存版每条操作多一次 TLS 读、一处内联边界（`Shed` /
`Refill` 必须 `NoInlining` 才能让内联体保持一次字段交换）和一次容量判定——赚不回来。TLS 本身不是瓶颈
（`/tmp/tlsbench`，net8 Release：泛型 `[ThreadStatic]` 2.8 ns/op、`object[]` 槽位加强转 1.9 ns/op；非泛型
`[ThreadStatic]` 反而 26.5 ns/op），所以换实现细节救不了这个方案。

## 重新引入的条件

只有当 `gate` 真的成为瓶颈时才有意义，且必须满足其中一条，并带上同二进制 A/B 的证据：

1. 出现可复现的多线程争用（`ContinuationAction` / 组合器池在多个 Worker 线程上同时租还），且
   `bench.sh` 里能加一条争用行来量化它；
2. 目标平台的无争用 CAS 成本显著高于 2 ns（例如某些 IL2CPP/Mono 配置），需要在真机上量到基线本身变慢。

否则保持现状：一个 `gate`、一张表、一次 CAS。

## 关联

- 池的来历与分配预算：[组合器改成池化订阅节点](../../implemented/architecture/2026-10-22-pooled-combiner-nodes.md)
- 完整测量、诊断过程与同轮修掉的测试脆弱点（`loop abort` 那条断言曾依赖 GC 时机）：`.mozi/reports/2026-12-08-perf-and-slim.md` §9.7
