# Agent Note: 服务端形态是编译期接缝，不是另一份实现

Status: implemented

## 问题

库里三处硬依赖 Unity：player loop 的注入与驱动（`PlayerLoopHelper`）、等待用的时钟
（`NextTaskClock` 读 `Time.*`）、以及无人可抛的异常落到 `Debug.LogException`。在 Unity 之外使用它，
曾经只有一条路：把宿主测试用的 `Stubs.cs` 搬过去，自己伪造一个 `PlayerLoopSystem` 树再装作引擎在跑。
那条路的产物是一份 Stub，不是适配层——它把「时钟」「帧号」「日志」全部固定成测试用的假值，调用方无法替换，
也无法解释「服务端里 Delay 到底按什么时间算」。

## 决策

用**一个条件编译符号** `NEXTTASK_NETCORE` 开三个接缝，其余源码完全共享；不为服务端 fork 一份 Runtime。

1. **注入与驱动**：Unity 构建走 `[RuntimeInitializeOnLoadMethod]` + `PlayerLoop.SetPlayerLoop`；
   手动构建新增 `PlayerLoopHelper.InitializeManual()`（自建四个 runner，不碰任何全局树）与
   `PlayerLoopHelper.Pump()`（跑四个 timing 后推进帧号）。`Pump(PlayerLoopTiming)` 只跑一个 timing、
   **不**推进帧号，用于单独驱动 FixedUpdate。
   `IsInstalled` / `IsTimingInstalled` / `EnsureInstalled` / `LastUnrepairableHeader` 在手动构建里保留同名成员：
   手动构建没有外部树可被替换，"已安装"就是"runner 数组已发布"，`LastUnrepairableHeader` 恒为 null。
   启动代码因此只有一份。
2. **时钟**：`NextTaskClock` 从 internal static 改成 public static，并加两个接缝：
   `Provider`（`Func<DelayType,double>`，默认 Unity 读 `Time.*`，手动构建读单调 `Stopwatch`）与
   `CanReadNow`（Unity 是"主线程"，手动构建恒为 true，因为停止读引擎时钟）。
   `NextTaskClock.Frame` 抽象帧号，手动构建由 `Pump()` 递增。
   原来三处 `PlayerLoopHelper.IsMainThread ? Time.frameCount : -1` 与 `!IsMainThread` 全部改读这两个接缝——
   手动构建里 `IsMainThread` 仍只对世界线程为真，但"能不能此刻读时钟"不再等价于"是不是主线程"。
3. **日志**：新增 `NextTaskLog`（`Sink` 可替换；Unity 写 `Debug.LogException`，手动构建写 stderr），
   `NextTaskScheduler` 与 `PlayerLoopHelper` 的五处 `Debug.LogException` 改为经它转发。
4. **被排除的部分**：`UnityAwaiters`（`AsyncOperation` / `IEnumerator` / `UnityWebRequest`）与
   `CancellationTokenExtensions.GetCancellationTokenOnDestroy` 在手动构建里整文件 `#if !NEXTTASK_NETCORE`。
   这些能力没有引擎对象就没有意义，保留一份 mock 只会让调用方以为它们在服务端可用。
5. **验证**：新增 `src/NextTask.NetCore`（net8.0 + netstandard2.1，含同一批 `Runtime/**/*.cs`）与
   `src/NextTask.ServerTests`（显式 `Pump()` 的行为套件 + 代价表），脚本 `scripts/server-tests.sh`，
   并接进 `scripts/ci.sh`。Unity 侧宿主套件（`src/NextTask.NetCoreTests`，stub UnityEngine）**未改一行**，
   继续用真注入的 player loop 验证默认构建——两种构建因此各有一条证据链。

## 曾考虑的替代方案

- **把 Unity 依赖抽成接口（`IClock`、`IPlayerLoop`）由调用方实现**：能力上更强，但会让每一次 `Delay` 多一层
  虚调用，并在 Unity 这条唯一真正重要的热路径上引入间接层；服务端需要的只是"换个时钟"，不需要运行时多态。
  用编译期符号 + 一个 `Func` 接缝，热路径在 Unity 侧没有变化（`Provider` 为 null 时仍直接读 `Time.*`）。
- **让库在服务端跑在 `SynchronizationContext` 上**（UniTask 的做法）：这要求调用方实现一个 pump，
  而且续体走 `Post` 就丢了「本帧还是下一帧」的相位——`NextFrame` / `DelayFrame` 会退化成"下一个 Post"。
  显式 `Pump()` 保住相位，代价是调用方必须自己 tick。
- **`mainThreadId` / `runners` 改成实例（多世界）**：这不是"服务端能不能用"的一部分，而是"能不能多世界"，
  会改动 Unity 侧全部调用点的语义。已记为明确未覆盖项，将来要做应该是一次独立决策。
- **`TaskPool` 换成时间轮以降低每 tick 轮询成本**：实测约 43 ns/等待/次（1k 与 200k 停放同斜率），
  10 万并发等待约 4 ms/帧。当前不构成瓶颈，先记录成本而不是先改结构。

## 后果

- `NEXTTASK_NETCORE` **不是一个已发布的二进制/包**：它只是仓库内的第二个构建目标（`src/NextTask.NetCore`）。
  要给别人用，得先决定打包与版本策略，这一步没有做。
- 一个进程只能有一个世界线程：`mainThreadId`、`runners`、`TaskPool` 都是静态。跨线程 hop 与
  `Task.AsNextTask()` 会回到那条线程（实测），但第二个世界线程做不到。
- `NextTaskClock` 从 internal 变 public：这是对外 API 的扩大，`Provider` 与 `Frame` 一起进来。
  目前只有 `Provider` 是给调用方的（`Frame` 仍是 internal）。
- 手动构建里三种 `DelayType` 故意重合（都读同一个 `Stopwatch`）：没有引擎 tick 就没有"被缩放的时钟"。
  需要区分时用 `Provider` 自己实现。
- 执行者分两层：`src/NextTask.ServerTests`（`./scripts/server-tests.sh`，53 项；加 `full` 时 57 项）
  钉住语义；`scripts/ci.sh` 每趟跑 `full`，因此"手动构建能编译且行为正确"不再是口头声明。
  代价表（`dotnet run --project src/NextTask.ServerTests -- bench`）另有一条硬预算：100k `await Yield()` 必须 0 B，
  超了进程非零退出。
- 试用（`src/NextTask.ServerSample`）反过来改了 API 一处：`NextTaskLog` 的写入口从 internal 变 public
  （`NextTaskLog.Error(Exception)`）。理由与 `Sink` 对称——既然允许替换接收方，就必须允许调用方把**自己**捕获的
  异常送进同一条通道；否则服务端只能自己 `Console.Error.WriteLine`，两条日志路径。同类修正不需要新决策，
  因此写进本条而不是新开一条。
- 试用暴露的不是缺陷，而是必须写进文档的用法约束：`await Delay(period)` 当周期会累积漂移（200 ms 周期实测
  14 次后迟 113~118 ms），按 deadline 排才稳定（迟 1~9 ms）。已写入 `docs/COMPATIBILITY.md`。
- 与 [PlayerLoop 安装状态是租约，不是一次性初始化](2026-10-25-player-loop-ownership.md) 的关系：那条讲
  "外部把 loop 换掉后不能假装还在工作"，只在 Unity 构建成立；手动构建没有外部树，`IsInstalled` 退化成
  "数组已发布"。两者共用 `Initialize`/`EnsureInstalled` 的入口形状，但失效模式不同，不合并。
