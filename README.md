# NextTask

参考 [UniTask](https://github.com/Cysharp/UniTask) 的自研最小可行零分配 async/await 库（两周 spike 范围）。命名空间 `Next.Tasks`，类型名统一 `NextTask*`。目录结构对齐 UniTask 源码：`src/NextTask/Assets/Plugins/NextTask/`（UPM 本地包，`package.json` 在插件目录内）。

## 范围（做什么）

| 模块 | 文件 | 说明 |
| --- | --- | --- |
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
- **pending 不被消费**：对未完成的任务调 `GetResult()`（即 `GetAwaiter().GetResult()`）抛 `InvalidOperationException`，且**不**归还对象池——活跃 promise 的 token 保持有效，任务照常完成，池里也不会出现被后续租用者复写的实例。
- **取消**：promise 在每次 player loop tick 轮询 token；已取消的 token 创建任务 → 下一 tick 抛 `OperationCanceledException`（无同步短路）。
- **未观察异常**：`ExceptionHolder` finalizer → `NextTaskScheduler.UnobservedTaskException`（默认 `Debug.LogException`，OCE 默认不传播）。

## 验收状态

| 验收项 | 状态 |
| --- | --- |
| 10 万次 `await NextTask.Yield()` GC Alloc == 0 | ✅ 宿主 .NET 实测 0（`Profiler` 需在 Unity 内复测） |
| 同一 source 二次 await 抛异常 | ✅ token version 守卫，测试覆盖（pooled + WhenAll） |
| 对象销毁后取消，Tracker 归 0 | ✅ 测试覆盖（stub GameObject destroy） |
| pending `GetResult()` 不让活跃 promise 回池/重置 | ✅ 回归测试覆盖（pooled source + 循环驱动 promise） |
| 完成但未 await 的任务 `Status == Succeeded` | ✅ 回归测试覆盖 |
| `ENABLE_IL2CPP` 条件编译分支 | ✅ 编译 + 宿主运行时行为验证（`./scripts/verify.sh il2cpp`） |
| IL2CPP ARM64 + HybridCLR 真机运行 | ⬜ 待真机；条件编译通过**不**代替真机验证 |
| Editor 与真机时序（WaitForEndOfFrame 不撕裂） | ⬜ 待真机；`WaitForEndOfFrame` = LastPostLateUpdate |

宿主侧行为测试（非 Unity 环境，stub UnityEngine + 真实注入的 player loop）：`src/NextTask.NetCoreTests`。

```bash
./scripts/verify.sh           # 宿主测试
./scripts/verify.sh il2cpp    # 宿主测试 + ENABLE_IL2CPP 条件编译分支
```

任一断言失败，进程以非零退出。`ENABLE_IL2CPP` 分支只证明条件编译路径能编译并在宿主运行时里行为正确，**不等于** IL2CPP/HybridCLR 真机验证。注意：`.csproj` 固定 `TieredCompilation=false`——分层 JIT 的栈活跃度会让"刚死亡对象"在 finalizer 测试中被意外生根，属宿主 JIT 伪影，非库缺陷。

## 安装

要求 Unity 2022.3+（`AsyncMethodBuilderAttribute`、C# 9）；`package.json` 的 `unity` 字段与 `src/NextTask/ProjectSettings/ProjectVersion.txt` 同为 2022.3。包根是 `src/NextTask/Assets/Plugins/NextTask/`（其下即 `package.json`）。任选其一：

- Git URL（UPM 的 `?path=` 指向包根）：`"com.andy.nexttask": "https://github.com/andycai/nexttask.git?path=src/NextTask/Assets/Plugins/NextTask"`；
- 本地路径引用：把包根整个目录拷入工程 `Packages/`，或在 `Packages/manifest.json` 写 `"com.andy.nexttask": "file:../nexttask/src/NextTask/Assets/Plugins/NextTask"`（相对路径按实际位置调整）；
- HybridCLR 热更程序集直接对 `NextTask.Runtime` asmdef 加引用（无 Editor 依赖）。

`src/NextTask/` 本身是一个 Unity 工程（含 `ProjectSettings/`、`Packages/`），只用于在真实编辑器/PlayerLoop 里跑测试，**不要**整个目录拷进 `Packages/`。

## 快速上手

```csharp
using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;

public class Demo : MonoBehaviour
{
    void Start() => RunAsync(); // NextTaskVoid：异常自动走 UnobservedTaskException（见 fire-and-forget 一节）

    async NextTaskVoid RunAsync()
    {
        await PlayIntroAsync(this.GetCancellationTokenOnDestroy());
        Debug.Log("done");
    }

    async NextTask PlayIntroAsync(CancellationToken ct)
    {
        for (var i = 3; i > 0; i--)
        {
            Debug.Log(i);
            await NextTask.Delay(TimeSpan.FromSeconds(1), cancellationToken: ct); // 无 GC
        }
        var asset = await Resources.LoadAsync("Cube");   // ResourceRequest → UnityEngine.Object
        await NextTask.NextFrame(ct);
        await NextTask.WaitForEndOfFrame();              // = LastPostLateUpdate，截屏时序
    }
}
```

## 各模块用法

### 节拍与延时（`NextTask.Delay.cs`）

```csharp
await NextTask.Yield();                          // 下一 Update（YieldAwaitable，最快路径，0 GC）
await NextTask.Yield(PlayerLoopTiming.FixedUpdate);
await NextTask.Yield(ct);                        // 返回 NextTask，可取消
await NextTask.NextFrame();                      // 同 Yield(Update)，语义更明确
await NextTask.Delay(500);                       // 500ms，受 timeScale 影响
await NextTask.Delay(TimeSpan.FromSeconds(1.5), ignoreTimeScale: true); // 真实时间
await NextTask.DelayFrame(3);                    // 3 帧
await NextTask.WaitForFixedUpdate();             // 等价协程 WaitForFixedUpdate（注入在末尾）
await NextTask.WaitForEndOfFrame();              // 等价 WaitForEndOfFrame（PostLateUpdate 末尾）
await NextTask.WaitUntil(() => hp <= 0);         // 每 tick 轮询，false 不重入池
await NextTask.WaitUntil(enemy, e => e.IsDead);  // state 重载：闭包零分配
```

`PlayerLoopTiming`：`Update` / `FixedUpdate` / `PostLateUpdate` / `LastPostLateUpdate`。

### Unity 对象 await（`UnityAwaiters.cs`）

```csharp
var op = SceneManager.LoadSceneAsync("Game");    // AsyncOperation
await op;

var asset = await Resources.LoadAsync("Cube");   // ResourceRequest，GetResult 返回 asset
var cube = Instantiate(asset);

var web = await UnityWebRequest.Get(url).SendWebRequest(); // 返回 webRequest，检查 result/isError

await transform.MoveCoroutine();                 // IEnumerator / CustomYieldInstruction
```

注意：`AsyncOperation` awaiter 注册在 `op.completed`（完成事件，零轮询）；`IEnumerator` 用 player loop 轮询 `MoveNext`。

### 组合（`NextTask.WhenAll.cs`）

```csharp
var (hp, bag) = await NextTask.WhenAll(LoadHpAsync(), LoadBagAsync());   // 异构 2 元 → 元组
var all   = await NextTask.WhenAll(taskA, taskB, taskC, taskD);          // 最多元 4
var list  = await NextTask.WhenAll(dynamicTasks);                        // IEnumerable<T> → T[]

var (win, result) = await NextTask.WhenAny(opA, opB);       // 元组 (winArgumentIndex, T)
var idx = await NextTask.WhenAny(a, b, c);                  // 无返回值版 → 最快者下标
var (win, r1, r2) = await NextTask.WhenAny(t1, t2);         // 异构版返回全部结果

await NextTask.WhenAll(NextTask.Yield(), NextTask.Delay(100)); // 无返回值混排
```

任一子任务异常/取消 → 组合任务立即传播该异常（首个到达者）。

### 取消（`CancellationTokenExtensions.cs`）

```csharp
var ct = this.GetCancellationTokenOnDestroy();   // Component / GameObject
await NextTask.Delay(5000, cancellationToken: ct); // 销毁 → OperationCanceledException

using var cts = new CancellationTokenSource();
cts.CancelAfter(1000);                           // 纯 BCL 组合也支持
await NextTask.Delay(5000, cancellationToken: cts.Token);
```

### 手动完成源（桥接回调式 API）

```csharp
// AutoReset：池化，GetResult 消费后回池；同一实例二次 await 抛 InvalidOperationException
var source = AutoResetNextTaskCompletionSource<int>.Create();
onClick += result => source.TrySetResult(result);
int value = await new NextTask<int>(source, source.Version);

// TrySetResult / TrySetException / TrySetCanceled 均可用
// 不需要返回值时用 <AsyncUnit>：TrySetResult(AsyncUnit.Default)
```

### fire-and-forget

```csharp
async void Unsafe() { ... }          // 异常进 Unity 全局，与 NextTask 无关
async NextTaskVoid Safe() { ... }    // 异常进 NextTaskScheduler.UnobservedTaskException
Safe().Forget();                     // 显式标注可省略 await

NextTaskScheduler.UnobservedTaskException += ex => Debug.LogError(ex); // 默认 Debug.LogException（OCE 不传播）
```

### 诊断

Editor 菜单 `Window/NextTask/Task Tracker`：实时列出挂起的任务（类型、加入时间、状态；弱引用不泄漏）。挂起数归 0 = 无泄漏。
