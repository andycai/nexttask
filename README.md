# NextTask

参考 [UniTask](https://github.com/Cysharp/UniTask) 的自研最小可行零分配 async/await 库（两周 spike 范围）。命名空间 `Next.Tasks`，类型名统一 `NextTask*`。目录结构对齐 UniTask 源码：`src/NextTask/Assets/Plugins/NextTask/`（UPM 本地包，`package.json` 在插件目录内）。

两种构建，同一批源码（`NEXTTASK_NETCORE` 只开三个接缝，不 fork）：

| 构建 | 用法 | 依赖 |
| --- | --- | --- |
| Unity（默认） | 装 UPM 包，靠 `[RuntimeInitializeOnLoadMethod]` + `PlayerLoop.SetPlayerLoop` 自注入 | UnityEngine |
| 手动 / 服务端 | `PlayerLoopHelper.InitializeManual()` 一次，之后由世界线程调 `PlayerLoopHelper.Pump()` | 无（`src/NextTask.NetCore`，net8.0 + netstandard2.1） |

手动构建的能力边界写在 [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md)「手动构建（服务端形态）」：一个进程一个世界线程、等待按 tick 轮询、
时钟与日志是可替换的接缝、Unity 对象 awaiter 不在其中。

## 范围（做什么）

| 模块 | 文件 | 说明 |
| --- | --- | --- |
| 核心类型 | `Runtime/NextTaskSource.cs` | `INextTaskSource`（IValueTaskSource 模式 + int version token）、`NextTaskCompletionSourceCore<T>`、`NextTaskScheduler`（未观察异常兜底）、`AsyncUnit`、`TaskPool`、`LoopPromise` 池化基类、`AutoResetNextTaskCompletionSource<T>` |
| 完成源 | `Runtime/NextTask.CompletionSource.cs` | `NextTaskCompletionSource` / `<T>`：生产者持有、可多次 await、完成后 `Status` 仍可读（与池化源的取舍相反） |
| 任务类型 | `Runtime/NextTask.cs`、`NextTaskVoid.cs` | `NextTask` / `NextTask<T>` / `NextTaskVoid`（fire-and-forget，异常进 UnobservedTaskException）；`ToCoroutine()` 桥接协程（`NextTask.Coroutine.cs`） |
| 编译器集成 | `Runtime/CompilerServices/AsyncNextTaskMethodBuilder.cs` | Method builder + 池化状态机 runner；含 IL2CPP struct-method bug 的 LastPostLateUpdate return 缓解 |
| PlayerLoop | `Runtime/PlayerLoopHelper.cs` | 只注入 4 个时机：`Update` / `FixedUpdate`（末尾，等价 WaitForFixedUpdate）/ `PostLateUpdate` / `LastPostLateUpdate`；`WaitForEndOfFrame` = LastPostLateUpdate |
| Awaiter | `Runtime/UnityAwaiters.cs` | `AsyncOperation`、`ResourceRequest`（返回 asset）、`UnityWebRequestAsyncOperation`（返回 webRequest）、`IEnumerator` / `CustomYieldInstruction`（player loop 轮询） |
| 延时/节拍 | `Runtime/NextTask.Delay.cs` | `Yield` / `YieldAwaitable` / `NextFrame` / `Delay`（ignoreTimeScale）/ `DelayFrame` / `WaitUntil` / `WaitWhile` / `WaitUntilValueChanged` / `WaitUntilCanceled` / `Never` / `WaitForEndOfFrame` / `WaitForFixedUpdate` |
| 组合 | `Runtime/NextTask.WhenAll.cs`、`Runtime/NextTask.Combine*.cs` | `WhenAll` / `WhenAny`：params + IEnumerable + 异构 2/3/4 元；全部走池化组合器 + 池化订阅节点 |
| 取消 | `Runtime/CancellationTokenExtensions.cs`、`Runtime/CancellationTokenSourceExtensions.cs` | `GetCancellationTokenOnDestroy(GameObject/Component)`；引擎时钟的 `CancelAfterSlim` / `TimeoutController` |
| 线程 | `Runtime/NextTask.Threading.cs` | `SwitchToMainThread`（任意线程 → 主线程 player loop）、`SwitchToThreadPool`、`RunOnThreadPool(Action/Func)`、`Task.AsNextTask`（默认回主线程）、`NextTask.AsTask` |
| 诊断 | `Runtime/Internal/TaskTracker.cs` + `Editor/TaskTrackerWindow.cs` | Editor 窗口：挂起任务数/列表（弱引用，不泄漏），`Window/NextTask/Task Tracker` |

## 不做（唯一权威清单）

这里是「明确不做」的唯一一份清单；`docs/MIGRATION.md` 只链接到本节，不另立一份。
判据：这些能力都要求本库变成一个"上下文引擎"或一套异步数据流框架，而本库的边界是
"在 player loop 上零分配地 await 完一件事"。列在这里的东西**不是待办**。

| 范围外 | 理由 |
| --- | --- |
| async LINQ（`UniTaskAsyncEnumerable` 全家族） | 需要一套异步序列管道，与本库的边界不同 |
| `Channel` / `ChannelReader` / `ChannelWriter` | 同上：是数据结构与背压，不是 await |
| Triggers（`GetCancellationTokenOnDestroy` 之外的生命周期触发器） | 与具体 UI/框架耦合，渠道太多 |
| `AsyncLazy` / `AsyncReactiveProperty` / `Progress`（IProgress） | 各自是一套状态容器 / 回调模型 |
| `UniTask.Run`（带捕获上下文的 Run）、SynchronizationContext 泵 | 本库只注入 player loop，不做上下文切换 |
| `ToUniTask`（用 `AsNextTask`）、`Preserve` | 命名与语义按本库统一，不保留别名的第二套 |
| uGUI / DOTween / Addressables 集成 | 接入方自己写一步，本库不为它们开依赖 |
| 15 元以上的强类型组合器 | 2/3/4 元 + 数组/params/IEnumerable 已覆盖真实用法 |
| `UniTask.Create` / `Defer` / `Lazy` / `Void` / `Post` | 工厂家族；本库用方法体直接写 `async NextTask` |
| `WhenEach` | 缺；本轮不做 |
| 全家族的 `cancelImmediately` 参数 | 语义固定为"取消在下一 tick 被观察到"，不给每条等待开开关 |
| `ContinueWith`（8 个重载） | 用 `try/catch` 或顺序 `await` 表达；重载矩阵与零分配目标冲突 |
| `AsValueTask`、`AsyncInstantiate`、`AsyncGPUReadback`、`Jobs.ToUniTask` | 各有明确替代（`AsNextTask` / 自己封装一步 / 不在主线程模型内） |

线程派发是显式的：`SwitchToMainThread` / `SwitchToThreadPool` / `RunOnThreadPool` / `Task.AsNextTask`（见下）。

`WithCancellation` / `SuppressCancellationThrow` / `TimeoutWithoutException` / `WaitUntil<T>(state, predicate)` / `WaitWhile` / `WaitUntilValueChanged` / `WaitUntilCanceled` / `Never` / `ToCoroutine` 已实现，不在排除之列。

## 关键语义（与 UniTask 对齐）

- **零分配**：`await NextTask.Yield()` 走 `YieldAwaitable`（continuation 直入 runner），状态机 runner / promise / PooledDelegate 全部池化；实测 10 万次 await 0 字节（见验收）。
- **二次 await 抛异常**：promise 消费后回池，`core.Reset()` 递增 version；旧 token 的 `GetResult/OnCompleted` 抛 `InvalidOperationException`，绝不返回脏值。已消费源的 GetResult 不会重复入池（stale token 守卫，防池污染——这是对原版一个隐患的加固）。**唯一例外**：组合器在结算回调的调用栈内把回池推迟到回调退出，这段时间里对同一任务再 `GetResult` 会重复交付同一个结果；回调返回后恢复抛异常。正常 `await` 流不会进入这个窗口。
- **线程**：默认仍在主线程；需要离开时用显式的 hop——`await NextTask.SwitchToThreadPool()` 之后代码在线程池上继续，`await NextTask.RunOnThreadPool(() => ...)` 把一段工作交给池，`await NextTask.SwitchToMainThread()` 回到 player loop。`Task.AsNextTask()` 默认把续体投回主线程（`continueOnMainThread: false` 留在完成线程）。`SwitchToMainThread` 从任意线程调用都安全，且至少占一个 player-loop tick。
- **池化生命周期**：每个池化对象在被外部引用时都带租约/代际——`AutoResetNextTaskCompletionSource`（producer 租约，`CreateUnpooled` 给活过任务的回调）、`AsyncUnitSource`（wrapper 自有租约，不借 inner 的 token）、组合器（单调代际 + 活动回调计数，回调执行期间不回池）。订阅型组合器在结算后仍会消费每个子任务；回调里同步创建的新组合不会复用调用栈上的实例。测试见 `src/NextTask.NetCoreTests/Tests.Lifecycle.cs`。
- **pending 不被消费**：对未完成的任务调 `GetResult()`（即 `GetAwaiter().GetResult()`）抛 `InvalidOperationException`，且**不**归还对象池——活跃 promise 的 token 保持有效，任务照常完成，池里也不会出现被后续租用者复写的实例。
- **取消**：promise 在每次 player loop tick 轮询 token；已取消的 token 创建任务 → 下一 tick 抛 `OperationCanceledException`（无同步短路）。
- **销毁 token**：对象销毁后（Unity 的 fake-null）再取 `GetCancellationTokenOnDestroy()` 会得到一个**已取消**的 token，不抛异常——销毁后才启动的任务立即取消，而不是拿到一个永不到期的 token 泄漏下去。真 `null` 引用仍抛 `ArgumentNullException`。
- **未观察异常**：`ExceptionHolder` finalizer → `NextTaskScheduler.UnobservedTaskException`（默认 `Debug.LogException`，OCE 默认不传播）。

## 验收状态

每一项的最后一列是**可复跑的证据命令**。`host` 指 `dotnet run -c Release --project src/NextTask.NetCoreTests`，
它包含在 `./scripts/verify.sh il2cpp` 里；`unity` 指 `./scripts/unity-tests.sh`（需要带许可证的编辑器）。

| 验收项 | 状态 | 证据 |
| --- | --- | --- |
| 10 万次 `await NextTask.Yield()` GC Alloc == 0 | ✅ 宿主 .NET 实测 0（`Profiler` 需在 Unity 内复测） | `./scripts/bench.sh` |
| 同一 source 二次 await 抛异常 | ✅ token version 守卫，测试覆盖（pooled + WhenAll） | `host` — 二次 await 用例 |
| 对象销毁后取消，Tracker 归 0 | ✅ 测试覆盖（stub GameObject destroy） | `host` + `./scripts/verify.sh`（tracking 趟） |
| pending `GetResult()` 不让活跃 promise 回池/重置 | ✅ 回归测试覆盖（pooled source + 循环驱动 promise） | `host` — pending `GetResult` 回归 |
| 完成但未 await 的任务 `Status == Succeeded` | ✅ 回归测试覆盖 | `host` — 完成未 await 的 `Status` 用例 |
| `ENABLE_IL2CPP` 条件编译分支 | ✅ 编译 + 宿主运行时行为验证（`./scripts/verify.sh il2cpp`） | `./scripts/verify.sh il2cpp`（含 `ENABLE_IL2CPP+NEXTTASK_TASK_TRACKING` 趟、`il2cppdefer` 探针） |
| macOS IL2CPP Player 实跑（AOT + 真实 PlayerLoop） | ✅ 12 项 smoke 全过，日志自带 `backend IL2CPP cpu <arch>`（`#if ENABLE_IL2CPP` 输出的标记）；universal 产物，arm64 原生与 x86_64 Rosetta 各跑过一遍。GC 与延迟归还无独立断言，只有间接证据 | `./scripts/il2cpp-smoke.sh`；`PLAYER_ARCH=x86_64 ./scripts/il2cpp-smoke.sh` 跑 Rosetta 切片（日志 cpu 标记须匹配） |
| 真实 Unity PlayerLoop 时序（Yield/NextFrame/DelayFrame/Delay/FixedUpdate/EndOfFrame） | ✅ PlayMode 实测 32/32（`WaitForFixedUpdate` 与 Unity 同一条协程的恢复次数/固定步长逐一对照） | `unity` — PlayMode 32/32 |
| 协程 `yield` 语义（嵌套协程 / `WaitForSeconds` / `CustomYieldInstruction`） | ✅ 对着引擎量过：PlayMode 与 Unity 自身协程逐帧对比，见 `docs/COMPATIBILITY.md` | `unity` — PlayMode 协程逐帧差分 |
| 协程 `yield return someAsyncOperation` | ✅ PlayMode 跑通真实 `Resources.LoadAsync`（不再抛、恰好恢复一次、完成后恢复）；与原生逐帧等价仍为 `推断`，持续轮询分支由宿主用例钉住 | `unity` — PlayMode 真实 `Resources.LoadAsync` |
| 对象销毁后取销毁 token 不抛异常、任务立即取消 | ✅ 宿主 + PlayMode（真 `Destroy` + fake-null；含从未激活对象） | `host` + `unity` 销毁 token 用例 |
| `ToCoroutine()` 在 Unity 协程里恢复并重抛故障 | ✅ PlayMode `InteropTests` 3/3 + 宿主迭代器用例 | `unity` — PlayMode `InteropTests` |
| "Tracker 归 0" 的断言会真的变红 | ✅ `./scripts/verify.sh` 的第 4、5 趟定义 `NEXTTASK_TASK_TRACKING`；人为破坏 `RemoveTracking` 后 4 条断言立刻红（含正向对照） | `./scripts/verify.sh`（tracking 趟；破坏 `RemoveTracking` 后 4 条变红） |
| 池化生命周期（陈旧 producer、跨租户回调、重入续体、清理失败） | ✅ 宿主回归 `Tests.Lifecycle.cs`：`TrySet*` 租约、wrapper 自有租约、2/3 元 `WhenAll` 跨租户、故障后消费、`WhenAny` 重入、协程异常重入、`Dispose` 抛错仍取消 | `host` — `Tests.Lifecycle.cs` |
| 未初始化时创建任务的可归因错误 | ✅ 独立进程探针 `dotnet run … -- uninit`（`./scripts/verify.sh` 每次运行） | `dotnet run … -- uninit` |
| 重复 `Initialize` 不重复注入、域重载不丢任务、Editor 钩子只装一次 | ✅ EditMode 实测 | `unity` — EditMode 13/13 |
| 组合器败者故障可见性可配置（默认静默，可计数/发布） | ✅ 宿主 `Tests.Diagnostics.cs`：Ignore/Count/Publish 三档、OCE 归取消、败者仍被消费 | `host` — `Tests.Diagnostics.cs` |
| PlayerLoop 被外部重设后能识别并重装、重装不丢已排队任务 | ✅ 宿主 `Tests.PlayerLoop.cs` + 独立进程探针 `-- looprepair`：失联即 `Pending`、`IsInstalled` 识别、`EnsureInstalled` 修复且保留旧队列、不可注入的 loop 不抛且不留半初始化 | `host` — `Tests.PlayerLoop.cs` + `-- looprepair` |
| 未观察异常不在 finalizer 线程调用订阅者 | ✅ 宿主断言：处理器运行在 player-loop 线程 | `host` — finalizer 线程断言 |
| 有界池 + 统计 + 清理；超限分配已测量 | ✅ 实测（50k 在池内 0 B/op，200k 超限 21.51 B/op） | `./scripts/bench.sh`（50k 在池内 / 200k 超限） |
| `WhenAll` 2/3/4 元零分配 | ✅ 实测 0/0/0 B/op | `./scripts/bench.sh`（2/3/4 元） |
| `WhenAll`/`WhenAny` 组合器自身零分配 | ✅ 实测：非泛型数组 264→0、`WhenAny` 168→0、异构 `WhenAny` 96→0；`WhenAll<T>` 数组 304→40（只剩调用方要的结果数组）。预算已写进 `scripts/bench.sh`，超了直接 FAIL | `./scripts/bench.sh`（组合器分配） |
| IL2CPP ARM64 + HybridCLR 真机运行 | ⬜ 待真机；macOS IL2CPP Player 已实跑，但 iOS/Android/WebGL 与 HybridCLR 仍未验证 | 未验证 — 需要真机（`⬜` 不是通过） |
| Editor 与真机时序（WaitForEndOfFrame 不撕裂） | ⬜ `猜测` 不等价，待真实截屏/时序对比；详见 `docs/COMPATIBILITY.md` | 未验证 — 需要真实截屏/时序（`猜测`，不是通过） |

宿主侧行为测试（非 Unity 环境，stub UnityEngine + 真实注入的 player loop）：`src/NextTask.NetCoreTests`。
手动构建（无 UnityEngine，显式 `Pump()`）的行为测试与代价表：`src/NextTask.ServerTests`；
按真实服务端形状写的试用样板（会话、跨线程 I/O、超时、断线取消、周期任务）：`src/NextTask.ServerSample`。

```bash
./scripts/verify.sh            # 宿主测试
./scripts/verify.sh il2cpp     # 宿主测试（含 tracker 真断言一趟）+ ENABLE_IL2CPP 条件编译分支
./scripts/il2cpp-smoke.sh      # 构建并实跑 macOS IL2CPP Player（AOT/GC/延迟归还分支）
./scripts/server-tests.sh      # 手动构建（服务端）：无 UnityEngine、确定性时钟、分配预算
./scripts/server-tests.sh full # 追加 tracker 真断言一趟 + 试用样板（会话/超时/取消/周期任务）
dotnet run -c Release --project src/NextTask.ServerSample -- 3 200   # 只跑试用样板
./scripts/bench.sh             # 分配与耗时基准
./scripts/unity-tests.sh       # 真实 Unity EditMode + PlayMode（需编辑器与 license）
```

任一断言失败，进程以非零退出。平台验证矩阵与语义边界见 [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md)，从 UniTask 迁移见 [`docs/MIGRATION.md`](docs/MIGRATION.md)，发版流程见 [`docs/RELEASING.md`](docs/RELEASING.md)。`ENABLE_IL2CPP` 分支只证明条件编译路径能编译并在宿主运行时里行为正确，**不等于** IL2CPP/HybridCLR 真机验证；`il2cpp-smoke.sh` 补上 macOS IL2CPP Player 的实跑，但 iOS/Android/WebGL 与 HybridCLR 仍待真机。注意：`.csproj` 固定 `TieredCompilation=false`——分层 JIT 的栈活跃度会让"刚死亡对象"在 finalizer 测试中被意外生根，属宿主 JIT 伪影，非库缺陷。

CI 跑的是同一条命令（`.github/workflows/ci.yml` 调用 `./scripts/ci.sh`），因此本地通过即是 CI 层面的证据，而不是两句互不相关的话。Unity 侧（`./scripts/unity-tests.sh`）需要带 license 的编辑器，不在 CI 里，也不假装在。

## 安装

要求 Unity 2022.3+（`AsyncMethodBuilderAttribute`、C# 9）；`package.json` 的 `unity` 字段与 `src/NextTask/ProjectSettings/ProjectVersion.txt` 同为 2022.3。包根是 `src/NextTask/Assets/Plugins/NextTask/`（其下即 `package.json`）。任选其一：

- Git URL（UPM 的 `?path=` 指向包根）：`"com.andycai.nexttask": "https://github.com/andycai/nexttask.git?path=src/NextTask/Assets/Plugins/NextTask"`；
- 本地路径引用：把包根整个目录拷入工程 `Packages/`，或在 `Packages/manifest.json` 写 `"com.andycai.nexttask": "file:../nexttask/src/NextTask/Assets/Plugins/NextTask"`（相对路径按实际位置调整）；
- HybridCLR 热更程序集直接对 `NextTask.Runtime` asmdef 加引用（无 Editor 依赖）。

`src/NextTask/` 本身是一个 Unity 工程（含 `ProjectSettings/`、`Packages/`），只用于在真实编辑器/PlayerLoop 里跑测试，**不要**整个目录拷进 `Packages/`。

样例随包发布：Package Manager 里打开 NextTask 的包详情页 → `Samples` → **Basic Usage** → Import。
样例源码在 `Samples~/BasicUsage/BasicUsageSample.cs`，覆盖 `Delay` / `WhenAll` / `Timeout` /
`WithCancellation` / `Forget` 五个常用用法。`Samples~` 不被 Unity 导入，所以它由宿主编译——
样例与 API 脱节会让构建失败，而不是烂在仓库里。

## 服务端（手动构建）快速上手

```csharp
using System;
using Next.Tasks;

// 世界线程启动时一次
PlayerLoopHelper.InitializeManual();

while (running)
{
    HandleMessages();        // 你的收包
    PlayerLoopHelper.Pump(); // 跑一次四个 timing（等价一帧），然后推进帧号
}
```

没有 Unity，因此没有 `Time.*` 与引擎对象：`Delay` 走单调 `Stopwatch`（`NextTaskClock.Provider`
可替换成回放时钟或定步长仿真时钟），`NextTaskLog.Sink` 接收无处可抛的异常。能力边界、代价表与
“一个进程一个世界线程”这条约束见 [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md)。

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
        await NextTask.WaitForEndOfFrame();              // LastPostLateUpdate 上的近似，与原生不等价（见 COMPATIBILITY）
    }
}
```

## 各模块用法

### 节拍与延时（`NextTask.Delay.cs`）

```csharp
await NextTask.Yield();                          // 下一 Update（YieldAwaitable，最快路径，0 GC）
await NextTask.Yield(PlayerLoopTiming.FixedUpdate);
await NextTask.Yield(ct);                        // 返回 NextTask，可取消
await NextTask.NextFrame();                      // 跳过创建帧，保证下一帧
await NextTask.Delay(500);                       // 500ms，受 timeScale 影响
await NextTask.Delay(TimeSpan.FromSeconds(1.5), ignoreTimeScale: true); // 真实时间
await NextTask.DelayFrame(3);                    // 3 帧
await NextTask.WaitForFixedUpdate();             // 等价协程 WaitForFixedUpdate（注入在末尾）
await NextTask.WaitForEndOfFrame();              // WaitForEndOfFrame 的近似（PostLateUpdate 末尾，非等价）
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

