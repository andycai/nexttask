# Agent Note: 组合器订阅序言只留一份

Status: implemented — 已交付，十个组合器形状共用一个序言

## 问题

数组形态与固定元数形态的每个组合器（`WhenAll` 2/3/4 元、`WhenAll` 数组 typed/void、`WhenAny` 2/3/4 元、
`WhenAny` 数组 typed/void）都抄了同一段三段式序言：取孩子的 `SourceOrNull`；没有源（`NextTask.FromResult`）
就直接读 `CompletedResult` 并 `Bump()` 或 `SettleWith(...)`；有源则交给 `CombineSubscribe.TrySubscribe`。

共十处，且**已经漂移**：`WhenAllPromise2.Subscribe` 把它展开成 if/else 块，3 元与 4 元写成一行；
`WhenAnyPromise2/3/4.Create` 还各自缓存了 `var self = promise.Self`。同一条语义有十份副本、三种写法。

## 决策

`CombinePromiseBase` 提供两个重载，只负责"有没有源"这一个判断：

- `protected bool SubscribeChild<T>(NextTask<T> task, int index, long epoch)`
- `protected bool SubscribeChild(NextTask task, int index, long epoch)`

返回 `false` 表示无源，**调用方保留自己的交付动作**：WhenAll 家族是 `resultN = taskN.CompletedResult; Bump();`，
WhenAny 家族是对应下标的 `SettleWith((i, ...CompletedResult...))`。没有把交付动作也塞进辅助方法——那需要
传委托，正是[池化订阅节点](../architecture/2026-10-22-pooled-combiner-nodes.md)已经否决过的形状。

净减 61 行（`48 insertions / 109 deletions`，两个文件）。语义等价：订阅/取值/交付的顺序不变；"有源但已完成"
的快路径本来就不在这段序言里，由 `CombineSubscribe.TrySubscribe` 自己处理。

## 曾考虑的替代方案

- **S1：合并 `AsyncNextTask<SM>` 与 `AsyncNextTask<SM,T>` 两个 builder**（预估 −70~90 行）：否决。
  `IStateMachineRunnerPromise.Task` 返回 `NextTask`、`IStateMachineRunnerPromise<T>.Task` 返回 `NextTask<T>`，
  而 builder 的 `Task` 属性类型被 async 方法的返回类型绑定。合并要么改公开 API（`NextTask` → `NextTask<AsyncUnit>`，
  破坏"零行为变化"），要么一个类同时显式实现两个接口（两个 vtable 槽、热路径多一层间接）。
  三个 builder 逐字重复的 `AwaitOnCompleted`/`AwaitUnsafeOnCompleted`/`Start` 也抽不干净：差异点正是"调哪个 runner"。
- **S2：合并 `LoopPromise` 与 `AutoResetNextTaskCompletionSource<T>` 的 pending 不回池守卫**（预估 −30 行）：否决。
  两处分别是 `NextTaskSource.cs:701` 与 `:851`，形式都是 `if (!core.TryClaimReturn(token)) return false; core.Reset(); pool.TryPush(...)`；
  抽公共需要共同基类，等于在热路径上加一次虚调用。
- **把十个形状压成一个泛型引擎**：否决。值落位不同（数组写进调用方的数组、固定元数写进元组），压平就是回到
  `object[]` + 拆箱，等于撤销池化引擎的收益。

## 实测的冗余额度（自建探测器，剥注释、数字归一、固定窗口找最大重复区段）

发布面（`src/NextTask/Assets/Plugins/NextTask/Runtime`，17 个 `.cs`）≥20 行的重复只有 6 组、冗余 ≈176 行：

| 组 | 位置 | 行数 |
| --- | --- | --- |
| ~~1~~ | ~~`NextTask.Threading.cs:234` `TaskBridge` / `:312` `TaskBridge<T>`~~ | 47 —— **已在同一轮消掉**，见[桥只留一个泛型实现](2026-12-08-task-bridge-one-generic.md) |
| 2 | `AsyncNextTaskMethodBuilder.cs:442` / `:546` | 21 |
| 3 | `AsyncNextTaskMethodBuilder.cs:393` / `:490` | 20 |

因此规划里"发布面 −18~−25%"在本轮不可达：能安全拿到的上限就是这 176 行，而 S1/S2 已证否。
第 1 组（`TaskBridge` 47 行）当时未纳入本次交付，同一轮随后作为独立切片消掉（−71 行），见[桥只留一个泛型实现](2026-12-08-task-bridge-one-generic.md)。

## 后果

- [池化订阅节点](../architecture/2026-10-22-pooled-combiner-nodes.md)里"每个子类自己写订阅循环"的描述已同步：
  循环仍在每个子类里（无委托、无装箱），但序言不再逐字重复。
- 执行者：`./scripts/verify.sh il2cpp`（exit 0，2363 PASS，5×`ALL TESTS PASSED`，与基线同值）；
  `src/NextTask.NetCoreTests/Tests.Combine.cs` 覆盖"已完成子任务混入"、"故障后仍消费余下孩子"、"落败者消费"。
- 同一轮的第二个切片：`TaskBridge` / `TaskBridge<T>` 合并成 `TaskBridge<TResult>`（`NextTask.Threading.cs`），净减 71 行，公开面零移动。
