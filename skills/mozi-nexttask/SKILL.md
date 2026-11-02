---
name: mozi-nexttask
description: 用 NextTask（命名空间 Next.Tasks，UniTask 的最小自研替代）写 Unity 或服务端 async/await：按场景选 API、处理取消/超时/组合/线程 hop、避开二次 await 与 fake-null 陷阱；在本仓库改动库代码时按验证阶梯取证。用于提到 NextTask/Next.Tasks、UniTask 替代、零分配 await、PlayerLoopTiming、PlayerLoopHelper、TaskTracker 等场景。
disable-model-invocation: true
---

# NextTask

通过 `/skill:mozi-nexttask` 显式加载；本技能不走自动匹配。

零分配 async/await 库：`NextTask` / `NextTask<T>` / `NextTaskVoid` 三件套，主线程 player loop 泵出，任务**单次消费**。同一批源码出两种构建，`NEXTTASK_NETCORE` 只开三个接缝，不 fork。

## 0. 先读哪一份

| 要回答的问题 | 读 |
| --- | --- |
| 有什么 API、怎么写 | [`USAGE.md`](../../USAGE.md)（§13 是公共 API 全量索引，§14 是「现象 → 原因 → 处理」） |
| 能做到什么程度、哪里不等价 | [`docs/COMPATIBILITY.md`](../../docs/COMPATIBILITY.md)（全文按 `实测` / `推断` / `猜测` 标注） |
| 从 UniTask 迁过来差在哪 | [`docs/MIGRATION.md`](../../docs/MIGRATION.md) |
| 本项目的运行期教训 | [`docs/mozi/local/LESSONS.md`](../../docs/mozi/local/LESSONS.md) |

文档是索引，源码与可复跑命令才是权威；两者冲突时跑 `./scripts/authority.sh` 并在回复里写明冲突。

## 1. 五条硬规则

1. **命名空间是 `Next.Tasks`，永不新建 `Next.Task`。** 后者会让 `namespace Next.Tasks` 里的 `Task` 解析成同级命名空间而不是 BCL 类型（已在本仓样例上踩过一次）。
2. **一个任务只消费一次。** 二次 `await`、`await` 后读 `Status`、二次 `Forget`、同一实例在组合里出现两次，都会抛 `InvalidOperationException`（token version mismatch）。要结果就先存下来，要两处等待就拆两个任务。
3. **pending 任务不许阻塞取结果。** `GetAwaiter().GetResult()` 抛 `Not yet completed, NextTask only allows await.`；它**不会**把活跃 promise 还池，任务照常完成。
4. **热路径只走零分配路径。** 实测：`await NextTask.Yield()` 0 B/op、`NextTask.Delay` 0 B/op、2/3/4 元 `WhenAll`/`WhenAny` 0 B/op；`Task.Delay().AsNextTask()` 168 B/op、每个线程 hop 一个池化状态对象、`RunOnThreadPool` 还多一次闭包。这些不进每帧循环。
5. **判空顺序：先真 null，后 fake null。** `(object)x == null` 认真 null 并抛 `ArgumentNullException`；`x == null` 认已销毁，返回已取消的 token / 直接取消。

## 2. 按意图选 API

