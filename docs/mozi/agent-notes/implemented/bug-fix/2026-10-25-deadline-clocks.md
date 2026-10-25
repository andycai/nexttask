# Agent Note: 时间等待用绝对截止时刻，时钟由调用方选

Status: implemented

## 问题

NextTask 的时间等待有两条实现：`await IEnumerator` 的 `WaitForSeconds` 比较绝对时间戳
（`Time.timeAsDouble`），而 `Delay` 与 `Timeout` 逐帧累加 `Time.deltaTime`。同一句“等 N 秒”因此有两种
精度。

累加式计时有两个单向错误，都指向“晚到或不到”：

1. **卡顿被钳掉。** Unity 把 `Time.deltaTime` 钳到 `Time.maximumDeltaTime`（默认 0.333s）。一次 5 秒停顿
   只能推进 0.333 秒预算，于是 2 秒的 `Timeout` 会晚到约 4.7 秒——恰好是最需要看门狗的场合。
2. **暂停时永不结束。** `Time.timeScale = 0` 时 `Time.deltaTime` 为 0，`Timeout(50ms)` 永远停在 Pending。
   看门狗在暂停时停止计时，就不是看门狗。

另有一个可用性缺口：库只有 `ignoreTimeScale` 布尔，没有“按墙钟”这个选项，而“加载超时应该按墙钟算”是
最常见的一类调用。

## 决策

时间等待一律比较**创建时固定下来的绝对截止时刻**，时钟由 `DelayType` 显式选择：

- `NextTaskClock.Now(DelayType)` 是唯一的时钟入口：`DeltaTime` → `Time.timeAsDouble`，
  `UnscaledDeltaTime` → `Time.unscaledTimeAsDouble`，`Realtime` → `Time.realtimeSinceStartupAsDouble`。
- `DelayPromise` 存 `deadline` + `delayType`，`MoveNextCore` 只比较 `Now(delayType) >= deadline`；
  仍然跳过创建帧。
- `RacePromise`（`WithCancellation` / `Timeout` / `SuppressCancellationThrow` 共用的赛跑引擎）存
  `timeoutDeadline` + `timeoutType`，在 `Create` 里一次算出截止时刻。
- `Timeout` **默认 `DelayType.Realtime`**：暂停中的游戏仍然超时。要游戏时间语义就显式传
  `DelayType.DeltaTime`。
- `Delay` 默认保持 `DelayType.DeltaTime`（向后兼容），`ignoreTimeScale: true` 映射到
  `DelayType.UnscaledDeltaTime`；原布尔重载保留并委托到新重载。

## 曾考虑的替代方案

- **只把 `Timeout` 换成 `Time.realtimeSinceStartup`，不动计时方式**：能过 `timeScale = 0` 的验收，
  但卡顿被钳掉的缺陷原样保留（realtime 时钟配累加 delta 甚至更错，两个时间源混用）；否决。
- **保留累加，改用 `Time.unscaledDeltaTime` 累加**：`unscaledDeltaTime` 同样受帧间隔钳制影响，
  且仍然看不见暂停之外的长时间停顿来源；否决。
- **`Timeout` 默认 `DeltaTime`，把 realtime 做成可选**：改动最小，但默认值在暂停时失效，而
  “超时保护”最常见的用法就是防止某个 await 永远不结束；默认安全优于默认兼容。项目用户量为零，
  破坏性变更的成本此刻最低；否决。
- **用协程/`WaitForSecondsRealtime` 实现真墙钟**：引入第二个驱动面，且 `WaitForSecondsRealtime`
  不可取消；否决。

## 后果

- `Delay` / `Timeout` 的默认时钟语义变了：`Timeout` 在 `timeScale = 0` 时现在会超时（这是修复，
  也是破坏性变更，已写进 `CHANGELOG.md` 与 `docs/USAGE.md`）。
- 每个 `DelayPromise` 从 `float`×2 变成 `double`×1 + `DelayType`；每个 `RacePromise` 同理。
  分配不变（仍 `0 B/op`，`scripts/bench.sh` 自检未变）。
- 精度只受所选时钟自身限制：host 时钟 `double`，不会再有一帧 `float` 累加的舍入漂移。
- 回归执行者：`Tests.cs` 用例 3a（`PumpHitch(5f)` 必须让 `Delay(2s, Realtime)` 完成）与
  `Tests.Cancellation.cs` 用例 31a/31b/31c（卡顿耗尽墙钟预算、`timeScale = 0` 仍超时、
  `DelayType` 选择时钟）。`HostLoop` 增加 `TimeScale` 与 `PumpHitch` 两个装置，
  分别模拟暂停与 Unity 的 `maximumDeltaTime` 钳制。
- **截止时刻在非主线程创建时推迟到首个 tick 解析**：`DelayPromise.Create` 原本无条件读 Unity 时钟，而相邻的
  `Time.frameCount` 读取有 `IsMainThread` 保护——`RunOnThreadPool` 的续体创建 `Delay` 正是这种形状，且本系列
  之前的实现只在 `MoveNextCore`（主线程）读时钟。改为：主线程创建时立即算截止时刻，否则置 `deadlinePending`
  并在第一个 tick（必然在主线程）解析。代价是预算从首个 tick 起算，不足一帧。
- 不覆盖：`Time.maximumDeltaTime` 在真机上被项目自行调小/调大的情形——绝对截止时刻不受该设置影响，
  这正是修复点；真机验证仍归 `docs/COMPATIBILITY.md` 的未验证格。`Time.*AsDouble` 在非主线程抛不抛异常
  未实测（宿主 stub 是普通静态字段，复现不出 Unity 的线程规则），所以上面那条是防御性修复而非实证修复。
