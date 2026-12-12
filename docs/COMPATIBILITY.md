# 兼容性与验证矩阵

本文件记录 NextTask 在各平台上的**实际验证状态**。原则：未验证的平台不写成已支持；条件编译通过不算真机验证。

## 平台支持矩阵

| 平台 | 编译 | 运行 | 验证方式 | 状态 |
| --- | --- | --- | --- | --- |
| .NET 8（宿主，stub UnityEngine） | ✅ | ✅ | `dotnet run -c Release --project src/NextTask.NetCoreTests`（stub UnityEngine，走真注入的 player loop） | **已实测** |
| .NET 8（手动构建，无 UnityEngine） | ✅ | ✅ | `./scripts/server-tests.sh`（`NEXTTASK_NETCORE` + `InitializeManual()`/`Pump()`） | **已实测**，宿主 .NET 判定 |
| Unity Editor 2022.3 | ✅ | ✅ | `./scripts/unity-tests.sh` → EditMode 13 / PlayMode 32 | **已实测** |
| Unity Mono（Player） | ✅ | ⬜ | 依赖打包运行，未在真机验证 | 待验证 |
| IL2CPP（宿主条件编译） | ✅ 条件编译 | ✅ 宿主运行时 | `ENABLE_IL2CPP` 分支编译 + 宿主运行时行为 | **已实测**（宿主，非 Player） |
| macOS IL2CPP Player（universal 产物） | ✅ | ✅ | `./scripts/il2cpp-smoke.sh`（默认跑主机切片）；`PLAYER_ARCH=x86_64 ./scripts/il2cpp-smoke.sh` 跑 Rosetta 切片。两次都 12/12、日志 `backend IL2CPP cpu <arch>` | **已实测**（arm64 原生；x86_64 经 Rosetta，日志 `cpu X64`） |
| WebGL IL2CPP | ⬜ | ⬜ | `./scripts/unity-build.sh WebGL`（Managed Stripping High） | **构建门已接入**；本机缺 WebGL 模块，未跑通 |
| IL2CPP ARM64（iOS/Android 真机） | ⬜ | ⬜ | 需真机 | 待验证（macOS arm64 Player 已实跑，见上一行） |
| HybridCLR 热更 | ⬜ | ⬜ | 需热更工程 | 待验证 |

「宿主条件编译」与「macOS IL2CPP Player」的区别：前者只证明 `ENABLE_IL2CPP` 宏开启时
`AsyncNextTaskMethodBuilder` 的延迟归还路径能编译、且宿主运行时的行为与默认分支一致。后者把同一份
runtime 打进 IL2CPP Player 实跑——12 项检查在 AOT 后端与真实 PlayerLoop 上真的执行了（arm64 原生与
x86_64 Rosetta 各一遍，`PLAYER_ARCH` 选择切片），
日志里由 `#if ENABLE_IL2CPP` 打出的 `backend IL2CPP` 标记确认没有跑错后端。这些检查覆盖等待原语的行为；
Boehm GC 与延迟归还**没有独立断言**（`TaskTracker` 断言在 Player 构建里被编掉），只有「12/12 + 池化检查通过」的间接证据。仍未覆盖：iOS/Android/
WebGL Player、ARM64 真机、HybridCLR 热更。PlayerBuildGate 刻意用 `ManagedStrippingLevel.Low`，
所以裁剪风险仍属 WebGL 那道门（High stripping）。

WebGL「构建门已接入」的含义：`unity-build.sh` 会切到 WebGL、使用 IL2CPP 与 Managed Stripping High
打包一个包含 runtime 组件的最小场景，能抓编译、裁剪与链接失败。该命令成功前，上表编译/运行都保持未验证；即使成功，
它也不启动浏览器 Player，因此运行时行为仍列为未验证。

## 已知语义边界

### 协程桥接：`await IEnumerator` 的 `yield` 语义

`yield` 的对象不再被忽略。下表是**对着引擎量出来的**（PlayMode，`Time.captureDeltaTime = 1/60`，
Unity 2022.3.60f1）：同一条协程分别交给 Unity 自己的 `StartCoroutine` 和 `NextTask` 的
`await`。