| 想要 | 用 | 别用 / 注意 |
| --- | --- | --- |
| 让出到下一 Update | `await NextTask.Yield()`（最快、0 GC）；换相位 `Yield(PlayerLoopTiming.X)`；要可取消 `Yield(ct)` | — |
| 保证过了一帧再继续 | `NextFrame()` | `Yield()` 不保证 |
| 等 N 帧 | `DelayFrame(n)` | 循环 `Yield()` |
| 等时间 | `Delay(ms)` / `Delay(TimeSpan, ignoreTimeScale: true)`；精确控制用 `Delay(TimeSpan, DelayType)` | 拿 `Delay` 当周期（见 §3） |
| 等条件成立 | `WaitUntil(Func<bool>)`；带 state 的重载避免闭包 | 手写 while 循环 |
| 等固定步 | `WaitForFixedUpdate()` | 在 Update 里按帧猜 |
| 等帧末 | `WaitForEndOfFrame()`—**近似**，实现在 `LastPostLateUpdate` 末尾 | 当成与原生严格等价 |
| 等 Unity 对象 | `await op`、`await Resources.LoadAsync(...)`、`await UnityWebRequest...SendWebRequest()`（成功返回 request，失败抛 `UnityWebRequestException`） | 轮询 `isDone` |
| 桥旧协程 | `await enumerator` / `transform.MoveCoroutine()` | 见 §3 的帧数差 |
| 桥回调式 API | `AutoResetNextTaskCompletionSource<T>`；**活过任务的回调用 `CreateUnpooled()`** | 池化 source 传给外部长期持有 |
| 桥 BCL `Task` | `AsNextTask(continueOnMainThread = true/false)` | 在热路径上桥（168 B/op） |
| 全部完成 / 任一完成 | `WhenAll(...)`、`WhenAny(...)`；2/3/4 元零分配 | 异构 `WhenAny` 只拿获胜者的值，要全值用 `WhenAll` |
| 预算 | `Timeout(...)` 默认**墙钟**；要游戏时间传 `DelayType.DeltaTime` | 以为 `Timeout` 会中止源 |
| 真中止源 | `CancelAfter` + `WithCancellation` | `Timeout` 只停等待 |
| 取消变数据 | `SuppressCancellationThrow()` | try/catch 里吞 OCE |
| 确定性 fire-and-forget | 返回 `NextTask`/`NextTaskVoid`，异常走 `NextTaskScheduler.UnobservedTaskException`，入口调 `Forget()` | `async void`（异常走 Unity 全局，不进 Unobserved） |

`DelayType`：`DeltaTime`（受 `timeScale`）／`UnscaledDeltaTime`／`Realtime`（墙钟）。`PlayerLoopTiming`：`Update`、`FixedUpdate`、`PostLateUpdate`、`LastPostLateUpdate`。

## 3. 语义陷阱

- **结果优先**：源已完成就交付，同一 tick 的取消/超时不会吃掉已有结果。
- **取消在下一个 player loop tick 才观察到**（无同步短路）。唯一例外：`IEnumerator.WithCancellation` 对创建时已取消的 token 立即返回 `Canceled`。
- **`WithCancellation` 只停止等待**：源被交给 fire-and-forget 路径消费，它还在跑。
- **协程桥接整体比 Unity 自身慢约一帧**（实测 `yield return null` ×3：Unity 3 帧 / NextTask 4 帧）；每步间隔仍是每帧一次。别拿原生协程的帧数当断言基准，除非先在 PlayMode 里逐帧对照。
- **不认识的 `YieldInstruction` 会抛 `NotSupportedException`**：改 `NextTask.Delay` / `WaitUntil`，或 yield `CustomYieldInstruction`。
- **IL2CPP 下不要 `yield return new WaitForSeconds(...)`**：桥接要反射读 `m_Seconds`，裁剪后会 `Cannot read WaitForSeconds.m_Seconds`。用 `NextTask.Delay(seconds)`。
- **周期任务按绝对 deadline 排**：`WaitUntil(() => clock >= next)` 后在循环末尾 `next += period`。实测 `await Delay(period)` 跑 14 个 200 ms 周期后迟 113~118 ms（每周期累积半帧）。
- **`timeScale = 0` 或编辑器暂停时 `Delay` 不走**：用 `ignoreTimeScale: true` / `Realtime`，并确认 `PlayerLoopHelper.IsTimingInstalled(...)`。
- **`TaskTracker` 默认关闭**：`Count == 0` 可能什么都没测。Editor 开 `Window/NextTask/Task Tracker` 或 `TaskTracker.Enabled = true`；宿主断言要靠 `NEXTTASK_TASK_TRACKING` 编译符号才会真的变红。

## 4. 线程

默认全在主线程，普通 `await` 由 player loop 泵出；离开与回来都必须显式 hop：

