# NextTask

参考 [UniTask](https://github.com/Cysharp/UniTask) 的自研最小可行零分配 async/await 库（两周 spike 范围）。命名空间 `Next.Tasks`，类型名统一 `NextTask*`。目录结构对齐 UniTask 源码：`src/NextTask/Assets/Plugins/NextTask/`（UPM 本地包，`package.json` 在插件目录内）。

## 范围（做什么）

| 模块 | 文件 | 说明 |
|---|---|---|
| 核心类型 | `Runtime/NextTaskSource.cs` | `INextTaskSource`（IValueTaskSource 模式 + version token）、`NextTaskCompletionSourceCore<T>`、`NextTaskScheduler`（未观察异常兜底）、`AsyncUnit`、`TaskPool`、`LoopPromise` 池化基类、`AutoResetNextTaskCompletionSource<T>` |
| 任务类型 | `Runtime/NextTask.cs`、`NextTaskVoid.cs` | `NextTask` / `NextTask<T>` / `NextTaskVoid`（fire-and-forget，异常进 UnobservedTaskException） |
| 编译器集成 | `Runtime/CompilerServices/AsyncNextTaskMethodBuilder.cs` | Method builder + 池化状态机 runner；含 IL2CPP struct-method bug 的 LastPostLateUpdate return 缓解 |
| PlayerLoop | `Runtime/PlayerLoopHelper.cs` | 只注入 4 个时机：`Update` / `FixedUpdate`（末尾，等价 WaitForFixedUpdate）/ `PostLateUpdate` / `LastPostLateUpdate`；`WaitForEndOfFrame` = LastPostLateUpdate |
| Awaiter | `Runtime/UnityAwaiters.cs` | `AsyncOperation`、`ResourceRequest`（返回 asset）、`UnityWebRequestAsyncOperation`（返回 webRequest）、`IEnumerator` / `CustomYieldInstruction`（player loop 轮询） |
| 延时/节拍 | `Runtime/NextTask.Delay.cs` | `Yield` / `YieldAwaitable` / `NextFrame` / `Delay`（ignoreTimeScale）/ `DelayFrame` / `WaitUntil` / `WaitForEndOfFrame` / `WaitForFixedUpdate` |
| 组合 | `Runtime/NextTask.WhenAll.cs` | `WhenAll` / `WhenAny`：params + IEnumerable + 异构 2/3/4 元；内部共用 object[] 引擎（冷路径装箱） |
| 取消 | `Runtime/CancellationTokenExtensions.cs` | `GetCancellationTokenOnDestroy(GameObject/Component)`（自建 hook 组件，不依赖 Unity 版本 API） |
| 诊断 | `Runtime/Internal/TaskTracker.cs` + `Editor/TaskTrackerWindow.cs` | Editor 窗口：挂起任务数/列表（弱引用，不泄漏），`Window/NextTask/Task Tracker` |

## 不做（明确排除）

async LINQ、Triggers、Channel、AsyncReactiveProperty、uGUI/DOTween/Addressables 集成、`UniTask.Run`/线程池、SynchronizationContext 泵、`WithCancellation`/`ToUniTask`（仅保留 struct awaiter）、`WaitUntil` 的 state 泛型重载、`Preserve`/`SuppressCancellationThrow`、进度回调（IProgress）。

## 关键语义（与 UniTask 对齐）

- **零分配**：`await NextTask.Yield()` 走 `YieldAwaitable`（continuation 直入 runner），状态机 runner / promise / PooledDelegate 全部池化；实测 10 万次 await 0 字节（见验收）。
- **二次 await 抛异常**：promise 消费后回池，`core.Reset()` 递增 version；旧 token 的 `GetResult/OnCompleted` 抛 `InvalidOperationException`，绝不返回脏值。已消费源的 GetResult 不会重复入池（stale token 守卫，防池污染——这是对原版一个隐患的加固）。
- **取消**：promise 在每次 player loop tick 轮询 token；已取消的 token 创建任务 → 下一 tick 抛 `OperationCanceledException`（无同步短路）。
- **未观察异常**：`ExceptionHolder` finalizer → `NextTaskScheduler.UnobservedTaskException`（默认 `Debug.LogException`，OCE 默认不传播）。

## 验收状态

| 验收项 | 状态 |
|---|---|
| 10 万次 `await NextTask.Yield()` GC Alloc == 0 | ✅ 宿主 .NET 实测 0（`Profiler` 需在 Unity 内复测） |
| 同一 source 二次 await 抛异常 | ✅ token version 守卫，测试覆盖（pooled + WhenAll） |
| 对象销毁后取消，Tracker 归 0 | ✅ 测试覆盖（stub GameObject destroy） |
| IL2CPP ARM64 + HybridCLR 编译运行 | ⬜ 待真机；builder 内已含 `ENABLE_IL2CPP` return 缓解 |
| Editor 与真机时序（WaitForEndOfFrame 不撕裂） | ⬜ 待真机；`WaitForEndOfFrame` = LastPostLateUpdate |

宿主侧行为测试（非 Unity 环境，stub UnityEngine + 真实注入的 player loop）：`src/NextTask.NetCoreTests`，`dotnet run -c Release --project src/NextTask.NetCoreTests`，35 项断言全绿。注意：`.csproj` 固定 `TieredCompilation=false`——分层 JIT 的栈活跃度会让"刚死亡对象"在 finalizer 测试中被意外生根，属宿主 JIT 伪影，非库缺陷。

## 使用

```csharp
using Next.Tasks;

async NextTask<int> LoadAsync(CancellationToken ct)
{
    await NextTask.Yield();
    var asset = await Resources.LoadAsync("Cube");       // ResourceRequest awaiter → UnityEngine.Object
    await NextTask.DelayFrame(3, PlayerLoopTiming.Update, ct);
    await NextTask.WaitUntil(() => ready, cancellationToken: ct);
    var (win, _) = await NextTask.WhenAny(opA, opB);     // winArgumentIndex
    return 42;
}
```

要求 Unity 2021.2+（`AsyncMethodBuilderAttribute`、C# 9）。放到 `Packages/` 或通过本地路径引用即可。
