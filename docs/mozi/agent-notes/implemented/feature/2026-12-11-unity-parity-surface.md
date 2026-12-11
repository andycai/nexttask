# Agent Note: UniTask 对齐面（等待族、引擎时钟超时、协程桥、销毁 token）

Status: implemented

## 问题

`.mozi/reports/2026-12-11-unitask-parity.md` 列出七项与 UniTask 的差距：等待族缺 `WaitWhile` /
`WaitUntilCanceled` / `WaitUntilValueChanged` / `Never`，超时只能抛异常，协程不能驱动任务，
`NextTask` 不能交给 BCL `Task`，取消侧只有 `System.Threading.Timer` 的 `CancelAfter`。另有一个真实缺陷：
`GetCancellationTokenOnDestroy` 只挂 `OnDestroy`，而 Unity 对**从未激活**的对象不调用 `OnDestroy`，
这类对象的 token 永不取消，等待它的任务泄漏。

## 决策

1. **超时用引擎时钟，不用线程计时器。** `CancelAfterSlim` / `TimeoutController` 建在池化
   `LoopTimer` 上（`PlayerLoopTiming` + `DelayType`），`CancelAfterSlimHandle` 是 struct：Dispose 只表示
   “不再持有”，不撤掉已排队的取消。`System.Threading.Timer` 不看 `timeScale`、需要线程，WebGL 没有。
2. **超时可以是数据。** `TimeoutWithoutException` 返回 `Succeeded` 的 `(IsTimeout, Result)`（非泛型是
   `bool`），超时分支照样消费内层任务；原 `Timeout` 保持抛 `TimeoutException`。两者共用
   `RacePromise` 的第四种配置，不新写竞速器。
3. **等待是轮询，不订阅。** `WaitWhile` 复用 `WaitUntilPromise` 的取反标志；`WaitUntilValueChanged` 在
   调用时先采样，`IEqualityComparer<T>` 为 null 用默认比较器，目标 fake-null 时取消而不是完成。
4. **token 触发是数据。** `WaitUntilCanceled` 把 token 放在单独的 `waitToken` 字段，触发时
   `TrySetResult`；已取消 token 直接返回 `CompletedTask`。不能放进 `LoopPromise` 的
   `cancellationToken` 字段，那会让 `MoveNext` 走取消分支。
5. **未激活对象的销毁 token 用监视器补。** canceller 记录 `awakeCalled`；若 Awake 不会来，装一个
   `AwakeMonitor` player-loop 项轮询 fake-null。对象一旦 Awake，监视器自行停止。
6. **协程桥不接管生命周期，也不吞故障。** `ToCoroutine()` 返回的迭代器只负责把任务完成/故障搬进
   协程；提前 `StopCoroutine` 不取消任务（文档写明）。故障用 `ExceptionDispatchInfo` 原栈从
   `MoveNext` 重抛；停止之后才到达的故障没有重抛目标，发布到 `UnobservedTaskException`（续体槽用
   CAS/Exchange 单一交付，停止与故障竞争时由任一方取回）。已完成的故障任务在第一次 `MoveNext` 就抛，
   因此 `NextTask<T>.ToCoroutine()` 在迭代器内部执行 `AsNextTask()`，非泛型则直接 `GetResult()`。
7. **`AsTask()` 是明确的分配路径。** 每次调用建一个 `TaskCompletionSource`，不复用池化 promise；
   取消映射为 `TaskStatus.Canceled`，源只消费一次。文档不把它算进零分配预算。
8. **`Forget(Action<Exception>)` 把故障路由给调用方。** 取消不是故障、不回调；handler 自己抛出的异常
   进 `UnobservedTaskException` 汇。

## 曾考虑的替代方案

- **保留 `CancelAfter` 并文档说明限制**：WebGL 上 `System.Threading.Timer` 不可用，等于把平台缺口留成
  运行时故障；否决。
- **只提供抛异常的 `Timeout`**：调用方为了“超时分支”必须 `try/catch`，且超时后内层任务仍要单独消费；
  否决，改为数据形状，同时保留旧 API。