```csharp
await NextTask.SwitchToThreadPool();          // 之后在池线程
var bytes = await NextTask.RunOnThreadPool(() => Compress(payload)); // 取消只在动作开始前生效
await NextTask.SwitchToMainThread();          // 回到 player loop，至少占一个 tick，取消在主线程抛 OCE
var data = await Task.Run(() => Load(path)).AsNextTask(); // 默认续体回主线程
```

- 池线程上不碰 Unity API。
- 工作线程上完成的 `AutoResetNextTaskCompletionSource` 续体就在该线程执行，要回主线程自己 hop。
- hop 不是零分配路径。

## 5. 服务端形态（无 UnityEngine）

```csharp
PlayerLoopHelper.InitializeManual();
while (running)
{
    HandleMessages();
    PlayerLoopHelper.Pump();   // 跑四个 timing 并推进帧号；Pump(timing) 只跑一个、不推进
}
```

时钟走单调 `Stopwatch`（三种 `DelayType` 故意重合），`NextTaskClock.Provider` 可整体换成回放/定步长仿真时钟；无处可抛的异常进 `NextTaskLog.Sink`。一个进程一个世界线程是硬约束，饱和点由处理器工作量决定，不靠加线程解决。

## 6. 在本仓库改库代码

| 命令 | 证明什么 |
| --- | --- |
| `./scripts/authority.sh` | Roslyn 全项目编译 + 宿主测试；**辅助扫描器与工具链冲突时的裁决基准** |
| `./scripts/verify.sh [il2cpp]` | 宿主行为 + `NEXTTASK_TASK_TRACKING` 真断言一趟 + `ENABLE_IL2CPP` 条件编译分支 |
| `./scripts/ci.sh` | CI 同款全流程（含 bench 自检） |
| `./scripts/server-tests.sh [full]` | `NEXTTASK_NETCORE` 手动构建 + 行为 + 分配预算 |
| `./scripts/unity-tests.sh [EditMode\|PlayMode]` | 真 Unity（需 license；`UNITY=` 指编辑器，默认 `/Applications/Unity/Unity.app/Contents/MacOS/Unity`） |
| `./scripts/bench.sh` | 分配/耗时预算，**超预算直接非零退出** |
| `./scripts/unity-build.sh <platform>` | 打包门 |

改代码时的坑：

- **新建 `.cs` 后 Unity 生成的 `*.csproj` 里还没有它**，扫描器于是对每个兄弟类型报 CS0246/CS0103（复现：把能编译的旧文件复制成新名字，立刻 113 条错）。先跑一次 `Unity -batchmode -quit -projectPath src/NextTask` 重生成工程文件，判定仍以 `authority.sh` 为准；不要把这些假错写进报告。
- **零分配断言的热身要和测量同规模**（100k 热身再测 100k），否则 runner 首次扩容的一次性成本会冒充泄漏。
- **动既有语义前先跑它的用例并读注释**：本仓已有用例专门钉住「被移除的快路径」，凭「这次不一样」重加会立刻变红。
- **测试里取消/放弃类用例必须 `[TearDown]` 断言 `TaskTracker.Count == 0`**，否则未消费任务污染后续断言。
- **公共 API 变了要三处同步**：`USAGE.md` §13 索引、对应章节、`Samples~/BasicUsage/BasicUsageSample.cs`（`Samples~` 由宿主编译，API 脱节会让构建失败）。
- **改默认语义先 grep 旧契约关键词扫全仓文档**：只改手边那份会留下六处旧说法（已发生过）。

## 7. 交付前自检

- [ ] 每个 await 只消费一次，没有阻塞 `GetResult()`。
- [ ] 热路径上没有 `AsNextTask()`、线程 hop、闭包、数组组合。
- [ ] 取消路径都带 token；销毁对象用 `GetCancellationTokenOnDestroy()`；判空按真 null → fake null。
- [ ] 结论标了 `实测` / `推断` / `猜测`：Unity 侧没跑过就不写「实测」；IL2CPP 条件编译通过 ≠ 真机验证。
- [ ] 周期任务是 deadline 制；没有用 `Delay` 当周期。
- [ ] 改了行为就跑 §6 里对应的命令，并把输出留在回复里。
