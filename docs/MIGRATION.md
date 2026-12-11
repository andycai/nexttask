# 从 UniTask 迁移

NextTask 是 UniTask 的最小可行子集，不是 drop-in 替代。这份文件只讲**会影响迁移决策的差异**：
哪些名字怎么换、哪些语义不一样、哪些功能不存在。API 的完整用法见 [README](../README.md)。

改动前请先读[已知限制](#已知限制)，那里列的是"能编译但结果与 UniTask 不同"的部分。

## 命名映射

命名空间是 `Next.Tasks`（UniTask 是 `Cysharp.Threading.Tasks`）。类型名前缀 `UniTask` → `NextTask`。

| UniTask | NextTask | 备注 |
| --- | --- | --- |
| `UniTask` / `UniTask<T>` | `NextTask` / `NextTask<T>` | `NextTask<T>` 可隐式转换为 `NextTask`（反向不可，会丢掉结果） |
| `UniTask.CompletedTask` | `NextTask.CompletedTask` | |
| `UniTask.FromResult/FromException/FromCanceled` | 同名 | |
| `UniTask.Delay/DelayFrame/NextFrame/Yield` | 同名 | 参数形状一致；`PlayerLoopTiming` **只有 4 个成员**（Update / FixedUpdate / PostLateUpdate / LastPostLateUpdate），UniTask 的 EarlyUpdate/PreUpdate 等不存在 |
| `UniTask.WaitUntil` | `WaitUntil`（含 `WaitUntil<T>(state, predicate)`） | 逐 tick 轮询 |
| `UniTask.WaitWhile` | `WaitWhile`（含 state 重载） | 谓词为 true 时继续等 |
| `UniTask.WaitUntilValueChanged` | `WaitUntilValueChanged<T, U>(target, monitorFunction, …)` | 创建时采样，默认比较用 `EqualityComparer<U>.Default`；目标 Unity 对象被销毁 → `Canceled` |
| `UniTask.WaitUntilCanceled` | `WaitUntilCanceled(ct)` | token 触发时**成功完成**，不抛 `OperationCanceledException` |
| `UniTask.Never` | `Never(ct)` | 没有 token 时永不完成；token 触发 → `Canceled` |
| 协程里的 `yield return someAsyncOperation` | 同一份 `IEnumerator` 直接 `await` | 桥接轮询 `isDone`，在完成后下一 tick 恢复；取消不 `Abort` 操作 |
| `UniTask.WaitForEndOfFrame/WaitForFixedUpdate` | 同名 | `WaitForFixedUpdate` 按固定步长驱动（取消不依赖固定步）；`WaitForEndOfFrame` 是近似，见[已知限制](#已知限制) |
| `UniTask.WhenAll/WhenAny` | 同名 | 变长（`params`）与 `IEnumerable` 重载都有；**强类型元组重载只到 4 元**（2/3/4），5 元以上走数组 |
| `UniTask.WhenAny` 返回值 | `(int winArgumentIndex, T result)` | 数组与 `IEnumerable` 重载的元素名与 UniTask 相同；缺的是 `WhenAny<T>(UniTask<T>, UniTask)` 的 `(bool hasResultLeft, T)` 双路版本 |
| `UniTask.SwitchToThreadPool/MainThread` | `SwitchToThreadPool()` / `SwitchToMainThread(timing, ct)` | 两者都是 awaitable；`SwitchToMainThread` 无条件投递续体、至少占一个 tick，从任意线程可调用 |
| `UniTask.RunOnThreadPool` | `RunOnThreadPool(Action/Func, ct)` | 续体在池线程；回到 Unity 前要 `SwitchToMainThread` |
| `UniTask.Run` | **不存在** | 带捕获上下文的 Run 不在范围内 |
| `Task.AsUniTask` | `Task.AsNextTask(continueOnMainThread = true)` | 默认回主线程；`false` 留在完成线程 |
| `UniTaskCompletionSource` | `NextTaskCompletionSource` / `<T>`（多个等待方、可重复等待） | 语义对齐；另有池化 `AutoResetNextTaskCompletionSource<T>` 作单次消费的快速路径（`Create()` / 回调可能活过任务时用 `CreateUnpooled()`） |
| `CancellationTokenSource.CancelAfterSlim` | 同名 | 引擎时钟（`DelayType`，默认 `DeltaTime`）而不是 `System.Threading.Timer`；返回可 `Dispose` 的 `CancelAfterSlimHandle`（`struct`，用 `var` 接收避免装箱） |
| `TimeoutController` | 同名 | `CreateWithoutTimeout()` / `Reset(timeout, delayType, timing)` / `Dispose()`；`Reset` 只重启倒计时，`Dispose` 取消并释放 |
| `.SuppressCancellationThrow()` | 同名 | 泛型返回 `(bool IsCanceled, T Result)`；**非泛型返回 `bool`** |
| `.AttachExternalCancellation(ct)` | `.AttachExternalCancellation(ct)`，或同名语义的 `WithCancellation(ct)` | 两个名字转发到同一实现，不可区分 |
| `.Timeout(TimeSpan)` | `Timeout(TimeSpan, PlayerLoopTiming = Update)` | 不接受单独的 `CancellationToken`；UniTask 的 `delayTiming` 在这里是 `PlayerLoopTiming` |
| `.TimeoutWithoutException` | 同名 | 超时不抛 `TimeoutException`：返回 `Succeeded` 的 `(bool IsTimeout, T Result)`（非泛型为 `bool`） |
| `.Forget()` | 同名 | |
| `.Forget(Action<Exception>)` | 同名 | 故障交给回调而不是 `UnobservedTaskException`；取消不算故障，不回调 |
| `.ToCoroutine()` | 同名 | 返回 `IEnumerator`，完成时从 `MoveNext` 重抛故障；提前停止协程不会取消任务 |
| `UnityAsyncExtensions`（`AsyncOperation` 等） | `UnityAsyncExtensions`，同名 | 均有 `WithCancellation(ct)` 变体 |
| `GetCancellationTokenOnDestroy()` | 同名 | |

## 语义差异

`UnityWebRequest` awaiter 在 `isError` 为真时抛出 `UnityWebRequestException`。与 UniTask 的诊断字段相比，
NextTask 提供请求、错误、响应码、URL、响应头以及（仅 `DownloadHandlerBuffer`）的 `Text`；不提供
`Result`、`IsNetworkError` 或 `IsHttpError` 属性，迁移代码如需这些分类应继续读取原始请求。

**0. `IEnumerator.WithCancellation(ct)` 会接管枚举器。** 取消时它调用 `Dispose()`（等价于 Unity 的
`StopCoroutine` 习惯），因此不要把这个枚举器同时交给别处驱动，也不要在取消后再自己 `MoveNext`。
`finally` 保证只对**编译器生成**的状态机成立——手写 `IEnumerator` 实现 `IDisposable` 与否不由你控制，
桥接只在它确实实现 `IDisposable` 时才能 Dispose 它。

**1. `WithCancellation` 不停止源。** 与 UniTask 的 `AttachExternalCancellation` 一样，它只停止**等待**：
接受 token 的源（`Delay`、`WaitUntil` 等）会因 token 自己取消，而不接受 token 的源（如第三方回调式 API）
会继续跑到完成。NextTask 额外保证被放弃的源**不被泄漏**——它被确定性地消费掉。

**2. `Timeout` 默认按墙钟**（`DelayType.Realtime`），而 **UniTask 的默认是游戏时间**（`DelayType.DeltaTime`）：
编辑器暂停或 `Time.timeScale = 0` 时，本项目**仍然**会超时，UniTask 不会。这是本项目唯一一处
与参照实现默认值相反的地方，迁移时要么显式传 `DelayType.DeltaTime`，要么确认墙钟正是想要的语义。
`Delay` 的默认仍是游戏时间。

**3. `WhenAll/WhenAny` 的变长重载走数组路径**，会分配。2/3/4 元强类型重载是零分配（`WhenAll`/`WhenAny`
的 2–4 元实测 0 B/op，`WhenAll<T>` 数组只剩结果数组本身）。UniTask 靠代码生成把 2–15 元都做成零分配，
本项目只在 2–4 元做了这件事——**5 元以上预期分配**。

**4. 没有 `ConfigureAwait`。** 所有续体都在主线程 player loop 上执行，没有可切换的上下文。
`await task.ConfigureAwait(false)` 在这里没有意义，也不提供。

## 不存在的功能

清单只有一份，在 [`README`](../README.md#不做唯一权威清单) 的「不做（唯一权威清单）」一节：
按能力列出范围外的东西、每项的理由，以及哪些是"缺但本轮不做"。这里不复制一份，避免两处漂移
（此前本节与 README 已经不一致）。

## 线程模型

默认在 Unity 主线程：`Initialize()` 记录主线程 id，普通续体由注入的 `PlayerLoopSystem` 在
`Update`/`FixedUpdate`/`PostLateUpdate`/`LastPostLateUpdate` 阶段泵出。离开主线程要显式 hop：

```csharp
await NextTask.SwitchToThreadPool();            // 之后在线程池上继续
var data = HeavyParse(bytes);
await NextTask.SwitchToMainThread();            // 回到 player loop，再碰 Unity API
text.text = data;

await NextTask.RunOnThreadPool(() => File.WriteAllBytes(path, bytes)); // 一段工作交给池
var loaded = await Task.Run(() => Load(path)).AsNextTask();           // BCL Task 默认回主线程
```

- **回调线程就是恢复线程**：在工作线程里调用 `AutoResetNextTaskCompletionSource.TrySetResult`，会让
  `await` 之后的代码在该工作线程继续执行（不会自动回主线程）。要么先 `await NextTask.SwitchToMainThread()`，
  要么用 `Task.AsNextTask()` 的默认主线程续体。
- `SwitchToMainThread` 是纯 awaitable：续体无条件投递到 player loop（不会在调用线程内联），从任意线程调用都安全，
  且**至少占一个 tick**；在主线程调用也一样，这样时序可预测。
- `RunOnThreadPool` / `Task.AsNextTask(continueOnMainThread: false)` 的续体在池线程上；`NextTaskScheduler`、
  `TaskPool`、`TaskTracker` 的读写仍是主线程/线程安全的既有约束。
- `TaskPool` 的结构本身用 CAS 保护、`TaskTracker` 用锁，所以在工作线程创建/归还 hop 的任务是安全的；但
  游戏代码与 Unity API 仍只在主线程。
- 例外：`NextTaskScheduler.UnobservedTaskException` 的上报时机在 player loop 上
  （不是 finalizer 线程，见 `docs/COMPATIBILITY.md`）。

## 分配语义

`实测`（`./scripts/bench.sh`，Release，x64 macOS，`TieredCompilation=false`）：

| 路径 | B/op |
| --- | --- |
| 续体泵 (`runner`)、`Yield`、`NextFrame`、`DelayFrame(1)`、`FromResult` 链 | 0 |
| `WhenAll` 2/3/4 元 | 0 |
| `WhenAny` 2/3/4 元 | 0 |
| 池超限（200k，超过 65536/类上限） | 21.51 |
| 异常路径、已取消 await | 632 / 544 |

只有上表列出的路径能声明零分配。绝对值随机器变化，结论（0 或非 0）稳定。

## 已知限制

- **`WaitForEndOfFrame` 与 Unity 原生是否等价未证实**（`猜测`）。它被实现在 `LastPostLateUpdate`，
  PlayMode 测试只证明"在 Update 之后恢复"，不证明与渲染/呈现的相对顺序一致。
  证实或推翻方式见 `docs/COMPATIBILITY.md`。
- **移动端后台/暂停期间的语义**：`Delay`（默认 `DeltaTime`）不会前进，`Timeout`（默认 `Realtime`）会继续计时并超时；
  后台期间冻结、不会被超时取消，库也不桥接 `OnApplicationPause`。需要“后台即取消”的项目自己接 token；
  详见 `docs/COMPATIBILITY.md` 的“移动端后台 / 暂停期间的等待语义”。
- **IL2CPP 只做了条件编译验证**，不是真机验证。ARM64 与 HybridCLR 均标为待验证。
- **域重载后的任务丢失**属于 Unity 语义（重载会清空所有托管状态），不做恢复。
- `AutoResetNextTaskCompletionSource<T>` 归还池后旧 token 失效；对已消费的任务再取 `Status`
  会抛 `Token version mismatch`，这是刻意的（防止读到别人的状态）。