- **`WaitUntilValueChanged` 用 `CancellationToken` 轮询 Unity 对象**：销毁检测与值比较会分散到两个
  订阅，且 fake-null 判断顺序容易反；改成单个 promise 内先查目标再比较值。
- **`ToCoroutine` 在协程停止时取消任务**：需要把 `IEnumerator` 的 `Dispose` 当作取消信号，而
  `StopCoroutine` 与自然结束走同一个 `Dispose`，无法区分；否决，文档写明不取消。
- **把销毁监视器做成常驻组件**：会给每个对象加组件与 Update；否决，沿用已有的 hook 组件 + 仅在
  “Awake 不会来”时安装 player-loop 监视器。

## 后果

- 新文件 `Runtime/NextTask.Coroutine.cs`；`NextTask.Delay.cs` 新增 `WaitWhile` 系列与两个 promise；
  `NextTask.Cancellation.cs` 增加 `NeverPromise` 与 `Forget` 的 handler 路由；
  `CancellationTokenSourceExtensions.cs` 增加 `CancelAfterSlim` / `TimeoutController`；
  `CancellationTokenExtensions.cs` 增加 `AwakeMonitor`。
- `README` / `USAGE` / `MIGRATION` / `CHANGELOG` 同步；MIGRATION 里“UniTask 有、这里不存在”的条目改为
  指向新 API。
- 所有池化 promise 在 `PlayerLoopHelper.AddAction` 抛错时归还租用（`ReturnToPool`），`uninit` 探针
  断言 tracker 与池复原；`TimeoutController.Dispose` 在 `Cancel()` 抛错时仍释放，`AwakeMonitor` 幂等
  且支持 runner Clear 的 `OnLoopDropped`。
- 回归执行者：宿主 `Tests.Cancellation.cs`（等待族、`TimeoutWithoutException`、`Forget`、销毁 token）、
  新 `Tests.Interop.cs`（`Never` / `ToCoroutine`）、PlayMode `InteropTests.cs` 与销毁 token 用例，
  以及 `scripts/verify.sh full` 的 tracking 趟（池化 promise 的 `ResetState` 覆盖新字段）。
- 不覆盖：真机 Mono、iOS/Android/WebGL Player、ARM64 与 HybridCLR 行为；UniTask 同 workload 的耗时/分配对比。
- 后续（同日）：`scripts/il2cpp-smoke.sh` + `PlayerSmoke` 已补上 **macOS IL2CPP Player** 的实跑（12 项，AOT/Boehm GC/延迟归还分支），因此这一行原来「IL2CPP 未验证」的缺口收窄为「只有 macOS arm64 Player 已验证（universal 产物，本机跑 arm64 切片）」。

## 验收判据

- C-1：`WaitUntilCanceled` 在 token 触发时任务为 `Succeeded`，不是 `Canceled`；已取消 token 同步完成。
- C-2：`WaitWhile` 在谓词转假时完成，谓词异常使任务 Faulted；`WaitUntilValueChanged` 首次采样不完成、
  值变化后带新值完成，目标销毁时 `Canceled`。
- C-3：`TimeoutWithoutException` 超时返回 `Succeeded` 的 `(true, default)`，未超时返回 `(false, value)`；
  内层任务在两种分支都被消费。
- C-4：`Never(ct)` 在 token 触发后 `Canceled`；`Forget(handler)` 收到故障、取消不回调、handler 抛异常进
  `UnobservedTaskException`。
- C-5：`ToCoroutine()` 在宿主与 PlayMode 都能驱动完成，故障从 `MoveNext` 重抛，提前停止不取消任务。
- C-6：未激活对象的销毁 token 在 `Destroy` 后取消（宿主 stub + PlayMode），已激活对象行为不变。
- C-7：`AsTask()` 成功/异常/取消三态映射正确且源只消费一次。
- C-8：`verify.sh full`、`bench.sh`、EditMode 13/13、PlayMode 32/32 全绿。
