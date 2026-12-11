# NextTask 使用指南

> 面向调用方的完整参考。覆盖 `Next.Tasks` 的全部公开接口，并给出可以直接放进 Unity 工程的完整示例。
>
> - 包版本：`com.andycai.nexttask` 0.2.1
> - 最低 Unity 版本：2022.3（需要 C# 9 与 `AsyncMethodBuilderAttribute`）
> - 命名空间：`Next.Tasks`
> - 线程模型：只在 Unity 主线程上运行
>
> 约定：本文用 `实测` 表示已在宿主机测试或 Unity PlayMode 跑过；`推断` 表示从源码追溯得出；`猜测` 表示尚未验证。没有标签的说明属于接口契约。

## 目录

- [1. 安装与最小示例](#1-安装与最小示例)
- [2. 运行模型](#2-运行模型)
- [3. 核心类型](#3-核心类型)
- [4. 编写异步方法](#4-编写异步方法)
- [5. 等待一帧或一段时间](#5-等待一帧或一段时间)
- [6. 等待 Unity 对象](#6-等待-unity-对象)
- [7. 组合任务](#7-组合任务)
- [8. 取消、超时与放弃](#8-取消超时与放弃)
- [9. 手动完成源](#9-手动完成源)
- [10. fire-and-forget 与未观察异常](#10-fire-and-forget-与未观察异常)
- [11. 诊断与调优](#11-诊断与调优)
- [12. 完整示例](#12-完整示例)
- [13. 公共 API 索引](#13-公共-api-索引)
- [14. 常见错误与排查](#14-常见错误与排查)
- [15. 验证与维护](#15-验证与维护)
- [16. 线程与调度](#16-线程与调度)

## 1. 安装与最小示例

### 1.1 安装

包根是 `src/NextTask/Assets/Plugins/NextTask/`，其下就是 `package.json`。三选一：

**Git URL（UPM）**：在 `Packages/manifest.json` 中加入

```json
{
  "dependencies": {
    "com.andycai.nexttask": "https://github.com/andycai/nexttask.git?path=src/NextTask/Assets/Plugins/NextTask"
  }
}
```

**本地路径**：把包根整个目录放进工程的 `Packages/`，或者写

```json
{
  "dependencies": {
    "com.andycai.nexttask": "file:../nexttask/src/NextTask/Assets/Plugins/NextTask"
  }
}
```

**HybridCLR 热更程序集**：直接引用 `NextTask.Runtime` asmdef，不需要 Editor 依赖。

注意：`src/NextTask/` 本身是一个用于跑真实 PlayerLoop 测试的 Unity 工程，**不要**把整个目录拷进 `Packages/`。

安装后可以从 Package Manager 的包详情页导入 **Basic Usage** 样例。样例源码在 `Samples~/BasicUsage/BasicUsageSample.cs`。

### 1.2 最小示例

```csharp
using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;

public sealed class HelloNextTask : MonoBehaviour
{
    private async void Start()
    {
        await NextTask.Delay(TimeSpan.FromSeconds(0.5));
        Debug.Log("half a second later");

        var (a, b) = await NextTask.WhenAll(FetchAsync("a"), FetchAsync("b"));
        Debug.Log($"got {a}, {b}");
    }

    private async NextTask<string> FetchAsync(string value)
    {
        await NextTask.DelayFrame(1);
        return value;
    }
}
```

需要记住三件事：

1. `await` 的续体在主线程的 PlayerLoop 上执行，不涉及线程池。
2. 一个 `NextTask` / `NextTask<T>` 只能被消费一次；池化对象在 `await` 时归还。
3. 不需要手动初始化；Unity 通过 `[RuntimeInitializeOnLoadMethod]` 自动注入 4 个 PlayerLoop 时机。

## 2. 运行模型

### 2.1 主线程与 PlayerLoop

NextTask 不创建自己的线程，也不提供 `ConfigureAwait`（没有可切换的 SynchronizationContext）。库自身的等待/延时续体都由注入的 `PlayerLoopSystem` 在主线程泵出；需要离开主线程时用手写的 hop：`SwitchToThreadPool()` 把后续搬到线程池，`RunOnThreadPool(Action/Func)` 把一段工作交给池，`SwitchToMainThread()` 回到 player loop。详见[线程与调度](#16-线程与调度)。

库注入 4 个时机：

| `PlayerLoopTiming` | 注入位置 | 适合做什么 |
| --- | --- | --- |
| `Update` | `Update` 子系统的**最前面**，早于普通 `MonoBehaviour.Update` | 默认时机；每帧逻辑 |
| `FixedUpdate` | `FixedUpdate` 子系统的**末尾** | 等价协程 `WaitForFixedUpdate`；物理节奏 |
| `PostLateUpdate` | `PostLateUpdate` 的末尾 | LateUpdate 之后的工作 |
| `LastPostLateUpdate` | `PostLateUpdate` 中追加在 `PostLateUpdate` runner 之后 | `WaitForEndOfFrame` 的近似（与呈现顺序是否等价未证实） |

初始化由 `PlayerLoopHelper` 自动完成：库在 `[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]` 阶段取出当前 PlayerLoop 并调用 `PlayerLoopHelper.Initialize(ref loop)`。这段代码在库内部，你不需要自己写。

### PlayerLoop 被替换之后

PlayerLoop 是全局结构，ECS 框架、性能工具或你自己的启动代码都可能调用 `PlayerLoop.SetPlayerLoop(...)`。
替换之后库注入的 runner 就不在 loop 里了：任务照常创建、照常排队，但**再也不会被泵**，也没有异常。
用这三项自助：

```csharp
PlayerLoopHelper.IsInstalled;                          // 四个 runner 是否都还在当前 loop 里
PlayerLoopHelper.IsTimingInstalled(PlayerLoopTiming.Update); // 单个时机的注册状态
PlayerLoopHelper.EnsureInstalled();                    // 失联时重装；健康时返回 false 且不改动
```

`EnsureInstalled()` 复用已有的 runner 实例，所以替换前已经排队的任务不会丢。库**不**自动自愈：
在 loop 被替换之后、调用 `EnsureInstalled()` 之前创建的任务会一直 `Pending`，这是显式契约的一部分。
建议在“可能重建 PlayerLoop”的初始化代码之后调用一次。

三个成员都只允许在主线程调用（它们读写的是 Unity 主线程 API）。如果当前 loop **根本没有**标准 header
（`Update` / `FixedUpdate` / `PostLateUpdate`，例如自定义或裁剪过的 loop），`EnsureInstalled()` 返回
`false` 且不改动任何状态，`LastUnrepairableHeader` 指出缺哪个——这种 loop 无法注入，库不会谎称已修复。
修复成功后，之前在 loop 失联期间排队的未观察异常会被补发一次。

只有在宿主测试、自定义 PlayerLoop 或运行时回调不会触发的环境里，才需要手动调用：

```csharp
var loop = PlayerLoop.GetCurrentPlayerLoop();
PlayerLoopHelper.Initialize(ref loop);
```

`Initialize` 是幂等的：重复调用不会重复注入，也不会丢掉已经排队的任务。`AddAction` / `AddContinuation` 之前必须已经初始化，否则会抛：

```text
InvalidOperationException: Target playerLoopTiming is not injected.
```

### 2.2 线程与域重载

- 所有公开 API 都假定在主线程调用；库不做跨线程同步承诺。
- `TaskPool`、`TaskTracker` 与统计计数都只在主线程读写。
- `NextTaskScheduler.UnobservedTaskException` 的处理器也在 PlayerLoop 上调用，不在 finalizer 线程。
- Unity 域重载会清空托管状态，未完成的任务不会跨域恢复；这是 Unity 的语义，不是库能修复的。

### 2.3 查询当前线程

```csharp
if (PlayerLoopHelper.IsMainThread)
{
    Debug.Log($"main thread id = {PlayerLoopHelper.MainThreadId}");
}
```

## 3. 核心类型

### 3.1 `NextTask` 与 `NextTask<T>`

`NextTask` 是 `readonly struct`，内部只有 `INextTaskSource source` 与 `int token` 两个字段。`NextTask<T>` 额外保存一个结果值，用于 `FromResult` 这类没有 source 的完成任务。

```csharp
NextTask fireAndForget = NextTask.CompletedTask;   // default，已完成
NextTask<int> ready = NextTask.FromResult(42);     // 没有 source，可重复 await
NextTask failed = NextTask.FromException(new InvalidOperationException("boom"));
NextTask canceled = NextTask.FromCanceled(cancellationToken);
```

| 成员 | 说明 |
| --- | --- |
| `NextTask.CompletedTask` | 默认值，已完成；不分配，可重复 `await` |
| `NextTask.FromResult<T>(T value)` | 包装一个立即完成的结果；没有 source |
| `NextTask.FromException(Exception)` | 故障任务；如果异常是 `OperationCanceledException`，状态为 `Canceled` |
| `NextTask.FromException<T>(Exception)` | 同上，带结果类型 |
| `NextTask.FromCanceled(CancellationToken)` | 已取消任务；`await` 抛 `OperationCanceledException` |
| `NextTask.FromCanceled<T>(CancellationToken)` | 同上，带结果类型 |
| `Status` | 当前状态；**池化 source 的任务被消费后读取会抛** `InvalidOperationException` |
| `GetAwaiter()` | 编译器使用；通常不直接调用 |
| `AsAsyncUnitNextTask()` | 把 `NextTask` 转成 `NextTask<AsyncUnit>`；成功完成时立即消费；Faulted/Canceled 会包一层 `AsyncUnitSource`；未完成时与原任务共享 source |
| `AsNextTask()` | 把 `NextTask<T>` 转成 `NextTask`；成功完成时立即消费，丢弃结果；Faulted/Canceled 会包一层 source；未完成时与原任务共享 source |
| `implicit operator NextTask(NextTask<T>)` | 同上，隐式转换 |
| `NextTask(INextTaskSource source, int token)` | 高级用法：从一个 source 与版本 token 构造 |
| `NextTask(T result)`（`NextTask<T>`） | 高级用法：包装一个已完成结果 |
| `NextTask(INextTaskSource<T> source, int token)`（`NextTask<T>`） | 高级用法：从 source 与版本 token 构造 |

`Status` 的四个值：

```csharp
public enum NextTaskStatus
{
    Pending = 0,
    Succeeded = 1,
    Faulted = 2,
    Canceled = 3
}
```

扩展方法：`status.IsCompleted()`、`IsCompletedSuccessfully()`、`IsCanceled()`、`IsFaulted()`。

**单次消费**是最重要的契约：

```csharp
var source = AutoResetNextTaskCompletionSource<int>.Create();
var task = new NextTask<int>(source, source.Version);
source.TrySetResult(1);

var value = task.GetAwaiter().GetResult(); // 1，同时把 source 归还对象池

// 下面两行都会抛 InvalidOperationException: Token version mismatch
// var again = task.GetAwaiter().GetResult();
// var status = task.Status;
```

例外：`NextTask.FromResult`、`NextTask.CompletedTask` 和 `default(NextTask<T>)` 没有 source，可以重复 `await`，每次返回同一个值/default。`FromException` / `FromCanceled` 仍然使用池化 source，只能消费一次。

对**未完成**的任务调用 `GetAwaiter().GetResult()` 会抛 `InvalidOperationException: Not yet completed, NextTask only allows await.`，并且**不会**消费该任务；之后仍然可以正常 `await`。

### 3.2 `NextTaskVoid`

`NextTaskVoid` 是 `async NextTaskVoid` 方法的返回类型，不能 `await`，只能 fire-and-forget：

```csharp
async NextTaskVoid WarmUpAsync()
{
    await NextTask.Yield();
    throw new InvalidOperationException("reported, not swallowed");
}

WarmUpAsync();          // 异常走 NextTaskScheduler.UnobservedTaskException
WarmUpAsync().Forget(); // 语义相同；Forget 只是把意图写清楚
```

`NextTaskVoid.Forget()` 是空方法。真正的异常路由发生在方法 builder 里，不需要额外动作。

### 3.3 `AsyncUnit`

`AsyncUnit` 是没有信息的占位结果，用于把“无返回值”的任务放进需要 `T` 的组合器：

```csharp
var source = AutoResetNextTaskCompletionSource<AsyncUnit>.Create();
var task = new NextTask(source, source.Version);
source.TrySetResult(AsyncUnit.Default);
```

`AsyncUnit.Default` 是唯一的公开成员。

### 3.4 `NextTaskCompletionSource` / `NextTaskCompletionSource<T>`

生产者持有的完成源：**一个任务可以被等待多次**，完成后 `Status` 仍可读。这是回调式 API 需要的形状
（提交后把任务交给任意多个关心方）。

```csharp
readonly NextTaskCompletionSource<Texture2D> load = new NextTaskCompletionSource<Texture2D>();

// 任意多处，各拿独立任务
await load.Task;
await load.Task;

// 生产者（只在真正拿到结果时完成；重复完成返回 false）
load.TrySetResult(texture);
```

与池化源的取舍是刻意相反的：

| | `NextTaskCompletionSource` | `AutoResetNextTaskCompletionSource<T>` |
| --- | --- | --- |
| 多次 await | 支持 | 不支持（第二次抛异常） |
| 完成后读 `Status` | 支持 | 不可靠（实例可能已被重租） |
| 分配 | 两个堆对象（wrapper + 内嵌的 `NextTaskCompletionSource<AsyncUnit>`，后者带未观察取消的终结器；宿主实测 112 B/实例，泛型源 80 B），有人 await 时再加一个 gate | 池化，热路径零分配 |
| 陈旧引用风险 | 无（实例归调用方终身所有） | 有：未退订的回调可能完成下一个租客的任务 |

`TrySetException(OperationCanceledException)` 按**取消**结算（保持原异常实例），`TrySetException` 的重复调用
返回 `false`。一个**从未被 await** 的故障会在终结器里上报到 `NextTaskScheduler.UnobservedTaskException`
（只入队，真正的派发在 player loop 上，终结器线程不碰 Unity API）。

需要零分配、且能保证任务在同一流程内被消费时，用池化源。

### 3.5 自定义 `INextTaskSource`

`INextTaskSource` 是 IValueTaskSource 风格的接口：

```csharp
public interface INextTaskSource
{
    NextTaskStatus GetStatus(int token);
    NextTaskStatus UnsafeGetStatus();
    void OnCompleted(Action<object> continuation, object state, int token);
    void GetResult(int token);
}

public interface INextTaskSource<out T> : INextTaskSource
{
    new T GetResult(int token);
}
```

只有在你需要自己实现池化任务对象时才直接实现它。必须遵守：

- 每次重新租用/重置时递增 `int token`；旧 token 的 `GetResult` / `OnCompleted` 必须抛 `InvalidOperationException`，不能返回脏值。
- 一个 source 只允许一个消费者；`OnCompleted` 第二次注册应抛异常。
- `GetResult` 在未完成时抛异常，且不能重置/归还对象。
- 完成后的 `OnCompleted` 要立即调用 continuation；池化对象不能在未完成时归还。

日常使用请优先用 `AutoResetNextTaskCompletionSource<T>`，不要自己写 source。

## 4. 编写异步方法

### 4.1 返回类型选择

| 写法 | 适用场景 | 异常去向 |
| --- | --- | --- |
| `async NextTask` | 需要被 `await` / 组合的异步方法 | 返回的任务 Faulted，由调用方 `await` 时抛出 |
| `async NextTask<T>` | 需要返回值的异步方法 | 同上 |
| `async NextTaskVoid` | 明确的 fire-and-forget，不需要等待 | `NextTaskScheduler.UnobservedTaskException` |
| `async void` | 只用于 Unity 消息入口（`Start`、`OnEnable` 等） | Unity 的全局异常处理 |

示例：

```csharp
private async NextTask<int> LoadAsync(CancellationToken ct)
{
    await NextTask.Yield(ct);
    return 42;
}
```

`async NextTask` 方法和普通 `async Task` 方法一样，在第一个未完成的 `await` 之前是同步执行的。第一个 `await` 之后的续体回到主线程 PlayerLoop。

### 4.2 异常

`async NextTask` / `async NextTask<T>` 方法里抛出的异常会存进返回的任务：

```csharp
async NextTask FailsAsync()
{
    await NextTask.Yield();
    throw new InvalidOperationException("boom");
}

try
{
    await FailsAsync();
}
catch (InvalidOperationException ex)
{
    Debug.Log(ex.Message);
}
```

`async NextTaskVoid` 和 `async void` 没有调用方可以 `await`，异常分别走 `NextTaskScheduler` 与 Unity 全局处理。

### 4.3 编译器集成

`NextTask`、`NextTask<T>`、`NextTaskVoid` 已经带有 `[AsyncMethodBuilder]`。下面的类型是编译器使用的，**不要直接调用**：

- `Next.Tasks.CompilerServices.AsyncNextTaskMethodBuilder`
- `Next.Tasks.CompilerServices.AsyncNextTaskMethodBuilder<T>`
- `Next.Tasks.CompilerServices.AsyncNextTaskVoidMethodBuilder`

状态机 runner 是池化的。任务完成后会被归还，因此不要保存任务的内部 source，也不要在完成后再 `await` 同一个任务。

### 4.4 不要混用线程

下面这些写法会破坏“续体在主线程”的前提：

```csharp
await Task.Run(() => 1);                 // 续体可能在线程池
await Task.Delay(100).ConfigureAwait(false);
```

`async NextTask` 的 builder 不负责把线程池续体搬回主线程。`AutoResetNextTaskCompletionSource<T>` 也不会自动编组线程：如果在后台线程调用 `TrySetResult`，`await` 的续体就在那个后台线程上执行。需要后台工作时，请先把结果排队，再在主线程（例如你自己的主线程队列或 Unity 的主线程调度器）调用 `TrySetResult`。

## 5. 等待一帧或一段时间

### 5.1 API 一览

| API | 返回 | 语义 |
| --- | --- | --- |
| `NextTask.Yield()` | `YieldAwaitable` | 下一个 `Update`；最快路径，实测 0 B/op |
| `NextTask.Yield(PlayerLoopTiming timing)` | `YieldAwaitable` | 下一个指定时机 |
| `NextTask.Yield(CancellationToken ct)` | `NextTask` | 下一个 `Update`；可取消 |
| `NextTask.Yield(PlayerLoopTiming timing, CancellationToken ct)` | `NextTask` | 下一个指定时机；可取消 |
| `NextTask.NextFrame()` | `NextTask` | 保证下一帧 |
| `NextTask.NextFrame(PlayerLoopTiming timing)` | `NextTask` | 下一帧的指定时机 |
| `NextTask.NextFrame(CancellationToken ct)` | `NextTask` | 保证下一帧；可取消 |
| `NextTask.NextFrame(PlayerLoopTiming timing, CancellationToken ct)` | `NextTask` | 下一帧 + 时机 + 取消 |
| `NextTask.WaitForEndOfFrame()` | `YieldAwaitable` | `LastPostLateUpdate`；`WaitForEndOfFrame` 的近似 |
| `NextTask.WaitForEndOfFrame(CancellationToken ct)` | `NextTask` | 同上；可取消 |
| `NextTask.WaitForFixedUpdate()` | `YieldAwaitable` | 下一个 `FixedUpdate` 末尾；没有取消重载，需要取消时用 `Yield(PlayerLoopTiming.FixedUpdate, ct)` |
| `NextTask.Delay(int millisecondsDelay, bool ignoreTimeScale = false, PlayerLoopTiming delayTiming = Update, CancellationToken cancellationToken = default)` | `NextTask` | 按游戏时间延时 |
| `NextTask.Delay(TimeSpan delayTimeSpan, bool ignoreTimeScale = false, PlayerLoopTiming delayTiming = Update, CancellationToken cancellationToken = default)` | `NextTask` | 按游戏时间延时 |
| `NextTask.Delay(int millisecondsDelay, DelayType delayType, PlayerLoopTiming delayTiming = Update, CancellationToken cancellationToken = default)` | `NextTask` | 显式选择时钟 |
| `NextTask.Delay(TimeSpan delayTimeSpan, DelayType delayType, PlayerLoopTiming delayTiming = Update, CancellationToken cancellationToken = default)` | `NextTask` | 同上 |
| `NextTask.DelayFrame(int delayFrameCount, PlayerLoopTiming delayTiming = Update, CancellationToken cancellationToken = default)` | `NextTask` | 等待若干帧 |
| `NextTask.WaitUntil(Func<bool> predicate, PlayerLoopTiming timing = Update, CancellationToken cancellationToken = default)` | `NextTask` | 每个 tick 轮询谓词 |
| `NextTask.WaitUntil<T>(T state, Func<T, bool> predicate, PlayerLoopTiming timing = Update, CancellationToken cancellationToken = default)` | `NextTask` | 同上，state 重载避免闭包 |
| `NextTask.WaitWhile(Func<bool> predicate, PlayerLoopTiming timing = Update, CancellationToken cancellationToken = default)` | `NextTask` | 谓词为 `true` 时继续等；含 state 重载 |
| `NextTask.WaitUntilValueChanged<T, U>(T target, Func<T, U> monitorFunction, PlayerLoopTiming monitorTiming = Update, IEqualityComparer<U> equalityComparer = null, CancellationToken cancellationToken = default)` | `NextTask<U>` | 创建时采样，值变化时返回新值；`T : class`，销毁的 Unity 对象 → `Canceled` |
| `NextTask.WaitUntilCanceled(CancellationToken cancellationToken, PlayerLoopTiming timing = Update)` | `NextTask` | token 触发时**成功完成** |
| `NextTask.Never(CancellationToken cancellationToken = default)` | `NextTask` | 永不自行完成；token 触发 → `Canceled` |

`YieldAwaitable` 的成员：

| 成员 | 说明 |
| --- | --- |
| `GetAwaiter()` | 编译器使用 |
| `ToNextTask()` | 转成 `NextTask`，方便保存、组合；它使用 `CancellationToken.None`，本身不可取消。需要取消请直接用 `Yield(ct)` |
| `Awaiter.IsCompleted` | 始终为 `false`，所以一定会让出这一帧 |
| `Awaiter.GetResult()` | 空实现 |
| `Awaiter.OnCompleted` / `UnsafeOnCompleted` | 把续体排到指定时机 |

### 5.2 帧与时间语义

- `Delay` 默认使用**游戏时间**（`DelayType.DeltaTime` → `Time.timeAsDouble`）：编辑器暂停或 `Time.timeScale = 0` 时不会前进。`ignoreTimeScale: true` 等价于 `DelayType.UnscaledDeltaTime`；`DelayType.Realtime`（`Time.realtimeSinceStartupAsDouble`）连暂停也不受影响。
- **任何时间等待都比较绝对截止时刻，不累加逐帧 delta。** Unity 把 `Time.deltaTime` 钳到 `Time.maximumDeltaTime`（默认 0.333s），累加式计时因此看不见卡顿：一次 5 秒停顿只能推进 0.333 秒预算，等待会晚到（或永不结束）。
- `Delay` 会跳过创建它的那一帧。因此 `await NextTask.Delay(0)` 至少等到下一帧的 `delayTiming` tick 才完成，而不是同步完成；它可能比 `Yield` 多等一帧（取决于创建时机）。
- `DelayFrame(0)` 等价于 `Yield`（下一个 tick）；`DelayFrame(1)` 跳过创建帧后，在下一帧的第一个匹配 tick 完成。
- `NextFrame` 保证跨过当前帧；它同样跳过创建帧。
- `delayTiming` 只决定**检查/推进的时机**。即使传入 `FixedUpdate`，`Delay` 仍然读所选 `DelayType` 的时钟，而不是 `Time.fixedDeltaTime`。需要严格固定步长时请自己计数，或使用 `DelayFrame` 配合 `FixedUpdate`。
- 负数延时/帧数会抛 `ArgumentOutOfRangeException`。
- 取消在下一个 tick 才被观察到；已取消的 token 创建的任务在创建时仍是 `Pending`。

### 5.3 示例：冷却与倒计时

```csharp
private async NextTask CooldownAsync(CancellationToken ct)
{
    // 受 timeScale 影响的 1.5 秒
    await NextTask.Delay(TimeSpan.FromSeconds(1.5), cancellationToken: ct);
    Debug.Log("skill ready");
}

private async NextTask CountdownAsync(CancellationToken ct)
{
    for (var i = 3; i > 0; i--)
    {
        Debug.Log(i);
        await NextTask.Delay(1000, cancellationToken: ct);
    }
    Debug.Log("go");
}
```

### 5.4 示例：等待条件

```csharp
// 闭包版本：简单，但每次创建会分配一个闭包
await NextTask.WaitUntil(() => player.IsDead);

// state 重载：把状态作为参数传入，避免闭包
await NextTask.WaitUntil(player, p => p.IsDead);

// 谓词异常会让任务 Faulted；取消优先于下一次谓词调用
await NextTask.WaitUntil(() => target != null && target.Health <= 0, cancellationToken: ct);
```

`WaitUntil` 从**下一个 tick** 开始求值，不会在创建时同步调用谓词。`predicate` 为 `null` 会同步抛 `ArgumentNullException`；谓词内部抛出的异常会让任务 Faulted。

等待家族的另外四个成员：

```csharp
await NextTask.WaitWhile(() => isLoading);                  // 谓词为 true 时继续等
await NextTask.WaitUntilCanceled(ct);                       // token 触发时成功完成
var hp = await NextTask.WaitUntilValueChanged(player, p => p.Health);   // 值变化时返回新值
await NextTask.Never(ct);                                   // 永不完成，直到 token 触发（Canceled）
```

- `WaitUntilValueChanged` 在**创建时**采样一次初始值；`monitorFunction` 有异常 → Faulted；目标 Unity 对象被销毁 → `Canceled`；`equalityComparer` 为空时用 `EqualityComparer<U>.Default`。
- `WaitUntilCanceled` 的 token 是**数据**，不是任务的取消源：触发时任务 `Succeeded`，`await` 不抛异常。已取消的 token 立即完成。
- `Never()` 没有 token 时永不完成；带 token 时在 token 触发后变为 `Canceled`。
- `Never(CancellationToken.None)` 不排任何每帧任务：它一次也不轮到，代价为零；
  但 tracker 会一直把它算作 pending，直到进程结束（这类任务本来就没有结束边界）。
- `WaitUntilCanceled()` 拿到不可取消的 token 时等同 `Never()`：永不完成。
- 三者都按 tick 轮询，取消/完成在下一 tick 被观察到。

## 6. 等待 Unity 对象

### 6.1 可等待的 Unity 类型

`UnityAsyncExtensions` 提供这些 `GetAwaiter`：

| 类型 | `await` 的返回值 | 完成方式 |
| --- | --- | --- |
| `AsyncOperation` | 无 | 订阅 `completed` 事件（Unity 2023.1+ 由 Unity 自己提供 `GetAwaiter`） |
| `ResourceRequest` | `UnityEngine.Object`（asset） | 订阅 `completed` 事件 |
| `UnityWebRequestAsyncOperation` | `UnityWebRequest` | 订阅 `completed` 事件 |
| `IEnumerator` | 无 | PlayerLoop 每 tick 驱动；`yield` 的引擎指令按下文语义解释 |
| `CustomYieldInstruction` | 无 | 它本身是 `IEnumerator`，走同一桥接 |

同一份 `IEnumerator` 里 `yield return` 一个 `AsyncOperation`（`Resources.LoadAsync`、
`SceneManager.LoadSceneAsync`、`SendWebRequest()`）也是支持的：桥接每 tick 轮询 `isDone`，
完成后恢复一次。

```csharp
using Next.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;

// AsyncOperation
await SceneManager.LoadSceneAsync("Level01");

// ResourceRequest：await 得到 UnityEngine.Object，需要强转
var asset = await Resources.LoadAsync<Texture2D>("UI/Logo");
var texture = asset as Texture2D;

// UnityWebRequestAsyncOperation：await 得到 UnityWebRequest
var request = UnityWebRequest.Get("https://example.com");
using (request)
{
    var result = await request.SendWebRequest();
    if (result.result == UnityWebRequest.Result.Success)
    {
        Debug.Log(result.downloadHandler.text);
    }
}

// IEnumerator / CustomYieldInstruction
await FadeOutAsync();
await new WaitUntil(() => Input.anyKeyDown);
```

`await UnityWebRequest` 在请求完成且 `isError` 为真时抛出 `UnityWebRequestException`。异常保留原始请求、错误文本、响应码、URL、响应头；只有 `DownloadHandlerBuffer` 会提供 `Text`。成功请求仍返回原始 `UnityWebRequest`。

未观察异常在 PlayerLoop 尚不可用时最多保留最早 1024 条；新异常会被丢弃并累计到
`NextTaskScheduler.DroppedUnobservedCount`，PlayerLoop 恢复后再按顺序发布。

### 6.2 协程 `yield` 的语义

`await IEnumerator` 不是“每帧调用一次 `MoveNext` 并忽略 `Current`”。桥接按 Unity 的协程语义驱动：

- 嵌套协程（`yield return OtherCoroutine()`）会被压栈，子协程先推进；子协程结束的同一 tick 恢复父协程。
- `yield return null` 恰好一帧。
- `WaitForSeconds` 按游戏时钟等待真实时长；时长通过反射读取私有字段 `m_Seconds`。
- `WaitForSecondsRealtime`、`WaitUntil`、`WaitWhile` 等 `CustomYieldInstruction` 每个 tick 轮询 `keepWaiting`。
- `WaitForFixedUpdate` 由池化的固定步节点在 `FixedUpdate` 相位恢复：每个固定步一次（与 Unity 一致），之后的 `yield return null` 回到 `Update`。
- `AsyncOperation`（含 `ResourceRequest`、`UnityWebRequestAsyncOperation`）每 tick 轮询 `isDone`，在 `isDone` 为真后的下一个 tick 恢复一次；`yield` 一个已经完成的操作仍占一个 tick，与 Unity 一样不在 yielding 帧恢复。取消时只放弃等待，**不** `Abort` 操作（操作归调用方所有）。
- 等待固定步期间协程仍挂在 `Update` runner 上做取消看门狗：`timeScale = 0`、暂停或任何没有固定步的时段，取消仍在下一帧生效并执行 `finally`。
- 协程在固定步里结束时，`await` 之后的代码也在 `FixedUpdate` 相位继续（与 Unity 的嵌套协程一致）。
- `WaitForEndOfFrame` 仍在 `Update` 侧近似（至少一个 tick），不承诺“渲染/呈现之后”。
- 无法解释的 `YieldInstruction` 抛 `NotSupportedException`，不会静默当成一帧。注意 `Coroutine`
  （`yield return StartCoroutine(child)` 的返回值）也不在支持范围内：改成 `yield return child`
  或 `await child`，嵌套协程会被驱动。
- 其它无法解释的值按 Unity 的警告行为等待一帧。

PlayMode 下**被断言**的只有"相对关系"，不是绝对帧数：测试用 `Time.captureDeltaTime = 1/60` 固定步长，
断言的是 `NextTask 帧数 == Unity 帧数 + StartOffset`（`StartOffset = 1`），而不是把某个绝对值钉死。
绝对帧数会随 `captureDeltaTime`、起始帧位置和编辑器状态漂移，写成表格就是在维护一个没有守卫的数字。

| 协程体 | 被断言的判据（`EnumeratorSemanticsTests`） |
| --- | --- |
| `null` + 嵌套协程（内部 3×`null`）+ `null` | `ours == unity + 1`，且两侧都 > 3 帧（嵌套没有被折叠成一帧） |
| `WaitForSeconds(0.1)` | `ours == unity + 1`，且 `ours > 2`（真正等到了时长，不是一帧） |
| `CustomYieldInstruction` | `keepWaiting` 每帧被求值一次，直到它为 false |
| `yield return new WaitForEndOfFrame()` | 在**同一帧**的末段恢复，与 `await NextTask.WaitForEndOfFrame()` 的恢复点相同 |
| `yield return new WaitForFixedUpdate()` | 恢复次数与固定步时刻逐个对齐 Unity（误差 < 0.5ms） |
| `yield return someAsyncOperation`（真实 `Resources.LoadAsync`） | 恰好恢复一次，不在 yield 的帧内完成 |

差 1 帧来自**起始偏移**：Unity 在启动协程的那一帧就调用第一次 `MoveNext`，NextTask 在创建后的下一个 tick 才第一次推进。

**未测**：两层嵌套、子协程在第一步就结束、以及 `WaitUntil(已经为 true)` 的帧数——都没有用例体，
所以这里不给数字。要写具体帧数，先补一条用例再写。

### 6.3 协程的取消与所有权

`IEnumerator.WithCancellation(ct)` 会接管枚举器：

```csharp
await FadeOutAsync().WithCancellation(ct);
```

- 取消时从内到外 `Dispose()` 整个嵌套栈；编译器生成的状态机的 `finally` 会执行。
- 取消后不会再调用 `MoveNext`。
- 不要把同一个枚举器同时交给 `StartCoroutine` 和 `WithCancellation`。
- 手写 `IEnumerator` 如果没有实现 `IDisposable`，桥接无法执行它的 `finally`；这是 C# 迭代器的限制，不是库能补齐的。
- 直接 `await enumerator` 没有取消入口；要取消就用 `WithCancellation`。

### 6.4 Unity 对象的取消桥接

```csharp
await SceneManager.LoadSceneAsync("Level01").WithCancellation(ct); // NextTask
var asset = await Resources.LoadAsync<Texture2D>(path).WithCancellation(ct); // NextTask<UnityEngine.Object>
var web = await UnityWebRequest.Get(url).SendWebRequest().WithCancellation(ct); // NextTask<UnityWebRequest>
await FadeOutAsync().WithCancellation(ct); // NextTask，取消时 Dispose 枚举器
```

语义：

- `AsyncOperation` / `ResourceRequest`：每 tick 轮询 `isDone` 与 token；取消时**不会**停止操作，只是放弃等待。已完成的操作先交付结果，不会被同一 tick 的取消丢掉。
- `UnityWebRequestAsyncOperation`：取消时调用 `Abort()`，真正停止传输；已完成的请求不会被 Abort。
- `IEnumerator`：取消优先；在运行下一次 `MoveNext` 之前检查 token，并 `Dispose` 整个栈。
- 这些 `WithCancellation` 都返回包装任务；源任务本身的所有权被转移，不要再单独 await 同一个源。

## 7. 组合任务

`WhenAll` / `WhenAny` 会接管传入的任务：有 source 的子任务只能被组合消费一次。组合创建后，不要再用同一个任务实例做别的操作（单独 `await`、再次组合、`Forget`），否则会得到 `Token version mismatch` 或 `Already continuation registered`。

### 7.1 `WhenAll`

| 重载 | 返回 | 说明 |
| --- | --- | --- |
| `WhenAll<T>(params NextTask<T>[] tasks)` | `NextTask<T[]>` | 等全部完成，结果按输入顺序 |
| `WhenAll<T>(IEnumerable<NextTask<T>> tasks)` | `NextTask<T[]>` | 非数组输入先物化成数组 |
| `WhenAll(params NextTask[] tasks)` | `NextTask` | 等全部完成，无结果 |
| `WhenAll(IEnumerable<NextTask> tasks)` | `NextTask` | 非数组输入先物化成数组 |
| `WhenAll<T1, T2>(...)` | `NextTask<(T1, T2)>` | 异构 2 元 |
| `WhenAll<T1, T2, T3>(...)` | `NextTask<(T1, T2, T3)>` | 异构 3 元 |
| `WhenAll<T1, T2, T3, T4>(...)` | `NextTask<(T1, T2, T3, T4)>` | 异构 4 元 |

```csharp
var (hp, bag) = await NextTask.WhenAll(LoadHpAsync(), LoadBagAsync());
var all = await NextTask.WhenAll(LoadMeshAsync(), LoadTextureAsync(), LoadAudioAsync(), LoadConfigAsync());
var list = await NextTask.WhenAll(dynamicTasks); // NextTask<T[]>

await NextTask.WhenAll(NextTask.NextFrame(), NextTask.Delay(100)); // 无返回值混排
```

- 即使两个任务类型相同，`WhenAll(t1, t2)` 也会优先匹配 2 元异构重载并返回元组；需要数组结果请显式传 `new[] { t1, t2 }`。
- `IEnumerable` 重载在调用时同步物化；枚举器抛出的异常会同步抛给调用方，不会变成 Faulted 任务。
- 异构元组重载只到 4 元；5 元以上请用同构数组或 `IEnumerable`。
- 空输入（空 `params` 数组或空 `IEnumerable`）：有返回值版本返回 `FromResult(Array.Empty<T>())`；无返回值版本返回 `CompletedTask`。
- 结果顺序与输入顺序一致，不按完成顺序。
- 第一个失败/取消的子任务决定组合结果，异常原样传播（不会包成 `AggregateException`）；其余子任务**不会被停止**，它们已经交给组合器。数组重载会在结算后静默消费剩余子任务；固定元数重载已经订阅它们，但失败后不保证消费。无论哪种情况，都**不要**在组合创建后再次 `await` / `Forget` 这些子任务（会抛 `Token version mismatch` 或 `Already continuation registered`），也不要依赖失败后它们的结果。
- 同一个任务实例不能在一次组合里出现两次。固定元数重载可能**同步**抛 `InvalidOperationException: Already continuation registered, can not await twice.`；数组重载会把这个异常变成组合任务的 Faulted。
- 固定元数 `WhenAll` 失败/取消后不保证消费剩余子任务；对 tracker 归零要求高的场景优先用数组重载，或确保每个子任务还有其他消费者。

### 7.2 `WhenAny`

| 重载 | 返回 | 说明 |
| --- | --- | --- |
| `WhenAny(params NextTask[] tasks)` | `NextTask<int>` | 第一个完成的任务下标 |
| `WhenAny(IEnumerable<NextTask> tasks)` | `NextTask<int>` | 非数组输入先物化成数组 |
| `WhenAny<T>(params NextTask<T>[] tasks)` | `NextTask<(int winArgumentIndex, T result)>` | 第一个成功任务的下标与值 |
| `WhenAny<T>(IEnumerable<NextTask<T>> tasks)` | `NextTask<(int winArgumentIndex, T result)>` | 非数组输入先物化成数组 |
| `WhenAny<T1, T2>(...)` | `NextTask<(int winArgumentIndex, T1 result1, T2 result2)>` | 异构 2 元 |
| `WhenAny<T1, T2, T3>(...)` | `NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3)>` | 异构 3 元 |
| `WhenAny<T1, T2, T3, T4>(...)` | `NextTask<(int winArgumentIndex, T1 result1, T2 result2, T3 result3, T4 result4)>` | 异构 4 元 |

```csharp
var (win, result) = await NextTask.WhenAny(new[] { LoadFromCacheAsync(), LoadFromServerAsync() }); // 同构数组
var index = await NextTask.WhenAny(taskA, taskB, taskC);
var (win, r1, r2) = await NextTask.WhenAny(task1, task2); // 只保证获胜者的值
```

类型相同时，`WhenAny(t1, t2)` 也会优先匹配 2 元异构重载并返回 3 元组；需要 `(winArgumentIndex, T)` 请显式传 `new[] { t1, t2 }`。

**异构重载只返回获胜者的值，其他位置是 `default`。** 例如上面的 `r2` 在 `task1` 获胜时是 `default(T2)`，不是 `task2` 的结果。需要所有结果时请用 `WhenAll`，或自己对每个任务单独 `await`。

其余语义：

- 即使两个任务类型相同，`WhenAll(t1, t2)` 也会优先匹配 2 元异构重载并返回元组；需要数组结果请显式传 `new[] { t1, t2 }`。
- `IEnumerable` 重载在调用时同步物化；枚举器抛出的异常会同步抛给调用方，不会变成 Faulted 任务。
- `IEnumerable` 重载在调用时同步物化；枚举器抛出的异常会同步抛出。
- 异构元组重载只到 4 元；5 元以上请用同构数组或 `IEnumerable`。
- 第一个**完成**的任务决定结果：成功则它获胜；故障或取消则组合以该错误结束，不会返回下标。
- 结算后其余任务继续运行；它们完成时会被消费（否则池化实例泄漏），它们的结果与故障默认**不上报**。
  这是 `LoserFaultPolicy.Ignore`，也是默认值与历史行为。需要可见性时改设置：

  ```csharp
  NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Publish; // 故障进 UnobservedTaskException
  NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Count;   // 只计数
  NextTaskScheduler.LoserFaultCount;            // 已观察到的败者故障数
  NextTaskScheduler.LoserCancellationCount;     // 败者取消数
  NextTaskScheduler.LastLoserFaultType;         // 最近一次故障的类型（不分配）
  NextTaskScheduler.ResetLoserCounters();
  ```

  `Ignore` 不计数、不入队、不分配；相对没有诊断的版本，每次败者消费多一次 `GetStatus`（先判状态再消费，
  好让陈旧句柄保持静默）。`Publish` 走
  `NextTaskScheduler.UnobservedTaskException`：在 player loop 上发布，并沿用现有的
  `PropagateOperationCanceledException` 过滤规则。**取消**永远不进故障通道：`OperationCanceledException`
  即使经 `TrySetException` 传入，也被内核归为 Canceled，只计入 `LoserCancellationCount`。
- 空数组会同步抛 `ArgumentException`。
- 同一个任务实例不能在一次 `WhenAny` 里出现两次。

### 7.3 分配语义

以下数字是 Release 实测值（macOS arm64）；除特别标注外来自 `./scripts/bench.sh`。基准带预算，超出即失败；绝对值随机器变化，结论（是否为 0）稳定。

| 路径 | 分配 |
| --- | --- |
| `await NextTask.Yield()` | 0 B/op |
| `WhenAll` 2/3/4 元 | 0 B/op |
| `WhenAny` 2/3/4 元 | 0 B/op |
| 非泛型 `WhenAll` / `WhenAny` 数组 | 0 B/op（复用预分配输入数组；`WhenAll(a,b,c)` 的 params 数组由调用方分配） |
| `WhenAll<T>` 数组 | 40 B/op（`int[3]` 结果数组本身；组合器 0；不含调用方构造的输入数组） |
| `WhenAll<T>(IEnumerable<T>)` | 有分配（非数组输入需要先物化） |
| `AsAsyncUnitNextTask()` | 0 B/op（来自 `Tests.Combine` 的分配断言，不在 `bench.sh` 表中） |
| 异常路径 / 已取消 await | 632 / 544 B/op（仅记录实测值，没有预算） |

有返回值的固定元数 2/3/4 重载是独立的强类型重载，不涉及 `params` 数组；数组行使用调用方复用的预分配数组。若每次调用都写 `new[] { ... }`，或调用无返回值的 `WhenAll(...)` / `WhenAny(...)`（`params` 重载），参数数组由调用方分配。

不要把 `Yield` 的零分配结论推广到所有 API。`IEnumerable` 重载对非数组输入会先物化；结果数组本身也是调用方要的分配。

### 7.4 混合有返回值与无返回值

异构元组重载只接受有返回值的任务。需要把 void 任务混进异构元组时，把 void 任务转成 `AsyncUnit`：

```csharp
var (text, _) = await NextTask.WhenAll(
    LoadTextAsync(),                            // NextTask<string>
    NextTask.Delay(100).AsAsyncUnitNextTask()); // NextTask<AsyncUnit>
```

需要同构数组且不关心结果时，把所有任务转成 void：

```csharp
await NextTask.WhenAll(
    NextTask.Delay(100),
    LoadTextAsync().AsNextTask());
```

## 8. 取消、超时与放弃

### 8.1 标准取消

大多数带 `CancellationToken` 的等待（`Delay` / `Yield` / `DelayFrame` / `WaitUntil`）在每次 PlayerLoop tick 检查 token。已经取消的 token 创建这些任务时不会同步短路；任务先是 `Pending`，下一个 tick 变成 `Canceled`，`await` 抛 `OperationCanceledException`。例外：`IEnumerator.WithCancellation(ct)` 在 token 已取消时会立即 `Dispose` 枚举器并返回一个 `Canceled` 任务；`NextTask.FromCanceled(ct)` 也立即是 `Canceled`。

```csharp
using var cts = new CancellationTokenSource();
cts.CancelAfter(1000); // BCL 定时器；token 线程安全，任务在主线程轮询

await NextTask.Delay(5000, cancellationToken: cts.Token);
```

`CancellationTokenSource.CancelAfter` 与 `NextTask.Timeout`（默认 `DelayType.Realtime`）都按墙钟计时。两者的差别不在时钟，而在**是否真正取消源**：`Timeout` 只是放弃等待并消费源，源本身继续跑；需要真的中止传输时用 `CancelAfter` 加 `WithCancellation`。

### 8.2 对象销毁 token

```csharp
private async void OnEnable()
{
    var ct = this.GetCancellationTokenOnDestroy();

    try
    {
        await NextTask.Delay(5000, cancellationToken: ct);
        await LoadAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        // 对象在等待期间被销毁，正常退出
    }
}
```

- `GetCancellationTokenOnDestroy()` 可以用于 `GameObject` 或 `Component`。
- 同一个对象重复调用返回同一个 token；内部只添加一个 `GameObjectDestroyCanceller` 组件。它只带 `[DisallowMultipleComponent]`，不是隐藏组件，不要手动添加。
- `OnDestroy` 时 token 被取消，并且**保持取消状态**；销毁后再读也不会复活。
- 已销毁对象（Unity 的 fake-null）再取 token 会返回一个共享的已取消 token，不抛异常。真 `null` 仍抛 `ArgumentNullException`。
- 不要手动添加 `GameObjectDestroyCanceller`。

### 8.3 `WithCancellation`：停止等待，不停止源

```csharp
await LoadAsync().WithCancellation(cts.Token);
await NextTask.Delay(5000).WithCancellation(cts.Token);
```

- 如果源在调用时已经完成，直接交付结果，即使 token 同时已取消。
- 否则 token 在下一个 tick 生效：包装任务变成 `Canceled`，`await` 抛携带该 token 的 `OperationCanceledException`。
- 源本身**不会被停止**（除非它自己接收 token）。被放弃的源会通过 `Forget` 路径确定性消费，不会泄漏 tracker。
- 对 `IEnumerator` 和 `UnityWebRequestAsyncOperation`，取消会额外执行 `Dispose` / `Abort`。
- `timing` 参数只存在于 `NextTask` / `NextTask<T>` 的 `WithCancellation` / `Timeout` / `SuppressCancellationThrow`；Unity 对象的 `WithCancellation` 重载没有这个参数，固定按 `Update` 轮询。

### 8.4 `Timeout`：默认按墙钟的预算

```csharp
try
{
    await LoadAsync().Timeout(TimeSpan.FromSeconds(2));
    await SaveAsync().Timeout(2000);
}
catch (TimeoutException)
{
    Debug.Log("too slow");
}
```

- 超时结果是 `Faulted`，异常类型是 `TimeoutException`，不是 `Canceled`。
- 预算默认按**墙钟**（`DelayType.Realtime`）计算：`Time.timeScale = 0` 或编辑器暂停时**仍然**会超时。看门狗在暂停时停止计时就不是看门狗了。需要别的时钟时用 `Timeout(timeout, DelayType.DeltaTime)` / `Timeout(timeout, DelayType.UnscaledDeltaTime)`。
- 比较的是创建时固定下来的绝对截止时刻，不是逐帧累加，所以一次卡顿（`Time.deltaTime` 被钳到 `Time.maximumDeltaTime`）也能正常耗尽预算。
- 源已经完成时，结果优先于超时；同一个 tick 完成也不会被丢弃。
- 超时后源被放弃并消费；它不会收到取消信号，也不会被停止。
- 负的 `TimeSpan` 或负的毫秒数抛 `ArgumentOutOfRangeException`。

需要把超时当作数据而不是异常时，用 `TimeoutWithoutException`：

```csharp
var (timedOut, value) = await LoadAsync().TimeoutWithoutException(TimeSpan.FromSeconds(2));
if (timedOut) { /* 源被放弃；value 是 default */ }
if (await SaveAsync().TimeoutWithoutException(2000)) { /* 非泛型返回 bool */ }
```

- 返回的任务是 `Succeeded`；超时时 `IsTimeout == true`、`Result == default`。
- 源先完成时结果为 `(false, 源的值)`；源的故障照旧抛出。
- 预算、时钟与 `Timeout` 相同（默认 `DelayType.Realtime`），超时后源同样被放弃并消费。

### 8.5 `SuppressCancellationThrow`：取消变成数据

```csharp
var (canceled, value) = await LoadAsync(ct).SuppressCancellationThrow();
if (canceled)
{
    Debug.Log("request was canceled");
}

if (await SaveAsync(ct).SuppressCancellationThrow())
{
    Debug.Log("save was canceled");
}
```

- 泛型返回 `(bool IsCanceled, T Result)`；非泛型返回 `bool`（`true` == 已取消）。
- 返回的任务本身是 `Succeeded`；取消不再是异常。
- 故障不会被吞掉：真正的异常仍然抛出。
- 已取消的源返回 `(true, default)` / `true`。

### 8.6 `Forget`：确定性 fire-and-forget

```csharp
LoadLevelAsync().Forget();          // NextTask
LoadConfigAsync().Forget();         // NextTask<T>，结果被丢弃
```

- 立即注册一个消费 continuation；任务完成时调用 `GetResult`，把池化对象归还。
- 成功：静默丢弃结果。
- 故障：走 `NextTaskScheduler.UnobservedTaskException`；`OperationCanceledException` 默认被过滤。
- 对已经完成的任务调用 `Forget` 会立即消费它。
- 对默认/已完成且没有 source 的任务调用 `Forget` 是 no-op。
- 对池化 source 的任务，`Forget` 两次：第一次还没完成时，第二次注册会抛 `Already continuation registered`；已经消费后再 `Forget` 则抛 `Token version mismatch`。`Forget` 后不要再 `await` 或读 `Status`。`FromResult` / `CompletedTask` 没有 source，`Forget` 是 no-op。
- `Forget(Action<Exception>)` 把故障交给回调而不是 `UnobservedTaskException`；取消不调用回调；回调自身抛出的异常会被发布到 `UnobservedTaskException`。`null` 回调同步抛 `ArgumentNullException`。

### 8.7 引擎时钟的 CTS 超时：`CancelAfterSlim` / `TimeoutController`

BCL 的 `CancellationTokenSource.CancelAfter` 用 `System.Threading.Timer`：不认 `timeScale`，WebGL 上没有线程。
本库提供同一用途的 player-loop 版本：

```csharp
using var cts = new CancellationTokenSource();
var handle = cts.CancelAfterSlim(TimeSpan.FromSeconds(2), DelayType.DeltaTime); // 引擎时钟
// handle.Dispose() 可提前取消这次计划（token 不再被取消）

using var timeout = TimeoutController.CreateWithoutTimeout();
timeout.Reset(2000);                       // 重启同一个倒计时，Token 保持不变
await LoadAsync(timeout.Token);
```

- 默认时钟是 `DelayType.DeltaTime`（与 UniTask 一致；`Timeout` 默认是 `Realtime`）。
- `CancelAfterSlim` 的返回句柄是 `struct`；用 `var` 接收不会装箱，赋给 `IDisposable` 会装箱一次。
- `TimeoutController.Dispose()` 会取消并释放内部 CTS；`Reset` 不会取消 token，只重启截止时刻。已超时或已释放的控制器不能再 `Reset`（分别抛 `InvalidOperationException` / `ObjectDisposedException`）。
- 定时项走池化 `LoopTimer`，到期路径不分配。

### 8.8 协程桥：`ToCoroutine`

```csharp
[UnityTest]
public IEnumerator WaitsForLoad() => NextTask.DelayFrame(2).ToCoroutine();
```

`NextTask` / `NextTask<T>` 的 `ToCoroutine()` 返回 `IEnumerator`，供 `[UnityTest]`、`StartCoroutine` 和
`CustomYieldInstruction` 风格的旧代码使用。任务完成时协程恢复；故障从 `MoveNext()` 重抛。
提前停止协程（`StopCoroutine`）**不会**取消任务——要取消就在启动协程时把 token 传进任务。
首次 `MoveNext()` 时 `ToCoroutine()` 已经在该任务上注册了续体，所以同一实例不能再
`Forget(handler)`（会抛 `Already continuation registered`）。提前停止后任务再抛出的故障会发布到
`NextTaskScheduler.UnobservedTaskException`；要多路观察，就在上游先包一层再各自消费。

### 8.9 统一时序规则

`WithCancellation`、`Timeout`、`SuppressCancellationThrow` 共用同一套赛跑语义：

1. **已有结果优先**：源已完成就交付，不因同一 tick 的取消/超时丢掉结果。
2. 否则取消/超时生效，源被交给 fire-and-forget 路径消费。
3. 取消是 `OperationCanceledException`，携带触发的 token；异常原样传递，不包装。
4. 取消/超时在 PlayerLoop 上轮询，下一个 tick 才观察到（`IEnumerator.WithCancellation` 对创建时已取消的 token 立即返回 `Canceled`，是例外）。

例外：`IEnumerator` 是取消优先，原因是无法预知下一次 `MoveNext` 是否会结束协程，而且取消后不应再运行用户代码。

## 9. 手动完成源

`AutoResetNextTaskCompletionSource<T>` 用于桥接回调式 API：

```csharp
// 回调可能活过任务（事件、旧 SDK 的长期订阅）→ 非池化源：实例不会被复用，陈旧回调只能写自己的死对象。
var source = AutoResetNextTaskCompletionSource<int>.CreateUnpooled();
var task = new NextTask<int>(source, source.Version);

someApi.OnFinished += value => source.TrySetResult(value);
someApi.OnFailed += error => source.TrySetException(error);
someApi.OnCanceled += () => source.TrySetCanceled();

var result = await task;

// 生产者与消费者在同一段流程里、且回调会被解绑时，才用池化源（0 分配）：
var pooled = AutoResetNextTaskCompletionSource<int>.Create();
var pooledTask = new NextTask<int>(pooled, pooled.Version);
onClick += handler;                     // handler 内部调用 pooled.TrySetResult(...)
var value = await pooledTask;
onClick -= handler;                     // 必须解绑：实例马上会被下一个任务租走
```

成员：

| 成员 | 说明 |
| --- | --- |
| `Create()` | 从池中租用一个 source；返回具体类型。消费后回池，实例会被下一个 `Create()` 复用 |
| `CreateUnpooled()` | 每次新建、从不回池；给“回调可能活过任务”的桥接用，代价是一次分配 |
| `CreateFromCanceled(CancellationToken ct, out int token)` | 创建已经取消的 source；返回 `INextTaskSource<T>` |
| `TrySetResult(T result)` | 同一个租约内第一次完成返回 `true`，之后返回 `false`；消费后不要再调用 |
| `TrySetException(Exception exception)` | 同上；`OperationCanceledException` 会表现为 `Canceled` |
| `TrySetCanceled(CancellationToken cancellationToken = default)` | 同上；消费后不要再调用 |
| `Version` | 当前版本 token；构造 `NextTask<T>` 时传入 |
| `GetStatus(int token)` / `UnsafeGetStatus()` | 查询状态；通常不直接调用 |
| `OnCompleted(Action<object>, object, int)` | 手动注册续体；通常不直接调用 |
| `GetResult(int token)` | 消费结果；通常由 `await` 调用 |

规则：

- **只能被一个消费者 await 一次**。`GetResult` 成功后 source 回到池，旧 token 失效。
- 未完成时调用 `GetResult` 会抛 `InvalidOperationException`，且不会消费。
- 消费后不要再使用这个 source 引用；它可能已经被别的调用租走。
- 回调晚到：在 source **被消费前**，晚到的 `TrySetResult` / `TrySetException` / `TrySetCanceled` 返回 `false`，不会覆盖第一次完成。
- 消费后、尚未被重新租用时，陈旧 `TrySet*` 由租约拒绝（返回 `false`），不会把一个“已预完成”的实例交给下一个 `Create()`。
- **一旦实例被重新租走**，你手里的旧引用和新租户就是同一个对象，任何守卫都无法区分二者。所以“回调可能活过任务”时只能用 `CreateUnpooled()`，或用一次性门（`Interlocked.Exchange`）确保回调最多完成一次。
- 不想要结果时用 `Forget`；直接丢掉任务会让池化 source 迟迟不归还，故障也要等 finalizer 才可能上报。

### 9.1 无返回值

```csharp
var source = AutoResetNextTaskCompletionSource<AsyncUnit>.Create();
var task = new NextTask(source, source.Version);
source.TrySetResult(AsyncUnit.Default);
await task;
```

### 9.2 完整回调桥接

```csharp
using System;
using System.Threading;
using Next.Tasks;

public static class CallbackBridge
{
    public static NextTask<T> FromCallback<T>(
        Action<Action<T>, Action<Exception>> start,
        CancellationToken cancellationToken = default)
    {
        var source = AutoResetNextTaskCompletionSource<T>.Create();
        var task = new NextTask<T>(source, source.Version);
        CancellationTokenRegistration registration = default;
        var completed = 0;

        void CompleteResult(T value)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            registration.Dispose();
            source.TrySetResult(value);
        }

        void CompleteError(Exception error)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            registration.Dispose();
            source.TrySetException(error);
        }

        void CompleteCanceled()
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            source.TrySetCanceled(cancellationToken);
        }

        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                registration = cancellationToken.Register(CompleteCanceled);
            }

            start(CompleteResult, CompleteError);
        }
        catch (Exception ex)
        {
            CompleteError(ex);
        }

        return task;
    }
}
```

这个桥接只负责“回调 → 任务”。底层 API 是否真的停止，取决于它是否提供取消入口；`TrySetCanceled` 不会替你停止一个不接收取消的 API。

如果 `start` 的回调不在主线程，`TrySetResult` 会让 `await` 的续体在回调线程执行。请先把结果排到主线程，再完成 source；库不做线程编组。

### 9.3 `CreateFromCanceled`

```csharp
var source = AutoResetNextTaskCompletionSource<int>.CreateFromCanceled(ct, out var token);
var task = new NextTask<int>(source, token);
// await task 抛 OperationCanceledException
```

注意 `CreateFromCanceled` 的返回类型是 `INextTaskSource<T>`，不是具体类；不要继续调用 `TrySetResult`（它不在接口上）。

## 10. fire-and-forget 与未观察异常

### 10.1 四种写法

| 写法 | 异常去向 | 建议 |
| --- | --- | --- |
| `async void` | Unity 全局异常处理 | 只用于 Unity 消息入口 |
| `async NextTaskVoid` | `NextTaskScheduler.UnobservedTaskException` | 明确的 fire-and-forget |
| `NextTask` 被丢弃 | 成功结果被丢弃且池化 source 不会及时归还；故障要等 finalizer 才发现，时机不确定 | 不要这样 |
| `.Forget()` | `NextTaskScheduler.UnobservedTaskException`，确定性消费 | 推荐 |

### 10.2 订阅未观察异常

```csharp
private void OnEnable()
{
    NextTaskScheduler.UnobservedTaskException += OnUnobserved;
}

private void OnDisable()
{
    NextTaskScheduler.UnobservedTaskException -= OnUnobserved;
}

private static void OnUnobserved(Exception ex)
{
    Debug.LogError(ex);
}
```

- 默认没有订阅者时调用 `Debug.LogException`。
- `OperationCanceledException` 默认不上报；把 `NextTaskScheduler.PropagateOperationCanceledException` 设为 `true` 可以改变。
- 发布发生在 PlayerLoop 的 `Update`，不在 finalizer 线程；`PendingUnobservedCount` 是等待发布的异常数。
- `ExceptionHolder` 的 finalizer 也会走同一条路径；但 `Forget` 让时机变成确定的。

### 10.3 `async void` 的安全写法

```csharp
private async void Start()
{
    try
    {
        await RunAsync();
    }
    catch (Exception ex)
    {
        Debug.LogException(ex);
    }
}

private async NextTask RunAsync()
{
    await NextTask.Delay(100);
}
```

`async void` 的异常无法被调用方捕获；在消息入口内部包一层 `try/catch`，或者把逻辑放进 `async NextTask` 再用 `Forget`。

## 11. 诊断与调优

### 11.1 `TaskTracker`

`TaskTracker` 只在 Editor 或定义了 `NEXTTASK_TASK_TRACKING` 的构建里工作；Release Player 里调用点是编译期删除的。

`Count` / `Snapshot()` 统计的是**仍被跟踪、尚未消费**的任务：已完成但还没有 `await` 或 `Forget` 的任务也会计入，因此它不严格等于“Pending 任务数”。

```csharp
TaskTracker.Enabled = true; // 默认 false；Editor 窗口打开时会自动打开
TaskTracker.CaptureStacks = true;
TaskTracker.TimeoutThreshold = TimeSpan.FromSeconds(5); // 默认 TimeSpan.Zero（关闭超时标记）

Debug.Log(TaskTracker.Count);
Debug.Log(TaskTracker.TimedOutCount);

foreach (var entry in TaskTracker.Snapshot())
{
    Debug.Log($"{entry.Type}#{entry.TrackingId} pending {entry.PendingFor.TotalSeconds:F1}s");
    if (entry.IsTimedOut && entry.StackTrace != null)
    {
        Debug.Log(entry.StackTrace);
    }
}

Debug.Log(TaskTracker.DescribePending()); // "Type#id, Type#id"
TaskTracker.Clear();                      // 只清登记，不影响任务
```

`Entry` 的公开成员：`Source`（`WeakReference`）、`Type`、`TrackingId`、`AddTime`、`StackTrace`、`PendingFor`、`IsTimedOut`。

`TrackActiveTask` / `RemoveTracking` 是公开的底层入口，通常由库内部调用；`skipFrame` 目前不参与行为。

Editor 菜单：`Window/NextTask/Task Tracker`。窗口打开期间自动启用跟踪，显示 tracked 任务、状态、挂起时长；`GC.Collect` 按钮用于触发 finalizer 路径的排查。

### 11.2 PlayerLoop 统计

```csharp
PlayerLoopHelper.TrackStatistics = true;

foreach (var stats in PlayerLoopHelper.GetStatistics())
{
    Debug.Log($"{stats.Timing}: pending={stats.PendingCount} " +
              $"added={stats.TotalAdded} runs={stats.TotalRuns} " +
              $"items={stats.TotalItemsRun} peak={stats.PeakItemsInRun}");
}
```

`GetStatistics()` 在初始化后返回按 `PlayerLoopTiming` 枚举顺序排列的 4 项；未初始化时返回空数组。`PendingCount` 是实时队列长度，始终可用；`TotalAdded` / `TotalRuns` / `TotalItemsRun` / `PeakItemsInRun` 只在 `TrackStatistics = true` 时累加，关闭后保留已有值、不再更新。

`TimingStatistics` 的字段：`Timing`、`PendingCount`（队列中等待下一轮的数量，不含正在运行的项）、`TotalAdded`、`TotalRuns`、`TotalItemsRun`、`PeakItemsInRun`。

### 11.3 对象池

```csharp
TaskPool.GetMaxPoolSize();      // 每个池类型默认 65536
TaskPool.SetMaxPoolSize(4096);  // 启动时按项目调小
TaskPool.PooledCount;           // 所有池类型当前保留的实例总数
TaskPool.PoolTypeCount;         // 已使用的池类型数
TaskPool.ClearAll();            // 丢弃所有保留实例；活跃租借不受影响
```

`SetMaxPoolSize` 传负值会抛 `ArgumentOutOfRangeException`。它只影响之后的 `TryPush`；已经保留的实例不会立即被裁掉。超限时新完成的实例不会入池，会正常被 GC。

`TaskPool<T>` 是给库内和自定义池化类型使用的底层结构，不会自动注册到 `TaskPool.ClearAll()` 的全局清理列表；全局统计与清理只覆盖库内部注册的池。`PooledDelegate<T>`（Unity awaiter 的 continuation 桥）**已注册**，所以 `PooledCount` / `ClearAll` 覆盖它。自己写的池化类型要进全局统计，同样需要在首次使用时调用 `TaskPool.RegisterPool`。

高级用法：`TaskPool<T>` + `ITaskPoolNode<T>` 可以给自己的池化类型复用同一套有界池：

```csharp
public sealed class MyPooledNode : ITaskPoolNode<MyPooledNode>
{
    private MyPooledNode next;
    public ref MyPooledNode NextNode => ref next;

    public static TaskPool<MyPooledNode> Pool; // 可变 struct：不要用 readonly 字段
}
```

### 11.4 自定义 PlayerLoop 项

```csharp
private sealed class CountdownItem : IPlayerLoopItem
{
    private int remaining;

    public CountdownItem(int frames) => remaining = frames;

    public bool MoveNext()
    {
        if (--remaining > 0) return true;
        Debug.Log("countdown done");
        return false;
    }
}

PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, new CountdownItem(3));
PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, () => Debug.Log("next tick"));
```

`MoveNext` 返回 `true` 表示下一轮继续，`false` 表示结束。抛出的异常会被 runner 捕获并 `Debug.LogException`，该项被丢弃。这些 API 仍然只在主线程使用。

## 12. 完整示例

下面的示例按 Unity 2022.3 的 API 编写，可以直接作为 `MonoBehaviour` 脚本使用。

### 12.1 场景流程：延时、加载、组合、销毁取消

```csharp
using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;

public sealed class GameFlowController : MonoBehaviour
{
    [SerializeField] private float introSeconds = 1.0f;
    [SerializeField] private string sceneName = "Level01";

    private CancellationTokenSource restartCts;

    private void Start()
    {
        restartCts = new CancellationTokenSource();
        RunAsync(restartCts.Token).Forget();
    }

    private void OnDestroy()
    {
        restartCts.Cancel();
        restartCts.Dispose();
        restartCts = null;
    }

    private async NextTask RunAsync(CancellationToken ct)
    {
        try
        {
            await NextTask.Delay(TimeSpan.FromSeconds(introSeconds), cancellationToken: ct);
            await SceneManager.LoadSceneAsync(sceneName).WithCancellation(ct);
            await WarmUpAsync(ct);
            Debug.Log("game flow ready");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 对象销毁或流程被重启，正常退出
        }
    }

    private async NextTask WarmUpAsync(CancellationToken ct)
    {
        var (texture, audio) = await NextTask.WhenAll(
            LoadTextureAsync("UI/Logo", ct),
            LoadAudioAsync("Audio/Theme", ct));

        Debug.Log($"loaded {texture}, {audio}");
    }

    private async NextTask<Texture2D> LoadTextureAsync(string path, CancellationToken ct)
    {
        var asset = await Resources.LoadAsync<Texture2D>(path).WithCancellation(ct);
        return asset as Texture2D;
    }

    private async NextTask<AudioClip> LoadAudioAsync(string path, CancellationToken ct)
    {
        var asset = await Resources.LoadAsync<AudioClip>(path).WithCancellation(ct);
        return asset as AudioClip;
    }
}
```

### 12.2 网络请求：取消、超时与错误检查

```csharp
using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;
using UnityEngine.Networking;

public sealed class HttpRequestController : MonoBehaviour
{
    private CancellationTokenSource requestCts;

    private async void Start()
    {
        requestCts = new CancellationTokenSource();

        var text = await FetchTextAsync("https://example.com", requestCts.Token);
        if (text != null)
        {
            Debug.Log(text.Substring(0, Math.Min(120, text.Length)));
        }
    }

    private void OnDestroy()
    {
        requestCts?.Cancel();
        requestCts?.Dispose();
        requestCts = null;
    }

    private async NextTask<string> FetchTextAsync(string url, CancellationToken ct)
    {
        try
        {
            using (var request = UnityWebRequest.Get(url))
            {
                // Timeout 默认按墙钟；超时后请求会被放弃（不会收到取消信号）。
                // 如果要超时时真正 Abort，请用 CancelAfter + WithCancellation。
                var result = await request.SendWebRequest()
                    .WithCancellation(ct)
                    .Timeout(TimeSpan.FromSeconds(5));

                if (result.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning($"request failed: {result.error}");
                    return null;
                }

                return result.downloadHandler.text;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (TimeoutException)
        {
            Debug.LogWarning("request timed out");
            return null;
        }
    }
}
```

如果希望超时真的停止传输，用墙钟方案：

```csharp
using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
var result = await request.SendWebRequest().WithCancellation(timeoutCts.Token);
```

### 12.3 回调桥接：把旧 API 包成 `NextTask`

```csharp
using System;
using System.Threading;
using Next.Tasks;

public static class CallbackBridge
{
    public static NextTask<T> FromCallback<T>(
        Action<Action<T>, Action<Exception>> start,
        CancellationToken cancellationToken = default)
    {
        var source = AutoResetNextTaskCompletionSource<T>.Create();
        var task = new NextTask<T>(source, source.Version);
        CancellationTokenRegistration registration = default;
        var completed = 0;

        void CompleteResult(T value)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            registration.Dispose();
            source.TrySetResult(value);
        }

        void CompleteError(Exception error)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            registration.Dispose();
            source.TrySetException(error);
        }

        void CompleteCanceled()
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            source.TrySetCanceled(cancellationToken);
        }

        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                registration = cancellationToken.Register(CompleteCanceled);
            }

            start(CompleteResult, CompleteError);
        }
        catch (Exception ex)
        {
            CompleteError(ex);
        }

        return task;
    }
}
```

使用：

```csharp
var value = await CallbackBridge.FromCallback<int>(
    (onSuccess, onError) => LegacyApi.Load(onSuccess, onError),
    ct);
```

### 12.4 诊断开关

```csharp
using System;
using Next.Tasks;
using UnityEngine;

public static class NextTaskDiagnostics
{
    public static void EnableTracking()
    {
        TaskTracker.Enabled = true;
        TaskTracker.CaptureStacks = true;
        TaskTracker.TimeoutThreshold = TimeSpan.FromSeconds(2);
    }

    public static void DumpPending()
    {
        foreach (var entry in TaskTracker.Snapshot())
        {
            Debug.Log($"{entry.Type}#{entry.TrackingId} {entry.PendingFor.TotalSeconds:F1}s");
        }
    }

    public static void TrimPools()
    {
        TaskPool.SetMaxPoolSize(4096);
        TaskPool.ClearAll();
    }

    public static void EnableStatistics()
    {
        PlayerLoopHelper.TrackStatistics = true;

        foreach (var stats in PlayerLoopHelper.GetStatistics())
        {
            Debug.Log($"{stats.Timing}: pending={stats.PendingCount}, " +
                      $"added={stats.TotalAdded}, runs={stats.TotalRuns}, " +
                      $"items={stats.TotalItemsRun}, peak={stats.PeakItemsInRun}");
        }
    }
}
```

## 13. 公共 API 索引

> `NextTaskCompletionSourceCore<T>`、`LoopPromise`、`ExceptionHolder`、组合器内部类型等是 `internal` 实现，不属于公开 API，因此不在下面的索引中。

### 13.1 `NextTask`

构造与状态：`NextTask(INextTaskSource source, int token)`、`Status`、`CompletedTask`。

转换：`AsAsyncUnitNextTask()`、`GetAwaiter()`。

工厂：`FromResult<T>(T)`、`FromException(Exception)`、`FromException<T>(Exception)`、`FromCanceled(CancellationToken)`、`FromCanceled<T>(CancellationToken)`。

等待与延时：

- `Yield()`、`Yield(PlayerLoopTiming)`、`Yield(CancellationToken)`、`Yield(PlayerLoopTiming, CancellationToken)`
- `NextFrame()`、`NextFrame(PlayerLoopTiming)`、`NextFrame(CancellationToken)`、`NextFrame(PlayerLoopTiming, CancellationToken)`
- `WaitForEndOfFrame()`、`WaitForEndOfFrame(CancellationToken)`
- `WaitForFixedUpdate()`
- `Delay(int, bool, PlayerLoopTiming, CancellationToken)`、`Delay(TimeSpan, bool, PlayerLoopTiming, CancellationToken)`
- `Delay(int, DelayType, PlayerLoopTiming, CancellationToken)`、`Delay(TimeSpan, DelayType, PlayerLoopTiming, CancellationToken)`
- `DelayFrame(int, PlayerLoopTiming, CancellationToken)`
- `WaitUntil(Func<bool>, PlayerLoopTiming, CancellationToken)`
- `WaitUntil<T>(T, Func<T, bool>, PlayerLoopTiming, CancellationToken)`
- `SwitchToMainThread(PlayerLoopTiming = Update, CancellationToken = default)` → `SwitchToMainThreadAwaitable`（纯 awaitable，不分配 source）
- `SwitchToThreadPool()`、`RunOnThreadPool(Action, CancellationToken = default)`、`RunOnThreadPool<T>(Func<T>, CancellationToken = default)`

组合：

- `WhenAll<T>(params NextTask<T>[])`、`WhenAll<T>(IEnumerable<NextTask<T>>)`
- `WhenAll(params NextTask[])`、`WhenAll(IEnumerable<NextTask>)`
- `WhenAll<T1, T2>(...)`、`WhenAll<T1, T2, T3>(...)`、`WhenAll<T1, T2, T3, T4>(...)`
- `WhenAny(params NextTask[])`、`WhenAny(IEnumerable<NextTask>)`
- `WhenAny<T>(params NextTask<T>[])`、`WhenAny<T>(IEnumerable<NextTask<T>>)`
- `WhenAny<T1, T2>(...)`、`WhenAny<T1, T2, T3>(...)`、`WhenAny<T1, T2, T3, T4>(...)`

取消与放弃：`WithCancellation(CancellationToken, PlayerLoopTiming = Update)`、`Timeout(TimeSpan, PlayerLoopTiming = Update)`、`Timeout(TimeSpan, DelayType, PlayerLoopTiming = Update)`、`Timeout(int, PlayerLoopTiming = Update)`、`Timeout(int, DelayType, PlayerLoopTiming = Update)`、`SuppressCancellationThrow(PlayerLoopTiming = Update)`、`Forget()`。
- `DelayType`：`DeltaTime`（缩放游戏时间，默认）、`UnscaledDeltaTime`（不受 `timeScale` 影响）、`Realtime`（墙钟）。

嵌套 `NextTask.Awaiter`：`Awaiter(in NextTask)`、`IsCompleted`、`GetResult()`、`OnCompleted(Action)`、`UnsafeOnCompleted(Action)`、`SourceOnCompleted(Action<object>, object)`。

### 13.2 `NextTask<T>`

构造：`NextTask(T result)`、`NextTask(INextTaskSource<T> source, int token)`。

成员：`Status`、`GetAwaiter()`、`AsNextTask()`、`implicit operator NextTask(NextTask<T>)`。

取消与放弃：`WithCancellation(...)`、`Timeout(...)`（`TimeSpan` / `int`）、`SuppressCancellationThrow(...)`、`Forget()`。

嵌套 `NextTask<T>.Awaiter`：`Awaiter(in NextTask<T>)`、`IsCompleted`、`T GetResult()`、`OnCompleted(Action)`、`UnsafeOnCompleted(Action)`、`SourceOnCompleted(Action<object>, object)`。

### 13.3 其他运行时类型

| 类型 | 公开成员 |
| --- | --- |
| `NextTaskVoid` | `Forget()` |
| `NextTaskStatus` | `Pending`、`Succeeded`、`Faulted`、`Canceled` |
| `NextTaskStatusExtensions` | `IsCompleted(this NextTaskStatus)`、`IsCompletedSuccessfully(...)`、`IsCanceled(...)`、`IsFaulted(...)` |
| `AsyncUnit` | `Default` |
| `INextTaskSource` | `GetStatus(int)`、`UnsafeGetStatus()`、`OnCompleted(Action<object>, object, int)`、`GetResult(int)` |
| `INextTaskSource<T>` | `new T GetResult(int)` |
| `NextTaskScheduler` | `UnobservedTaskException` 事件、`PropagateOperationCanceledException` 字段、`PendingUnobservedCount`、`DroppedUnobservedCount`、`LoserFaultPolicy`、`LoserFaultCount`、`LoserCancellationCount`、`LastLoserFaultType`、`ResetLoserCounters()` |
| `UnityWebRequestException` | `UnityWebRequest`、`Error`、`ResponseCode`、`Url`、`ResponseHeaders`、`Text`（仅 `DownloadHandlerBuffer`） |
| `LoserFaultPolicy` | `Ignore`（默认）、`Count`、`Publish` |
| `AutoResetNextTaskCompletionSource<T>` | `Create()`、`CreateUnpooled()`、`CreateFromCanceled(CancellationToken, out int)`、`TrySetResult(T)`、`TrySetException(Exception)`、`TrySetCanceled(CancellationToken = default)`、`Version`、`GetStatus(int)`、`UnsafeGetStatus()`、`OnCompleted(...)`、`GetResult(int)`、`NextNode` |
| `TaskPool` | `SetMaxPoolSize(int)`、`GetMaxPoolSize()`、`PooledCount`、`PoolTypeCount`、`ClearAll()` |
| `TaskPool<T>` | `Size`、`Clear()`、`TryPop(out T)`、`TryPush(T)`；自行持有可变字段，不要放在 `readonly` 字段里调用 |
| `ITaskPoolNode<T>` | `ref T NextNode { get; }` |
| `PlayerLoopTiming` | `Update`、`FixedUpdate`、`PostLateUpdate`、`LastPostLateUpdate` |
| `IPlayerLoopItem` | `bool MoveNext()` |
| `PlayerLoopHelper` | `MainThreadId`、`IsMainThread`、`TrackStatistics`、`GetStatistics()`、`IsInstalled`、`IsTimingInstalled(PlayerLoopTiming)`、`EnsureInstalled()`、`Initialize(ref PlayerLoopSystem)`、`AddAction(PlayerLoopTiming, IPlayerLoopItem)`、`AddContinuation(PlayerLoopTiming, Action)` |
| `PlayerLoopHelper.TimingStatistics` | `TimingStatistics(...)` 构造函数、`Timing`、`PendingCount`、`TotalAdded`、`TotalRuns`、`TotalItemsRun`、`PeakItemsInRun` |
| `TaskInteropExtensions` | `AsNextTask(this Task, bool continueOnMainThread = true)`、`AsNextTask<T>(this Task<T>, bool = true)`；反向 `AsTask()` 在 `NextTask` 上 |
| `SwitchToMainThreadAwaitable` | `SwitchToMainThreadAwaitable(PlayerLoopTiming, CancellationToken)`（通常由 `NextTask.SwitchToMainThread` 返回）、`GetAwaiter()`；嵌套 `Awaiter`：`IsCompleted`（恒 false）、`GetResult()`（取消时在**主线程**抛 OCE）、`OnCompleted(Action)`、`UnsafeOnCompleted(Action)` |
| `SwitchToThreadPoolAwaitable` | `GetAwaiter()`；嵌套 `Awaiter`：`IsCompleted`、`GetResult()`、`OnCompleted(Action)`、`UnsafeOnCompleted(Action)` |
| `NextTaskLoopRunners` | 嵌套空结构体：`NextTaskLoopRunnerUpdate`、`NextTaskLoopRunnerYieldUpdate`、`NextTaskLoopRunnerFixedUpdate`、`NextTaskLoopRunnerYieldFixedUpdate`、`NextTaskLoopRunnerPostLateUpdate`、`NextTaskLoopRunnerYieldPostLateUpdate`、`NextTaskLoopRunnerLastPostLateUpdate`、`NextTaskLoopRunnerLastYieldPostLateUpdate`；`Yield*` 变体当前未注入，仅保留为标记类型 |
| `YieldAwaitable` | `YieldAwaitable(PlayerLoopTiming)`、`GetAwaiter()`、`ToNextTask()`；嵌套 `Awaiter`：`Awaiter(PlayerLoopTiming)`、`IsCompleted`、`GetResult()`、`OnCompleted(Action)`、`UnsafeOnCompleted(Action)` |
| `UnityAsyncExtensions` | `GetAwaiter(AsyncOperation)`、`GetAwaiter(ResourceRequest)`、`GetAwaiter(UnityWebRequestAsyncOperation)`、`GetAwaiter(IEnumerator)`；四个 `WithCancellation(...)` 重载 |
| `AsyncOperationAwaiter` / `ResourceRequestAwaiter` / `UnityWebRequestAsyncOperationAwaiter` | 各自的构造函数、`IsCompleted`、`GetResult()`、`OnCompleted(Action)`、`UnsafeOnCompleted(Action)`；通常只通过 `await` 使用 |
| `CancellationTokenExtensions` | `GetCancellationTokenOnDestroy(this GameObject)`、`GetCancellationTokenOnDestroy(this Component)` |
| `GameObjectDestroyCanceller` | 自动添加的组件（public，但不要手动添加） |
| `TaskTracker` | `Enabled`、`CaptureStacks`、`TimeoutThreshold`、`Count`、`TimedOutCount`、`TrackActiveTask(INextTaskSource, int)`、`RemoveTracking(INextTaskSource)`、`Snapshot()`、`DescribePending()`、`Clear()` |
| `TaskTracker.Entry` | `Entry(WeakReference, string, int, DateTime, string)` 构造函数、`Source`、`Type`、`TrackingId`、`AddTime`、`StackTrace`、`PendingFor`、`IsTimedOut` |
| `CompilerServices.AsyncNextTaskMethodBuilder` | `Create()`、`Task`、`SetResult()`、`SetException(Exception)`、`AwaitOnCompleted(...)`、`AwaitUnsafeOnCompleted(...)`、`Start(...)`、`SetStateMachine(...)`；编译器使用 |
| `CompilerServices.AsyncNextTaskMethodBuilder<T>` | 同上，`SetResult(T)`、`Task` 为 `NextTask<T>`；编译器使用 |
| `CompilerServices.AsyncNextTaskVoidMethodBuilder` | 同上，`Task` 为 `NextTaskVoid`；编译器使用 |
| `Next.Tasks.Editor.TaskTrackerWindow` | Editor 窗口；菜单 `Window/NextTask/Task Tracker` |

## 14. 常见错误与排查

| 现象 | 原因 | 处理 |
| --- | --- | --- |
| `Target playerLoopTiming is not injected` | 没有初始化 PlayerLoop，或在不支持的环境里调用 `AddAction` | 在 Unity 中通常自动初始化；宿主/自定义循环调用 `PlayerLoopHelper.Initialize(ref loop)` |
| `Not yet completed, NextTask only allows await.` | 对未完成任务调用 `GetAwaiter().GetResult()` | 用 `await`；不要阻塞等待 |
| `Token version mismatch, can not await twice or use after completion.` | 二次 `await`、`await` 后读 `Status`、二次 `Forget`（已消费）、复用已消费的 source | 每个任务只消费一次；需要结果就先保存 |
| `Already continuation registered, can not await twice.` | 同一个未完成任务被 `await` 两次、二次 `Forget`（仍在 pending），或在组合里出现两次 | 拆成两个任务；不要重复使用同一个实例 |
| `TimeoutException` | `Timeout` 预算耗尽 | 默认墙钟，暂停也会触发；要游戏时间语义传 `DelayType.DeltaTime`。需要真正中止源时用 `CancelAfter` + `WithCancellation` |
| `OperationCanceledException` | token 取消或销毁 token 触发 | 正常路径可捕获；需要数据化时用 `SuppressCancellationThrow` |
| `NotSupportedException: NextTask cannot drive the yield instruction ...` | 协程 `yield` 了桥接不认识的 `YieldInstruction` | 改用 `NextTask.Delay` / `WaitUntil`，或 yield `CustomYieldInstruction` |
| `Cannot read WaitForSeconds.m_Seconds` | IL2CPP 裁剪或字段改名 | 用 `NextTask.Delay(seconds)` 替代 `yield return new WaitForSeconds(...)` |
| `MissingReferenceException` | 访问了已销毁的组件 | 用 `GetCancellationTokenOnDestroy()` 提前取消；先判 `(object)obj == null` 再判 `obj == null` |
| `async void` 的异常没有进 `UnobservedTaskException` | `async void` 走 Unity 全局处理 | 改为 `async NextTask` + `Forget`，或在入口内 `try/catch` |
| `TaskTracker.Count` 一直是 0 | `TaskTracker.Enabled` 默认 false | 打开 Editor 窗口或手动 `TaskTracker.Enabled = true` |
| 任务一直 `Pending`，`Delay` 不走 | `Time.timeScale = 0`、编辑器暂停，或 `delayTiming` 没有被泵 | 用 `ignoreTimeScale: true`；检查 PlayerLoop 是否注入 |
| `WhenAny` 的非获胜结果不是预期值 | 异构 `WhenAny` 只返回获胜者的值 | 用 `WhenAll`，或分别 `await` 每个任务 |

## 15. 验证与维护

本文的语义以源码和以下命令为准：

```bash
./scripts/verify.sh            # 宿主行为测试（含 tracker 真断言一趟）
./scripts/verify.sh il2cpp     # 追加 ENABLE_IL2CPP 条件编译分支
./scripts/bench.sh             # 分配与耗时基准
./scripts/unity-tests.sh       # 真实 Unity EditMode + PlayMode（需编辑器与 license）
```

平台验证矩阵见 [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md)；从 UniTask 迁移的差异见 [`docs/MIGRATION.md`](docs/MIGRATION.md)；发版流程见 [`docs/RELEASING.md`](docs/RELEASING.md)。

当公共 API 变化时，请同步更新本文件的「公共 API 索引」与对应章节；示例应保持可编译，至少覆盖 `Samples~/BasicUsage` 之外的主要路径。

## 16. 线程与调度

默认模型仍是主线程：普通 `await` 由 player loop 泵出。离开主线程要显式 hop，回来也要显式 hop。

```csharp
async NextTask<string> LoadTextAsync(string path)
{
    // 解析放到池上；不要在池线程里碰 Unity API。
    await NextTask.SwitchToThreadPool();
    var text = ExpensiveParse(File.ReadAllText(path));

    // 回到 player loop 再更新 UI。
    await NextTask.SwitchToMainThread();
    label.text = text;
    return text;
}

// 一段工作交给池，值/异常原样回来；续体在池线程。
var bytes = await NextTask.RunOnThreadPool(() => Compress(payload));

// BCL Task 桥：默认把续体投回主线程；false 留在完成线程。
var data = await Task.Run(() => Load(path)).AsNextTask();
var parsed = await Task.Run(() => Parse(path)).AsNextTask(continueOnMainThread: false);
```

| API | 返回 | 续体线程 |
| --- | --- | --- |
| `SwitchToMainThreadAwaitable` | 由 `NextTask.SwitchToMainThread(timing, ct)` 返回 | Unity 主线程（纯 awaitable，续体无条件投递；至少一个 tick；任意线程可调用） |
| `NextTask.SwitchToThreadPool()` | awaitable | 线程池（`ThreadPool.QueueUserWorkItem`） |
| `NextTask.RunOnThreadPool(Action/Func, ct)` | `NextTask` / `NextTask<T>` | 完成线程（池）；已取消的 token 在开始前跳过动作 |
| `Task.AsNextTask(continueOnMainThread = true)` | `NextTask` / `NextTask<T>` | 默认主线程；`false` 留在完成线程 |
| `NextTask.AsTask()` / `NextTask<T>.AsTask()` | `Task` / `Task<T>` | 交给 BCL 调度（每次分配一个 `TaskCompletionSource`，不是零分配路径；取消 → `TaskStatus.Canceled`） |

规则：

- **在池线程上不要碰 Unity API**；回来用 `SwitchToMainThread`。
- `SwitchToMainThread` 在主线程调用也会排到下一个 tick（可预测优先）；取消在 tick 上由 `GetResult` 抛 `OperationCanceledException`（异常在主线程上出现），和 `Delay` 一样不在创建时同步短路。
- `RunOnThreadPool` 的取消只在动作开始前生效；开始后无法停止，结果照常完成。
- 线程 hop 不是零分配路径：每个 hop 有一个池化的状态对象，`RunOnThreadPool` 还有一次闭包分配。它不该出现在每帧热路径上。
- `AutoResetNextTaskCompletionSource` 从工作线程完成时，续体就在该线程执行（见 MIGRATION 的线程模型）；需要回主线程就用 `SwitchToMainThread` 或 `AsNextTask`。