| 协程体 | Unity 帧数 | NextTask 帧数 |
| --- | --- | --- |
| `yield return null` ×3 | 3 | 4 |
| `null` + 嵌套协程(3×`null`) + `null` | 5 | 6 |
| `null` + 两层嵌套（同为 3×`null`） + `null` | 5 | 6 |
| `WaitForSeconds(0.1)` | 6 | 7 |
| `WaitUntil(已经为 true)` | 2 | 2 |

差 1 帧是**起始偏移**，不是语义差：Unity 在启动协程的那一帧就调用第一次 `MoveNext`，
而 `NextTask` 的第一次 `MoveNext` 发生在创建后的下一个 tick。所以比较的是**增量**：两者
相对同一基线（`3× null`）的差在每一行都相等——`EditMode/PlayMode` 测试里断言的正是这个关系
（`EnumeratorSemanticsTests`：`ours == unity + 1`）。

已知唯一偏差：**子协程在第一步就结束**（如 `yield return EmptyCoroutine()`）时，Unity 多花 1 帧，
我们不留这一帧（即比 Unity 早一帧恢复）。这是测量出来的差异，不是推断。

其它约定：

- `CustomYieldInstruction`（`WaitUntil` / `WaitWhile` / `WaitForSecondsRealtime`）按 Unity 的方式
  每 tick 轮询一次 `keepWaiting`，因此一个已经满足的条件仍会占用一帧。
- `WaitForSeconds` 的时长只能读其私有字段 `m_Seconds`（Unity 没有公开访问器）。反射失败
  （被裁剪/改名）时抛 `NotSupportedException`，**不**降级成“一帧”——静默降级正是这个缺陷
  原来的形态。
- `yield return someAsyncOperation`（`Resources.LoadAsync` / `LoadSceneAsync` /
  `SendWebRequest`）：每 tick 轮询 `isDone`，在观察到完成后的下一 tick 恢复一次；已经完成的操作仍占
  一个 tick（与 Unity 一致，不在 yielding 帧恢复）。取消时协程的栈照常由内向外 `Dispose`，操作本身
  是调用方的，**不** `Abort`/`Dispose`。PlayMode 用真实的 `Resources.LoadAsync` 覆盖该路径
  （`AsyncOperation_YieldIsDrivenToCompletion` / `AsyncOperation_CancellationUnwindsTheCoroutine`）。
- `WaitForFixedUpdate` 由一个池化的固定步节点在 `FixedUpdate` 相位恢复，每个固定步一次；之后的任何
  非固定步 `yield` 都回到 `Update`。等待期间协程本身仍留在 `Update` runner 上做取消看门狗，因此
  `timeScale = 0` / 暂停（没有固定步）时取消与 `finally` 不依赖物理恢复。PlayMode 用同一条协程分别交给
  Unity 与 `await`，比较恢复次数与相邻恢复的 `fixedTimeAsDouble` 步长
  （`WaitForFixedUpdate_FollowsTheFixedStepCadence`）。
- `WaitForEndOfFrame` 仍是近似：promise 在 `Update` 轮询，按“至少一个 tick”处理，不承诺
  “渲染/呈现之后”（见下一节）。
- 取消时整个嵌套栈由内向外 `Dispose`，每层 `finally` 都执行（PlayMode
  `Cancellation_UnwindsTheNestedStack`）。

测量的两个坑（会误导后来者）：`-batchmode -nographics` 下真实的 `yield return new WaitForEndOfFrame()`
**永不返回**，所以不能用它做基准；且 batchmode 的帧 delta 只有几十微秒，不设
`Time.captureDeltaTime` 时按帧计数的断言毫无意义。

### `WaitForEndOfFrame` 与 Unity 的等价性

`NextTask.WaitForEndOfFrame()` 映射到 `PlayerLoopTiming.LastPostLateUpdate`，即在
`PostLateUpdate` 末尾注入的回调里恢复。UniTask 使用同一个时机近似 Unity 协程的
`WaitForEndOfFrame`。