var web = await UnityWebRequest.Get(url).SendWebRequest(); // 成功返回 webRequest，错误抛 UnityWebRequestException

await transform.MoveCoroutine();                 // IEnumerator / CustomYieldInstruction
```

注意：`AsyncOperation` awaiter 注册在 `op.completed`（完成事件，零轮询）；`IEnumerator` 由 player loop 轮询，并且**按 Unity 的语义驱动 `yield`**：

- 嵌套协程（`yield return OtherCoroutine()`）会被推进到结束，父协程在子协程结束的同一 tick 恢复；
- `yield return null` 恰好一帧；
- `WaitForSeconds` 读真实时长并等游戏时钟，`WaitForSecondsRealtime` / `WaitUntil` / `WaitWhile` 走 `CustomYieldInstruction.keepWaiting` 每帧轮询；
- `WaitForFixedUpdate` 由一个池化的固定步节点在 `FixedUpdate` 相位恢复，每个固定步一次（与 Unity 的物理节奏一致）；协程本身仍留在 `Update` runner 做取消看门狗，所以暂停/`timeScale = 0`（没有固定步）时取消依然在下一帧生效；之后的 `yield return null` 回到 `Update`；
- 协程里 `yield return someAsyncOperation`（`Resources.LoadAsync`、`LoadSceneAsync`、`SendWebRequest`）同样被驱动：每 tick 轮询 `isDone`，完成后恰好恢复一次，取消只放弃等待、不 `Abort` 操作；
- `WaitForEndOfFrame` 仍是 `Update` 侧近似（“渲染之后”未证实，见 `docs/COMPATIBILITY.md`）；
- 解释不了的 `YieldInstruction` 以 `NotSupportedException` 失败，**不**会悄悄当成一帧；
- 取消时整个嵌套栈由内向外 `Dispose`，每层 `finally` 都跑。

逐帧数字见 [`docs/COMPATIBILITY.md`](docs/COMPATIBILITY.md)（对着 Unity 2022.3 量的，不是推的）。

### 组合（`NextTask.WhenAll.cs`）

```csharp
var (hp, bag) = await NextTask.WhenAll(LoadHpAsync(), LoadBagAsync());   // 异构 2 元 → 元组
var all   = await NextTask.WhenAll(taskA, taskB, taskC, taskD);          // 最多元 4
var list  = await NextTask.WhenAll(dynamicTasks);                        // IEnumerable<T> → T[]

