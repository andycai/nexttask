# Agent Note: 池化对象的租约、代际与回调重入

Status: implemented

## 问题

池化对象会换租客，外部引用不会跟着换。NextTask 的池化面很宽：方法构建器的 runner、`LoopPromise`、
`AutoResetNextTaskCompletionSource`、`AsyncUnitSource`、`WhenAll`/`WhenAny` 组合器、订阅节点。
共用一条“回池 + 复用”的路径，因此同一类错误会在不同对象上重复出现：

1. **陈旧 producer**：事件回调持有 `AutoResetNextTaskCompletionSource`，任务消费后实例回池；回调再次触发时
   把停放中的实例写成已完成，下一个 `Create()` 交出的任务“出生即成功”，值是别人的。
2. **跨租户回调**：固定元数 `WhenAll` 在聚合故障后回池，仍在运行的子任务回调继续指向该实例；下一租户租到
   同一实例后，旧回调读取新租户的 awaiter，把新任务打成错误故障，或提前消费它的子任务。
3. **回调栈内重入**：组合器结算时同步执行用户续体；续体消费结果后立刻创建下一个组合，租到同一实例；
   旧回调返回后继续执行 `Bump`/`Deliver`，改写新租户（`WhenAny` 永久 Pending、`WhenAll` 提前交付）。
4. **清理失败**：协程异常路径在发布异常**之后**清栈；发布同步执行续体，新协程可能已租走同一 promise，
   旧栈清理把它清空。取消路径的 `Dispose` 抛错则让任务永远 Pending。

这些都不是“偶尔的竞态”：1/2/3 是确定性的池复用结果，4 是确定的时序倒置。

## 决策

一条不变量：**池化对象的每个外部入口先验证“你是否是当前租客”，验证不过只归还子任务，绝不碰状态；回池必须等所有回调离开调用栈。**

落地为五个机制：

1. `AutoResetNextTaskCompletionSource<T>` 在 `Create()` 捕获 `lease`，`TrySet*` 校验 `lease == core.Version`；
   `Version` 返回租约。新增 `CreateUnpooled()`：生产者句柄可能活过任务时用非池化实例（一次性分配，
   不会被复用，陈旧引用只能写自己的死对象）。
2. `AsyncUnitSource` 自带**每实例**单调租约（0 不发放），内部另存 inner token；`GetStatus`/`OnCompleted`/`GetResult`
   先验 wrapper 租约。成功、故障、取消都在 `finally` 归还 wrapper；pending 仍拒绝且不归还。租约按实例递增而不是
   全局计数，回绕需要同一个实例被复用 2^31-1 次。

   > 2026-10 修正：租约与 token 原为 `short`（回绕 65k 次），已统一放宽到 `int`。同一理由在组合器上更早兑现
   > （它们的代际是 `long`），单源这一侧当时留了窄宽度；32 位把窗口从“繁忙池一个上午”抬到“一个会话不会遇到”。
   > `INextTaskSource` 的 token 参数因此是公开签名变更。回归执行者：`src/NextTask.NetCoreTests/Tests.TokenWidth.cs`。
3. 组合器统一到一个引擎（`CombinePromiseBase`）：池化订阅节点 + 单调代际（0 不发放）+ 活动回调计数。
   `Return` 只登记归还请求；最后一个回调退出时才 `core.Reset()` + 入池。
4. 结算后仍消费：每个已订阅子任务恰好被消费一次（`ConsumeQuietly`），订阅循环不再因为“已 settled”
   提前退出；同步故障后的剩余子任务也继续订阅，由 settled 路径消费。
5. 先清理后发布：协程异常先 `ReleaseStack` 再 `TrySetException`；取消时每层 `Dispose` 独立隔离，
   取消仍是终态，清理异常进 `UnobservedTaskException`。
6. 循环登记也是租约：promise 完成时如果它还在某个 runner 的队列里，回池必须推迟到该 runner 交出这条
   登记（`BeforeMoveNext` / `DeferReturn` / `ReturnToPool`）。协程在固定步完成、同一帧被重租时会拿到
   第二条 Update 登记（一帧走两步），陈旧的登记还可能把已经 Reset 的池化 core 写成 Canceled，让下一个
   租约“出生即取消”。
   拆卸同样要归还：runner 的 `Clear()`（play-mode 退出）不会调用 `MoveNext`，所以被丢弃的条目实现
   `IPlayerLoopItemDropped`，由 `Clear()` 在锁外通知，延迟回池的实例仍会入池（否则关闭域重载时池会逐
   会话缩小、Tracker 残留）。`NEXTTASK_TASK_TRACKING` 构建还会在记账漂移（`updateEntries == 0` 却有
   `MoveNext`）时抛错，而不是静默“永不回池”。