- `实测`：PlayMode 测试 `WaitForEndOfFrame_ResumesAfterUpdate` 证明它会在 Update 之后恢复。
- `猜测`：它与 Unity 原生 `WaitForEndOfFrame`（真正在渲染/呈现之后）在截屏时序上**可能不等价**。
- 证实或推翻方式：在目标 Unity 版本下用 PlayMode 做截屏前后对比，或对比两者的回调帧序号。
- 在该验证完成之前，不承诺与原生 `WaitForEndOfFrame` 等价。
- `AsyncOperation` 的“已完成仍占一个 tick”由宿主用例钉住（`pumps == 2`）；**没有**把同一条 body 交给
  Unity 自身 `StartCoroutine` 做过逐帧基线，因此“与 Unity 一致”目前是 `推断`（依据是引擎对未就绪 yield
  的通用语义），不是实测。PlayMode 的真实 `Resources.LoadAsync` 用例覆盖的是“不再抛、恰一次、完成后
  恢复”；13 字节 TextAsset 在首次 `MoveNext` 前常已就绪，该环境通常走“已完成”分支，持续轮询分支由宿主
  stub 确定性地钉住。
- `yield return StartCoroutine(child)`（`Coroutine` 也是 `YieldInstruction`）**不在支持范围内**，仍抛
  `NotSupportedException`。迁移时改成 `yield return child`（嵌套协程已被驱动）或 `await child`。

可选路径（都还没实现，需要目标 Unity 版本实测后决定）：Unity 2023.1+ 的 `Awaitable.EndOfFrameAsync`；
或在旧版本提供一个明确的 MonoBehaviour 协程执行器，由调用方显式选择“真协程时序”。
两条路都要用图形开启的 Editor/Development Player 跑截屏对照，`-batchmode -nographics` 下的
`WaitForEndOfFrame` 永不返回，不能作为证据。

### 移动端后台 / 暂停期间的等待语义（未定契约）

`实测`（宿主）+ `推断`（真机需验证）：

- `NextTask.Delay` 比较所选 `DelayType` 时钟上的绝对截止时刻（默认 `Time.timeAsDouble`；`ignoreTimeScale` 时用 `Time.unscaledTimeAsDouble`），
  `DelayFrame` / `Yield` 数 player loop tick；`Timeout` 也只在这些 tick 上观察。
- 应用进入后台时 Unity 通常**停止泵 player loop**，因此这些等待整体冻结，回到前台后继续；
  冻结期间 `Timeout` 同样不走，即“后台不会被超时取消”。
- 本库**不**在后台自动取消任务，也不提供 `OnApplicationPause`/`OnApplicationFocus` 桥接；
  需要“后台即取消”的项目必须自己把 `CancellationToken` 接到生命周期事件上。
- 尚未决定、需要产品裁决：后台是否应补时（elapsed 按墙钟推进）、`timeScale = 0` 与系统后台是否要区分、
  App 退出时是否统一取消。判据在 Android/iOS 真机与 Editor 三种环境分别记录。

在这些问题有结论之前，跨设备的时间语义只能按“游戏时间 + 前台 tick”理解。

### `Delay` 的时间基准

`NextTask.Delay(...)` 比较 `DelayType` 所选时钟上的绝对截止时刻（默认 `Time.timeAsDouble`，`ignoreTimeScale` 时 `Time.unscaledTimeAsDouble`），
即**游戏时间**，不是墙钟时间。`-batchmode` 下循环跑得比实时快，因此用
`realtimeSinceStartup` 断言会测到帧节奏而不是延时契约；测试改用 `Time.unscaledTime`。

### 组合器的分配语义

只有实测过的路径可以称为零分配。下表里带预算的路径由 `scripts/bench.sh` 强制（超出即非零退出码），
所以它不是一次性读数，而是一条会一直生效的约束；表中未列预算的路径（异常、已取消等待、池超限）
只记录实测值，没有预算，回归不会因此变红：