var (win, result) = await NextTask.WhenAny(new[] { opA, opB }); // 同构数组 → (winArgumentIndex, T)
var idx = await NextTask.WhenAny(a, b, c);                  // 无返回值版 → 最快者下标
var (win, r1, r2) = await NextTask.WhenAny(t1, t2);         // 异构版：只有获胜者的值，另一个是 default

await NextTask.WhenAll(NextTask.NextFrame(), NextTask.Delay(100)); // 无返回值混排
```

任一子任务异常/取消 → 组合任务立即传播该异常（首个到达者）。

**分配语义（实测，见 `scripts/bench.sh`，超出预算即 FAIL）**：

- 固定元数 `WhenAll` 2/3/4 元、`WhenAny` 2/3/4 元：**0 B/op**
- 数组重载：非泛型 `WhenAll` / `WhenAny` **0 B/op**（复用预分配输入数组；含子任务未完成、订阅走池化节点的路径）；`WhenAll<T>` 只有**结果数组本身**（`int[3]` = 40 B/op），组合器自身 0
- `IEnumerable` 重载：输入是带 `Count` 的序列（数组、`List<T>`、任何 `IList<T>`）时**不物化**，分配口径与数组重载相同（非泛型 0 B/op，`WhenAll<T>` 只剩结果数组，预算 40 B/op）；只有无索引的序列才先收集成数组（`ICollection<T>` 一次精确大小分配，惰性序列 List 增长 + `ToArray`）
- 调用方自己写 `new[] { ... }`，或调用无返回值的 `WhenAll(a,b,c)`（`params` 重载），参数数组由调用方分配
- `AsAsyncUnitNextTask()` 的包装也池化了：**0 B/op**

实现见 `Runtime/NextTask.Combine.cs`（池化订阅节点）与 `Runtime/NextTask.Combine.Array.cs`（池化组合器）。

### 取消组合（`NextTask.Cancellation.cs`）

```csharp
// 外层取消：返回的任务被取消，源本身继续运行（无法停止不接收 token 的源），但会被放弃而非泄漏
await NextTask.Delay(5000).WithCancellation(cts.Token);

