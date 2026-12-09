# Agent Note: 组合器改成池化订阅节点

Status: implemented — 已交付，分配预算写进了基准

## 问题

`WhenAll` / `WhenAny` 的数组与 `IEnumerable` 重载，以及固定元数的 `WhenAny`，走的是两套"冷路径"引擎：每次调用
`new CombineCorePromise`，每个子任务把 `(this, awaiter, index)` 元组装箱成 `object`，结果先收集进 `object[]`，
再过一层 `async Unwrap` 状态机做类型转换。实测（宿主，`scripts/bench.sh`）：

| 路径 | 修前 |
| --- | --- |
| `WhenAll<T>` 数组 3 项 | 304 B/op |
| 非泛型 `WhenAll` 数组 3 项 | 264 B/op |
| 三子任务未完成（真正订阅） | 480 B/op |
| `WhenAny` 数组 / 固定元数 | 168 / 96 B/op |

README 把它写成"冷路径，刻意保留"，但这些恰恰是**任务数量在运行时才知道**时唯一能用的重载，也是最常出现在
真实游戏循环里的形状（每帧一批请求）。把它们当冷路径，等于把零分配承诺让给了最不该让的地方。

## 决策

一个引擎覆盖这些形状：

1. `CombineNode<TPromise>`：池化订阅节点，直接作为完成回调的 `state`，取代闭包与装箱元组。
2. 结果按类型直接落位：数组版写进**调用方要的那个数组**，固定元数版写进元组；不再有 `object[]`，不再有 Unwrap。
3. `WhenAny` 的落败子任务在完成时**仍然被消费**（`ConsumeQuietly`），否则每个落败者泄漏一个池实例 + 一条
   tracker 记录。
4. 陈旧订阅用**单调递增的代际号**判定，不用 `core.Version`（原因见下）。

因此"分配"只剩两件东西：调用方问要的结果数组本身，以及 `IEnumerable` 重载的一次物化（长度未知）。
预算写进 `scripts/bench.sh`：超出即非零退出，零分配承诺从此有执行者。

## 曾考虑的替代方案

- **保留冷路径 + 文档写明**：否决。零分配是这份库的卖点，而这几个重载是可枚举任务集的唯一入口。
- **用 `AsyncUnitSource` 包装 void 子任务后订阅**（即原做法）：否决，每个子任务一次分配。改为给
  `NextTask` / `NextTask<T>` 加 `internal` 的 `SourceOrNull` / `Token` / `CompletedResult`，让组合器直接订阅源。
- **把"子任务已完成"的分支也走 `Action<T>` 回调**：否决，即使把委托缓存进字段，`promise.immediate = ...`
  每次调用也会新建一个委托实例（32 B/op），刚好把收益吃掉。改为每个子类自己写订阅循环
  （序言后来集中到 `CombinePromiseBase.SubscribeChild`，见[组合器订阅序言只留一份](../simplification/2026-12-08-combiner-subscription-prologue.md)）。
- **用 `core.Version` 当代际号**：**这是最初的实现，且是错的**。新实例的 version 是 0，`Return` 又把它归零，
  于是"在池中"与"第一个租客"撞号：陈旧节点通过守卫，把结果写进已经 Reset 的 core，下一个租客把这个值当成
  自己的结果（测试实测到 `WhenAny` 返回上一个租客的 `9` 而不是自己的 `1`）。改用独立计数器，`0` 永不发放。
- **`ResetState` 里 `Array.Clear` 结果数组**：**也是错的**，而且是同一轮的测试抓到的。结果数组此时已经交给
  调用方，清空它让 `WhenAll<T>` 交付全 0。现在只丢引用。

## 后果

- 后续补充：代际守卫挡迟到回调，但挡不住“结算回调栈内重入重租”；回池现在会等到最后一个回调退出
  （见 [池化对象的租约、代际与回调重入](2026-10-25-pooled-lifecycle-lease.md)）。
- 新增 `Runtime/NextTask.Combine.cs`（节点 + 订阅助手）与 `Runtime/NextTask.Combine.Array.cs`（组合器）。
  `NextTask.WhenAll.cs` 只剩公开重载与固定元数 `WhenAll` 的池化实现；`CombineCorePromise` / `WhenAnyCorePromise`
  / 所有 `Unwrap*` 辅助已删除。
- 每个组合器类型一对池：`CombineNode<TPromise>` 与 promise 自身。`TaskPool` 统计与 `ClearAll()` 自动覆盖它们。
  这条池的取舍边界后来被量过一次：在 `TaskPool` 前加线程本地自由表更慢，见
  [线程本地池缓存已否决](../../rejected/architecture/2026-12-09-thread-local-pool-cache.md)。
- 并发语义收紧：`completed` 用 `Interlocked`（原来的 `++` 会在多线程完成时漏计数并挂住），结果通过参数
  传递而不是字段，避免两个子任务同帧完成时的字段竞争。
- 执行者：`src/NextTask.NetCoreTests/Tests.Combine.cs`（值/顺序、故障后消费、取消、落败者消费、陈旧节点不
  污染新租客、空输入、复用 200 轮）加上 `scripts/bench.sh` 的分配预算。