| 路径 | 分配 | 状态 |
| --- | --- | --- |
| `await NextTask.Yield()` | 0 B/op（预算，超了 `bench.sh` 失败） | 实测 |
| `whenall` 2/3/4 元 | 0 B/op | 实测 |
| `whenany` 2/3/4 元 | 0 B/op（原 96） | 实测 |
| `WhenAll<T>` 数组 | 40 B/op = 结果 `int[3]` 本身（原 304） | 实测 |
| 非泛型 `WhenAll` / `WhenAny` 数组 | 0 B/op（原 264 / 168） | 实测 |
| 数组 + 子任务未完成（走订阅节点） | 0 B/op（原 480 / 384） | 实测 |
| `AsAsyncUnitNextTask()` | 0 B/op（原每调用一个包装对象） | 实测 |
| `WhenAll<T>(IEnumerable<T>)` | 一次物化（长度未知） | 实测，刻意保留 |

测量方法说明：数组形状的基准使用**预分配的任务缓冲**逐次填入，而不是 `new[] {...}`；否则调用方自己
的 `params` 数组会被算进组合器的账上，把结论模糊掉。

不得把 `Yield` 的零分配结论推广到全部 API。

### 取消组合 API 的时序

`WithCancellation` / `Timeout` 都基于同一个赛跑实现（`RacePromise`），语义相同：

- **同一 tick 内源已完成、token 又刚好取消 → 交付结果**（不丢数据）。
- **源仍在跑 → 取消/超时生效**，源被交给 fire-and-forget 路径消费；它**不会被停止**（不接收 token 的源无法停止）。
- 时间预算默认用**墙钟**（`DelayType.Realtime`，`Time.realtimeSinceStartupAsDouble`），因此 `timeScale = 0` 或编辑器暂停时**仍会**超时；要游戏时间语义传 `DelayType.DeltaTime`。
- 只有 `IEnumerator` 是取消优先：无法预知下一次 `MoveNext` 是否会结束协程，且取消后不应再执行用户代码。
- `AsyncOperation` 家族同样是"结果优先"，且**已完成的 web request 不会被 `Abort()`**——同一 tick 内
  操作完成与 token 触发同时发生时，交付结果。

### 为什么 tracker 断言要单独跑一趟

`TaskTracker.TrackActiveTask` 是 `[Conditional("UNITY_EDITOR")]`，宿主工程不定义该符号，于是"tracker 归 0"
这类断言在默认构建里**被编译期删除、永远通过**。`./scripts/verify.sh` 因此多跑一趟
`-p:DefineConstants=NEXTTASK_TASK_TRACKING`（`TrackActiveTask` 的第二个 `Conditional`），那一趟里：

- 先跑正向对照：创建 source 必须出现在 tracker 里（`TaskTracker.Count >= 1`），消费后必须归零；
- 每条"drained"断言与**本场景开始时的基线**比较，漏掉的条目会连类型一起打印；
- 该构建按设计分配（`Entry` + `WeakReference`），所以"零分配"断言在这一趟标记为 `SKIP`，由默认趟负责。

可证伪：把 `RemoveTracking` 改成空操作，该趟立刻 4 条红（含正向对照）；改回来全绿。

`实测`（截至 2026-10-25）：`./scripts/verify.sh il2cpp` 全绿——默认构建、tracker 构建与 `ENABLE_IL2CPP` 构建三趟各自 `ALL TESTS PASSED`，外加两个独立进程探针（未初始化、loop 修复）。条目数随测试增删而变，**比较基线时请重跑该命令，不要引用本行的数字**。Unity EditMode 13 项（含“被放弃的源必须从 tracker 排空”）+ 当时 PlayMode 25 项（含真实 `Resources.LoadAsync`、真实迭代器 `finally`、真实 `Destroy` + fake-null、与 Unity 自身协程的逐帧对比、`WaitForFixedUpdate` 固定步长对照、`await` 后固定相位断言，以及 worker→main / pool→main 两个线程 hop）；当前计数以 README 的功能对照表为准（2026-12-11 为 EditMode 13、PlayMode 32）。