// 超时：默认墙钟计（DelayType.Realtime），超时 → TimeoutException（Faulted，不是 Canceled）
await LoadAsync().Timeout(TimeSpan.FromSeconds(1));
await LoadAsync().Timeout(1000);

// 取消变成数据：不再抛异常，故障照旧传播
var (canceled, value) = await LoadAsync(ct).SuppressCancellationThrow();
if (await SaveAsync(ct).SuppressCancellationThrow()) return;   // 非泛型 → bool（true == 已取消）

// 超时变成数据：Succeeded + (IsTimeout, Result)，不抛 TimeoutException
var (timedOut, value) = await LoadAsync().TimeoutWithoutException(TimeSpan.FromSeconds(1));

// 明确 fire-and-forget：确定性消费，异常进 UnobservedTaskException
LoadLevelAsync().Forget();
```

统一语义（`RacePromise` 一处实现，`WithCancellation` / `Timeout` / `SuppressCancellationThrow` / `TimeoutWithoutException` 共用，语义不会漂移）：

1. **已有可交付结果优先**——源已完成就交付结果，不因同一 tick 的取消而丢弃数据。
2. 否则放弃，交给 fire-and-forget 路径消费，不进 Tracker 泄漏。
   每个 API 只有一个放弃条件（`WithCancellation` 看 token，`Timeout` 看预算，二者不会同时存在），
   所以"取消与超时谁先"在外部不可观测。
3. 取消表现为 `OperationCanceledException`，携带触发的 token；异常原样传递（`ExceptionDispatchInfo`，不包装）。
4. 取消在 player loop 上轮询，下一 tick 才观察到（与 `Delay`/`WhenAll` 一致）。

非泛型 `SuppressCancellationThrow` 返回 `bool` 而非 UniTask 的 `(bool, AsyncUnit)` 元组——`AsyncUnit` 对调用方无信息，
这是刻意的偏离；阶段的取舍记录在 `.mozi/artifacts/phase-d-design.md`（设计草图，非契约）。

### Unity 对象取消桥接（`UnityAwaiters.cs`）

```csharp
await UnityWebRequest.Get(url).SendWebRequest().WithCancellation(ct);  // 取消时 Abort()，真正停止传输
await Resources.LoadAsync<Texture>(path).WithCancellation(ct);          // → UnityEngine.Object（需强转）
await someAsyncOperation.WithCancellation(ct);
await SomeCoroutine().WithCancellation(ct);                             // 取消时 Dispose：把枚举器所有权交给它
```

（上文的 `WithCancellation` 变体）`AsyncOperation` 家族用轮询而非 `completed` 事件：既然必须每 tick 检查
token，再订阅事件就会给同一操作两条独立的完成路径。代价是每帧一个 loop item。**直接 `await` 的
`AsyncOperation`/`ResourceRequest`/`UnityWebRequestAsyncOperation` 仍订阅 `completed`**，两者不是同一入口。

**枚举器所有权**：`IEnumerator.WithCancellation(ct)` 会接管枚举器——取消时对方会被 `Dispose()`。
这等价于 Unity 的 `StopCoroutine` 习惯，但意味着**不要**把同一个枚举器同时交给别处驱动，也不要在取消后
再自己 `MoveNext`。`finally` 保证只对**编译器生成**的状态机成立（它实现了 `IDisposable`）；
手写 `IEnumerator` 没有 `finally`，桥接也无从执行它。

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
// 池化源：只适用于“生产者与消费者在同一段流程里”的场景（GetResult 消费后回池）。
var source = AutoResetNextTaskCompletionSource<int>.Create();
onClick += result => source.TrySetResult(result);
int value = await new NextTask<int>(source, source.Version);
onClick -= handler;   // 必须解绑：池化实例会被下一个任务租走

// 生产者句柄可能活过任务（事件、旧 SDK 回调）→ 用非池化源，实例不会被复用，陈旧引用只能写自己的死对象。
var safe = AutoResetNextTaskCompletionSource<int>.CreateUnpooled();
onClick += result => safe.TrySetResult(result);   // 不解绑也不会写到别人的任务
int safeValue = await new NextTask<int>(safe, safe.Version);

// TrySetResult / TrySetException / TrySetCanceled 均可用
// 不需要返回值时用 <AsyncUnit>：TrySetResult(AsyncUnit.Default)
```

