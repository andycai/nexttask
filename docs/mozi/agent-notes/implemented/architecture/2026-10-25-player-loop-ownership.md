# Agent Note: PlayerLoop 安装状态是租约，不是一次性初始化

Status: implemented

## 问题

`PlayerLoopHelper` 用一个静态 `runners` 数组记住注入的 runner，并把“数组非空”当作“已初始化”。
但 Unity 的 player loop 是**可被任何一方替换**的全局结构：退出 play mode 会还原默认树，ECS 框架、
性能分析工具和项目自己的启动代码都可能调用 `PlayerLoop.SetPlayerLoop(...)`。替换之后：

- `runners` 仍指向原对象，`AddAction` 照常成功，任务进入一个没人泵的队列；
- 任务永远 `Pending`，没有异常、没有日志、没有诊断出口；
- `RuntimeInitializeOnLoadMethod` 的 `Init()` 因为 `runners != null` 直接返回，连下次进入 play mode
  都不会修复。

宿主探针实测：把 loop 换成默认树后创建的 `DelayFrame(1)` 在 3 个 tick 后仍是 `Pending`。

## 决策

安装状态每次使用时判断，而不是初始化时记一次：

1. `PlayerLoopHelper.IsInstalled` 递归扫描当前 loop，四个 runner（`Update`、`FixedUpdate`、
   `PostLateUpdate`、`LastPostLateUpdate`）全在才算健康。runner 注入在 header 内部（`LastPostLateUpdate`
   还和 `PostLateUpdate` 共处同一 header），所以只扫顶层会因为“找不到”而误报。
2. `PlayerLoopHelper.IsTimingInstalled(PlayerLoopTiming)` 让诊断能指出**哪个**时机不见了。
3. `PlayerLoopHelper.EnsureInstalled()` 是幂等的重装入口：健康时返回 `false` 且不做任何改动；不健康时
   对当前 loop 重新执行 `Initialize`，**复用** 已有 `PlayerLoopRunner` 实例，因此替换前已经排队的任务
   不会丢。
   `Initialize` 本身也是原子的：runner 数组先在局部构建，`PlayerLoop.SetPlayerLoop` 成功之后才发布到静态字段——
   Unity 会拒绝畸形 loop 并抛异常，提前发布会让 `AddAction` 在“没有 loop 泵”的状态下照常接受任务。
   它先校验 `Update` / `FixedUpdate` / `PostLateUpdate` 三个 header 全都在，**再**创建或复用任何 runner：
   旧写法边插入边建 runner，第二个 header 缺失时会留下半初始化的 `runners`，随后 `AddAction` 静默接受任务
   ——与它要修的缺陷同形。无法注入的 loop 上它返回 `false`、不改状态，并用 `LastUnrepairableHeader` 指出
   缺哪个 header，而不是抛异常（它被 `Init()` 调用，异常会落在 runtime-init 回调里）。修复成功后会顺带
   重试一次未观察异常的 drain，避免“loop 失联期间排队的异常”等下一次无关发布才被发出。
4. `Init()`（`RuntimeInitializeOnLoadMethod`）改为调用 `EnsureInstalled()`：重新进入 play mode 时，
   “静态数组非空”不再是跳过注入的理由。
5. 检测保持**显式**：`AddAction` 每条任务都扫一遍 loop 会把一次性扫描变成热路径成本；与其在热路径上
   交税，不如让调用方在怀疑 loop 被替换时调一次 `EnsureInstalled()`（启动代码、ECS 初始化之后）。

## 曾考虑的替代方案

- **`AddAction` 里每条任务都校验 loop**：能在任务层面立刻发现失联，但这是每帧数千次的路径，扫描
  4 个类型的子树不可接受。否决。
- **自动自愈（发现失联就重装）**：看似方便，实际会把“第三方正在重建 loop”的中间态当成故障去改写它，
  并在 `AddAction` 里引入玩家不可控的重入（重装会调用 `SetPlayerLoop`）。否决；留给调用方显式决定。
- **启动时缓存一个“loop 指纹”并在 tick 里比较**：需要在 runner 里注入额外逻辑，而且指纹本身也会被
  替换；不如让 `IsInstalled` 在需要时算。
- **只提供文档说明“别替换 loop”**：ECS 与工具链不受本库控制，文档约束不住它。否决。
- **用 `PlayerLoopSystem.updateDelegate` 是否仍等于 `runner.Run` 来判定**：只能判定单个系统，且第三方
  可能包装 delegate（转发调用），会误报为健康。按类型扫描更诚实。

## 后果

- `PlayerLoopHelper` 多三个公开成员（`IsInstalled`、`IsTimingInstalled`、`EnsureInstalled`）与一次 O(4×树)
  的无分配扫描；该扫描只在 `Init()` 与调用方显式请求时发生，不进热路径。
- `EnsureInstalled()` 复用 runner 实例，因此“重装不丢队列”是结构保证，不是额外补偿逻辑。
- 仍然存在一个**未覆盖窗口**：loop 被替换后、调用方调用 `EnsureInstalled()` 之前创建的任务会一直
  `Pending`。库不做自动自愈（见否决项），这个窗口是显式契约的一部分，必须在文档里写明。
- 无法注入的自定义 loop（缺标准 header）只能被识别、不能被修复；此时库保留“任务会挂起”的既有现实，
  但不再把它伪装成已修复，也不再半初始化。
- 三个新成员都是主线程 API（读写 `PlayerLoop.GetCurrentPlayerLoop`/`SetPlayerLoop`），已在 XML 注释与
  `docs/USAGE.md` 写明。
- `IsInstalled` 每次读一次 loop 快照（自建扫描不分配，`GetCurrentPlayerLoop` 自身的分配随 Unity 版本而异），
  不要每帧调用。
- 执行者分两层：`src/NextTask.NetCoreTests/Tests.PlayerLoop.cs`（共享进程：失联任务确实 Pending、
  健康检查能识别、重装后旧队列与新任务都能完成、只缺一个 runner 的部分替换也能识别与修复、缺标准 header
  的 loop 返回 `false` 而不抛且指出缺哪个、tracker 归零）；`dotnet run … -- looprepair`（**独立进程**：
  进程内 `runners` 初始为 null，才能观察“失败的重装是否留下 runner 状态”。共享进程里 `runners` 早已被前面
  的用例填满，半初始化在那一层不可观测——这条探针是为该盲点存在的，已验证删掉原子性/补发逻辑会让它变红）。
- 与 [池化对象的租约、代际与回调重入](2026-10-25-pooled-lifecycle-lease.md) 的关系：那条讲“池化对象
  换租客后旧引用不能污染新租户”，这条讲“全局 loop 换主人后旧 runner 不能假装还在工作”。两者共享
  “陈旧引用必须先验证再用”的判据，但对象与失败模式不同，不合并。