### 池化生命周期（租约、代际、重入）

池化对象会换租客，而外部引用不会跟着换。库里的不变量是：**任何外部入口都先验证“你现在是不是当前租客”**，验证不过就只做“归还子任务”，绝不触碰实例状态。

| 对象 | 机制 | 守住什么 | 守不住的 |
| --- | --- | --- | --- |
| `AutoResetNextTaskCompletionSource<T>` | producer 租约（`Create` 时捕获 version，`TrySet*` 校验） | 陈旧引用给**停放在池里**的实例写入 → 下一个任务“出生即成功” | 实例被重新租走后，旧引用与新租户是同一个对象 → 用 `CreateUnpooled()` 或一次性门 |
| `AsyncUnitSource` | wrapper 自有租约（不借 inner token） | 陈旧 wrapper task 消费重租后的 inner（token 撞号） | 同类：旧 wrapper task 只能被租约拒绝，不能“认领”新 inner |
| 组合器（2/3/4 元与数组 `WhenAll`/`WhenAny`） | 单调代际 + 活动回调计数 | 上一租户的迟到回调、回调栈内重入重租、结算后不消费子任务 | 跨线程完成（见下）；回池推迟的回调栈内，重复 `GetResult` 会重复交付（回调退出后恢复） |
| `EnumeratorPromise`（固定步） | 固定步节点 epoch + Update 登记计数 + 拆卸钩子 | 固定步结束后同帧重租（双登记/双驱动）、陈旧节点驱动新租户、`Clear()` 丢弃延迟归还 | 暂停期间被取消的等待会留一个惰性节点直到物理恢复（有界） |

败者（结算后仍在运行的子任务）被消费时，其结果默认丢弃（`LoserFaultPolicy.Ignore`，历史行为，零成本）；
`Count` / `Publish` 可把故障变成计数或 `UnobservedTaskException`，取消只计数、永不发布。`Ignore` 不计数、
不入队、不分配，但相对未做诊断的版本，每次败者消费多一次 `GetStatus`（`ConsumeQuietly` 先判定状态再消费）。回归断言在宿主 `Tests.Diagnostics.cs`。

`实测` 的回归在 `src/NextTask.NetCoreTests/Tests.Lifecycle.cs`：`TrySet*` 租约、wrapper 租约与回收、2/3 元 `WhenAll` 跨租户、故障后 drain、`WhenAny` 回调内重入、协程异常重入、`Dispose` 抛错仍取消。跑 `./scripts/verify.sh il2cpp` 复验。

**不在承诺内**：在非主线程完成 `AutoResetNextTaskCompletionSource` 会让续体在该线程执行（库不做线程编组）；`await IEnumerator` 仍不是完整协程替代——`AsyncOperation` 家族与下文列出的指令之外，
任何未识别的 `YieldInstruction` 抛 `NotSupportedException`。

### 与 UniTask 的整链对比（实测）

同一 PlayerLoop、同一 workload：每轮 20 万个任务同时挂起、各 `await DelayFrame(1)`，7 轮 + 预热，
两库交替先后（`./scripts/parity-bench.sh`，需本机有 UniTask 源码，临时嵌入后由 trap 删除）。

| 运行 | NextTask CPU ms/20 万 | UniTask CPU ms/20 万 | 比 |
| --- | --- | --- | --- |
| 首跑（host load 57–84） | 909.0（中位） | 664.9 | 1.37× |
| 复跑（host load 31–68） | 1441.5（中位） | 809.2 | 1.78× |

- CPU 列是 `Process.TotalProcessorTime` 的全线程增量（含编辑器后台线程），是上界；wall clock 在高负载下
  不可用，脚本里打印但不作解读。
- 分配**没有**达到 parity：NextTask 稳态约 125 B/task，UniTask 在池饱和后 0–2.7 B/task。原因是保留上限
  `TaskPool.MaxPoolSize = 65536`：20 万并发里约 13.4 万个 source 每轮重新分配。把上限提到 ≥ 并发数即可归零，
  代价是常驻内存；默认值不改（`SetMaxPoolSize` 可用于按项目调）。