## 曾考虑的替代方案

- **干脆不池化**：陈旧引用天然无害，但放弃零分配承诺；否决为默认，保留为 `CreateUnpooled()` 的可选路径。
- **照 UniTask 不 Reset 组合器 core**：UniTask 的组合器每次 `new`，不 Reset 只是不池化的副作用；
  NextTask 池化，必须自己给出代际。否决。
- **把续体排到下一 tick 再执行**：能一次性消除重入，但改变同步完成语义与帧阶段契约，且成本未测；否决。
- **只在回调入口查代际**：挡不住“同一个回调栈内”的重入（旧回调返回后继续跑）；因此加活动回调计数。
- **做线程派发（`SwitchToMainThread`）**：能解决跨线程恢复，但属新功能、需要产品决策与真机验证；本决策只把
  “续体在完成线程执行”写进文档，不引入线程编组。

## 后果

- 改动集中在 `Runtime/NextTaskSource.cs`、`Runtime/NextTask.cs`、`Runtime/NextTask.Combine.Array.cs`、
  `Runtime/NextTask.WhenAll.cs`、`Runtime/NextTask.Combine.cs`、`Runtime/UnityAwaiters.cs`、`Runtime/PlayerLoopHelper.cs`。
- 每个组合器实例多 3 个 int 字段；每次完成回调多一对 `Interlocked`。基准仍是
  `0 B/op`（`scripts/bench.sh` 的预算自检未变）。归还成功时先清 `returnRequested` 再入池，迟到回调的退出
  因此不会再次入池；`finalizing` 留到下一次 `Rent` 重置。
- 回归执行者：`src/NextTask.NetCoreTests/Tests.Lifecycle.cs`（`./scripts/verify.sh il2cpp` 三趟全绿）。
- 新增约束（C2 轮）：`LoopPromise` 的回池可以推迟（`DeferReturn`）；协程 promise 在固定步完成时仍有一条
  Update 登记，回池等它被消费。代价是完成到入池之间最多多等一个 Update tick，池里暂时少一个实例。
- 不覆盖：实例被重新租走后的**裸 producer 引用**（用 `CreateUnpooled` 或一次性门）、跨线程完成后的续体线程、
  `await IEnumerator` 遇到 `AsyncOperation` 等未识别 `YieldInstruction`（仍是 `NotSupportedException`）。
- 回池被推迟的窗口内（用户续体仍在执行），对同一个组合任务再读 `Status` 仍会得到 `Succeeded`，重复
  `GetResult` 会重复交付同一个结果；回调退出后恢复“已消费即抛 token mismatch”的语义。正常 `await` 流不会
  进入这个窗口，故未再加一个 `consumed` 字段。
- 与 [组合器改成池化订阅节点](2026-10-22-pooled-combiner-nodes.md) 的关系：那份记录里的代际守卫是本文第 3 条的
  一半；本文补充“代际只能挡迟到回调，挡不住同栈重入”，并给出活动回调计数。

## 验收判据

- C-1：陈旧 producer 在实例停放池中时被拒绝，下一个 `Create()` 交出的任务必须是 Pending。
- C-2：`CreateUnpooled()` 不复用实例，陈旧 producer 不能完成另一个逻辑源。
- C-3：2 元与 3 元 `WhenAll` 在上一租户故障后，陈旧子任务回调不得改变新租户状态，新租户交付自己的元组。
- C-4：2 元 `WhenAll`（先故障/后故障）与数组 `WhenAll` 同步早故障后，所有子任务最终被消费，tracker 回到场景基线。
- C-5：`WhenAny` 结算续体在同一 tick 内创建的下一个组合必须正常完成，不得永久 Pending。
- C-6：协程故障续体内启动的下一个 await 必须完成；取消时 `Dispose` 抛错仍必须得到 Canceled。
- C-7：未初始化时创建任务必须抛可归因的 `InvalidOperationException`（独立进程探针）。
- C-8：`./scripts/verify.sh il2cpp`、`./scripts/bench.sh`、`./scripts/unity-tests.sh` 全绿，分配预算不退化。
