# Agent Note: 线程派发（主线程 ↔ 线程池）与 Task 互操作

Status: implemented

## 问题

库默认是主线程模型，但大型项目必然有离开主线程的工作：文件解析、压缩、纯计算、BCL `Task`/线程池 API。
在此之前没有任何显式入口：要么在主线程硬算，要么自己 `ThreadPool.QueueUserWorkItem` 再手动把结果
`Post` 回 player loop，要么直接把 `NextTask` 传给工作线程——最后一种会让游戏代码在池线程上继续跑
Unity API，属于随机崩溃。

## 决策

把线程切换做成显式的 hop，每个 hop 都有单一职责：

1. `NextTask.SwitchToMainThread(timing, ct)`：**纯 awaitable**。`IsCompleted` 恒为 false，`OnCompleted`
   无条件把续体交给 `PlayerLoopHelper.AddContinuation`（加锁，任意线程可调用），所以即使 player loop 在
   “入队”和“订阅”之间完成一次 tick，也不会在调用线程内联执行。主线程调用也排到下一个 tick（可预测优先），
   取消在 tick 上由 `GetResult` 抛 OCE——异常出现在主线程。
2. `NextTask.SwitchToThreadPool()`：一个轻量 awaitable，把续体交给 `ThreadPool.QueueUserWorkItem`；
   状态对象池化，wait callback 每进程缓存一次。
3. `NextTask.RunOnThreadPool(Action/Func, ct)`：把一段工作交给池并返回 `NextTask`；token 在动作开始前
   生效，动作开始后无法停止（结果照常完成）。
4. `Task.AsNextTask(continueOnMainThread = true)`：用池化的 `TaskBridge` 订阅 `TaskAwaiter`；默认把完成
   投回主线程（`AddContinuation`），`false` 留在完成线程。`faulted` / `Canceled` 原样映射，
   异常用 `InnerException` 传递、不包装。
5. 文档写清“续体线程 = 完成线程”：`AutoResetNextTaskCompletionSource` 从池线程完成时，`await` 之后仍在
   池线程；需要回主线程就显式 hop。

## 曾考虑的替代方案

- **引入 SynchronizationContext 泵**：能隐式回主线程，但这是第二个全局泵，会与 player loop 的时机、
  暂停和拆卸语义分叉；否决。显式 hop 更小、更可测。
- **让 `AutoResetNextTaskCompletionSource` 总是回主线程完成**：会改变“完成线程 = 续体线程”的既有语义，
  并且对 `RunOnThreadPool` 这类明确想在池上继续的代码是反的；否决。
- **`UniTask.Run`（捕获当前上下文的 Run）**：需要把当前 SynchronizationContext 一并搬过去，语义复杂；
  本轮只提供 `RunOnThreadPool`，不做上下文捕获。
- **`Task.ConfigureAwait(false)` 风格**：`AsNextTask` 的 `continueOnMainThread` 参数已经表达同样的选择，
  不需要再引入一个 awaiter 配置对象。
- **用池化的 `LoopPromise` 实现 `SwitchToMainThread`**（第一版）：看起来与其它等待一致，但 source 可能在
  awaiter 订阅之前完成，`OnCompleted` 的 sentinel 分支会在注册线程（线程池）上内联执行续体，违背“回到主线程”
  的承诺。压力探针在 400k 次 hop 中抓到 2469 次跑错线程；改用纯 awaitable 后该路径不存在。
- **`IThreadPoolWorkItem` / `UnsafeQueueUserWorkItem`**：在 Unity 2022 的 Mono 上可用性不一致；先用
  `QueueUserWorkItem` + 池化状态，代价是每次 hop 可能有运行库内部的少量分配，已写进文档。

## 后果

- 新增 `Runtime/NextTask.Threading.cs`（promise、awaitable、池化 work item、`TaskBridge`/`TaskBridge<T>`）。
- 样例的命名空间从 `Next.Task.Samples` 改为 `Next.Tasks.Samples`：`Next.Task` 会让 `namespace Next.Tasks`
  里的 `Task` 解析成同级命名空间而不是 BCL 类型（宿主工程把样例编进来时直接编译失败）。
- 线程 hop 不是每帧零分配路径：每跳一个池化状态对象，`RunOnThreadPool` 一次闭包分配；不加入 bench 的
  零分配预算。
- 回归执行者：宿主 `Tests.Threading.cs`（worker→main、pool→main 往返、值/异常/取消、`AsNextTask` 两个
  方向、tracker drain）与 PlayMode `ThreadingTests.cs`（真实 player loop 上的两个 hop）。
- 不覆盖：IL2CPP/ARM64 真机上的 `ThreadPool` 行为；`ValueTask` 直接桥接（先 `.AsTask()`）；停用的
  Player/后台线程调度。

## 验收判据

- C-1：从工作线程 `await NextTask.SwitchToMainThread()` 后在主线程继续（host + PlayMode）；该 awaitable 在 await 时永远不是已完成（`IsCompleted == false`），预取消 token 在一个 tick 后于主线程抛 OCE。
- C-2：`await NextTask.SwitchToThreadPool()` 后不在主线程，`await NextTask.SwitchToMainThread()` 后回到主线程（host + PlayMode）。
- C-3：`RunOnThreadPool` 返回值、异常原样传播，预取消 token 跳过动作。
- C-4：`Task.AsNextTask()` 默认在主线程 tick 完成，`continueOnMainThread: false` 留在完成线程；faulted/canceled 任务映射为 Faulted/Canceled。
- C-5：三趟宿主 + 两个独立探针 + EditMode + PlayMode 全绿，bench 分配预算不变，`check.py` 与 `release-check.sh` 通过。