- 分配列是 `GC.GetTotalMemory(false)` 差分，只表示「分配后尚未回收」，读方向不读绝对值。

### 线程与调度

- `SwitchToMainThread` 是纯 awaitable：`OnCompleted` 无条件把续体交给 `PlayerLoopHelper.AddContinuation`，
  `IsCompleted` 恒为 false，因此即使 player loop 在“入队”和“订阅”之间完成一次 tick，也不会在调用线程内联执行
  （promise 方案曾因此在线程池上恢复；压力探针实测 400k 次里有 2469 次跑错线程）。主线程调用也会排到下一个
  tick；取消在 tick 上由 `GetResult` 抛出，异常在主线程上出现。
- `SwitchToThreadPool` / `RunOnThreadPool` 的继续体在 .NET 线程池上；池线程里不得调用 Unity API。
  `RunOnThreadPool` 的 token 只在动作开始前生效（开始后无法停止）。
- `Task.AsNextTask()` 默认把源完成投回主线程（`AddContinuation`），`false` 时留在完成线程；`.NET Task`
  的异常/取消原样传递（`faulted` / `Canceled`）。
- 线程 hop 每跳使用一个池化状态对象；`RunOnThreadPool` 另有一次闭包分配，不属于每帧零分配路径。

### 取消时序

- 取消任务**不会**在创建时同步短路；promise 在每次 player loop tick 轮询 token，
  已取消的 token 在下一 tick 抛 `OperationCanceledException`。
- 销毁取消：`GetCancellationTokenOnDestroy()` 返回的 token 在 `OnDestroy` 后**保持取消状态**；
  在销毁后再次读取 token 仍为已取消，不会重建一个未取消的 source。已销毁对象（fake-null）再取 token
  返回一个共享的已取消 token，不抛异常；真 `null` 仍抛 `ArgumentNullException`。

### 未观察异常

`ExceptionHolder` 的 finalizer 在 finalizer 线程上入队，实际的 `UnobservedTaskException`
发布被延迟到 player loop 上执行——finalizer 线程不应调用 Unity API 或用户处理器。

### 手动构建（服务端形态）

`NEXTTASK_NETCORE` 把三处 Unity 依赖换成可替换的接缝，其余源码完全共享（同一批 `.cs`，
不是分支）：

| 接缝 | Unity 构建 | 手动构建 |
| --- | --- | --- |
| 注入 | `[RuntimeInitializeOnLoadMethod]` + `PlayerLoop.SetPlayerLoop` | `PlayerLoopHelper.InitializeManual()`：自己建四个 runner，不碰任何全局树 |
| 驱动 | 引擎每帧调用 runner | `PlayerLoopHelper.Pump()` 跑四个 timing 并推进帧号；`Pump(timing)` 只跑一个 timing、不推进帧号 |
| 时钟 | `Time.timeAsDouble` / `unscaledTimeAsDouble` / `realtimeSinceStartupAsDouble` | 单调 `Stopwatch`，三种 `DelayType` 故意重合；`NextTaskClock.Provider` 可整体替换（回放、定步长仿真） |
| 日志 | `Debug.LogException` | stderr；`NextTaskLog.Sink` 可替换 |

语义边界，全部有回归用例（`src/NextTask.ServerTests`）：

- **一个进程一个世界线程**：`InitializeManual()` 的首个调用者成为世界线程，`IsMainThread` 只在那里为真。
  跨线程 hop 与 `Task.AsNextTask()` 仍会回到这条线程（实测）。静态字段是既有限制，多世界需要重写而不是配置。
- **时间等待不再逐 tick 轮询**：`Delay` 的 promise 已解析 deadline 后会被 runner 收进暂存批，
  每 `Pump()` 只读一次时钟、查一次分组 token（`(DelayType, CancellationToken)` 组合，上限 16 组），
  到期或取消时整批放回来重新逐项判定。实测 20 万条 1 小时延时从 3.13 ms/帧降到 <1 µs/帧
  （`dotnet run -c Release --project src/NextTask.NetCoreTests -- delaypump`）。混合多 token/多时钟时
  退化为逐项轮询，结果不变。