池化源的状态属于**当前租约**，不属于你手里那个引用：消费后它会被下一个 `Create()` 复用。
`TrySet*` 在实例停放在池里时会拒绝陈旧写入，但一旦被重新租走，旧引用与新租户就是同一个对象——
所以“回调可能活过任务”时只能用 `CreateUnpooled()`，或者严格解绑。

### fire-and-forget

```csharp
async void Unsafe() { ... }          // 异常进 Unity 全局，与 NextTask 无关
async NextTaskVoid Safe() { ... }    // 异常进 NextTaskScheduler.UnobservedTaskException
Safe().Forget();                     // 显式标注可省略 await

NextTaskScheduler.UnobservedTaskException += ex => Debug.LogError(ex); // 默认 Debug.LogException（OCE 不传播）
```

### 诊断

Editor 菜单 `Window/NextTask/Task Tracker`：实时列出仍被跟踪（未消费）的任务（类型、加入时间、状态；弱引用不泄漏）。跟踪数归 0 = 无泄漏。

登记与移除是 O(1)（按引用身份索引），不再在每次完成时线性扫表。昂贵的诊断默认关，按需开启：

```csharp
TaskTracker.Enabled = true;     // 默认 false；Editor 窗口打开时会自动打开
TaskTracker.Count;              // 当前仍被跟踪（未消费）的任务数
TaskTracker.Clear();            // 清空登记（不影响任务本身）

TaskTracker.CaptureStacks = true;                       // 采集创建堆栈（默认关：这是跟踪里最贵的一步）
TaskTracker.TimeoutThreshold = TimeSpan.FromSeconds(5); // 超时阈值（默认关闭）
TaskTracker.TimedOutCount;                              // 超阈值的挂起数
TaskTracker.Snapshot()[0].PendingFor;                   // 单个任务的挂起时长
```

PlayerLoop 时机统计同样按开关收费（关闭时热路径只付一次 bool 判断）：

```csharp
PlayerLoopHelper.TrackStatistics = true;
var stats = PlayerLoopHelper.GetStatistics();            // 4 个时机
var update = stats[(int)PlayerLoopTiming.Update];
// update.PendingCount / TotalAdded / TotalRuns / TotalItemsRun / PeakItemsInRun
```

对象池有界、可配置、可清理：

```csharp
TaskPool.GetMaxPoolSize();       // 每池类型默认 65536
TaskPool.SetMaxPoolSize(4096);   // 启动时按项目调（也可调大：并发高于上限时按量分配）
TaskPool.PooledCount;            // 当前保留的实例总数
TaskPool.PoolTypeCount;          // 已使用的池类型数
TaskPool.ClearAll();             // 丢弃所有保留实例（活跃租借不受影响）
```

## 协议

MIT，见 [LICENSE](LICENSE)。UPM 包在 `package.json` 的 `license` 字段里同样声明。