- **逐帧求值的等待仍是轮询**：`DelayFrame`、`Yield`、`WaitUntil`/`WaitWhile` 与 `AsyncOperation`/
  `IEnumerator` 桥接每 tick 被访问一次，实测约 43 ns/等待/次（1k→200k 停放一致），10 万并发约 4 ms/帧。
- **帧号只在 `Pump()` 前进**：`NextFrame` / `DelayFrame` 与 Unity 一样不创建当帧完成；
  `Pump(timing)` 不进帧号，用于单独驱动 FixedUpdate。
- **取消仍然是每 tick 轮询**：没有同步短路，也没有时间轮唤醒。
- **未覆盖**：`UnityAwaiters`（`AsyncOperation`、`IEnumerator`、`UnityWebRequest`）与
  `CancellationTokenExtensions.GetCancellationTokenOnDestroy` 在手动构建里被排除——没有引擎对象可等。
  需要它们就说明你在 Unity 里，应该用默认构建。

#### 试用样板实测（`src/NextTask.ServerSample`，200 会话 / 3 s / 16 ms tick）

样板走的是真实形状：跨线程 I/O 完成、`Timeout`、断线取消、`WhenAll` 扇出、广播、周期任务、处理器抛异常。
四条结论都是这一轮跑出来的，`./scripts/server-tests.sh sample` 可复跑：

| 观察 | 数字 | 含义 |
| --- | --- | --- |
| 一次 off-thread 完成的代价 | hop p50 13~19 ms（一 tick = 16 ms） | 每次「后端完成 → 世界线程继续」最少花一帧；这是世界线程模型的固有成本，不是库的开销 |
| 周期任务用 `await Delay(period)` | 200 ms 周期跑 14 次后迟 113~118 ms（约半 tick/周期，累积） | **不要用 resume 时间当周期**；按绝对 deadline 排（`WaitUntil(() => clock >= next)`），同一轮只迟 1~9 ms |
| 分配来自哪里 | `NextTask.Yield` / `NextTask.Delay` 的 await+resume：**0 B/op**；`Task.Delay().AsNextTask()`：**168 B/op** | 桥接 BCL 才是每请求分配的来源（Task + 定时器）。库自己的机制不分配 |
| 吞吐上限 | 200/600/2000 会话 → 774/2326/7800 req/s；2000 会话时 pump p99 22.8 ms > 16 ms tick，开始 gen0 | 世界线程饱和点由你的处理器工作量决定；pump p99 超过 tick 就是该分片或降频的信号 |

## 如何复跑全部验证

```bash
./scripts/verify.sh            # 宿主行为测试
./scripts/verify.sh il2cpp     # 追加 ENABLE_IL2CPP 条件编译分支
./scripts/server-tests.sh      # 手动构建（服务端）：无 UnityEngine、确定性时钟、分配预算
./scripts/server-tests.sh full # 追加 NEXTTASK_TASK_TRACKING 一趟（tracker 断言是真的）
./scripts/bench.sh             # 分配与耗时基准
dotnet run -c Release --project src/NextTask.NetCoreTests -- delaypump  # 20 万条长延时的稳态 pump 成本
dotnet run -c Release --project src/NextTask.NetCoreTests -- mixpump    # 混合帧里暂存批的代价
dotnet run -c Release --project src/NextTask.NetCoreTests -- delaymem   # 暂存批的常驻内存（B/等待）
./scripts/unity-tests.sh       # 真实 Unity EditMode + PlayMode（需编辑器与 license）
./scripts/il2cpp-smoke.sh      # 构建并实跑 macOS IL2CPP Player（12 项 smoke；构建约 10 分钟）
PLAYER_ARCH=x86_64 ./scripts/il2cpp-smoke.sh  # 同上，跑 universal 产物的 Rosetta 切片
UNITY=/path/to/Unity ./scripts/unity-build.sh WebGL # WebGL IL2CPP + High stripping 打包门
```
