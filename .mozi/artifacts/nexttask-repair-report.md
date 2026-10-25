# NextTask 完整修复报告

> 状态：待实施、待复现的修复建议报告；不是代码修复完成报告，也不是生产准入证明。
>
> 审查源码基线：`232c4e2ea4474fb576038827a809cfeccc4caf11`；所有行号均绑定此基线，源码变化后须重新核对。
>
> **工作区漂移警告：** 本次报告整理期间，最终 `git status --short` 已出现运行时、宿主测试和 `scripts/verify.sh` 的其他改动，以及新增 `Tests.Lifecycle.cs`。这些不是本报告作者执行的源码修改，来源与正确性未在本轮裁决。本报告不代表这些改动仍有同样缺陷，也不代表它们已修复；后续必须冻结新候选并逐项重验。
>
> 证据来源：同一会话上轮只读审查（含实际命令执行）；本轮仅整理文档并验证文档完整性，没有重跑宿主行为测试、基准或 Unity 测试。
>
> 记录日期：2026-10-25（按本轮用户提供的 Asia/Shanghai 时间记录）。
>
> 关联历史方案：[nexttask-upgrade-spec.md](nexttask-upgrade-spec.md)、[phase-d-design.md](phase-d-design.md)。本报告补充其后发现的风险，不覆盖既有文档、不修改既有已确认方案；文中的新增设计均为建议，未冻结 API、未授权实施。后续正式架构决策按 `docs/mozi/agent-notes/README.md` 记录为 Agent Note，本报告不替代决策记录。

## 1. 执行摘要

### 1.1 结论

**当前不允许把 NextTask 作为大型手机游戏的 UniTask 生产替代品直接上线。**

原因不是 API 数量不足，而是对象池、同步 continuation、旧回调和异常清理之间仍存在高风险生命周期路径。至少有以下 P1 项必须先通过确定性回归：

1. 固定元数 `WhenAll` 的旧 child 回调可能读写新租客。
2. 数组 `WhenAny` 的内联 continuation 重入可能使新租客永久 Pending。
3. 数组 `WhenAll` 的同步早故障可能不再接管后续 child。
4. `EnumeratorPromise` 异常/取消清理可能污染新租客或使任务永久 Pending。
5. `AsyncUnitSource` 缺少独立租约版本，旧 wrapper task 可能消费新租客。
6. `await IEnumerator` 对真实 Unity `AsyncOperation` 等 `YieldInstruction` 存在兼容缺口。

这些问题是从源码执行路径追溯得出的，除特别标注外均为**推断**，不是本轮新增复现测试的实测结果。

### 1.2 可以确认的正面事实

- 宿主三趟验证 `./scripts/verify.sh il2cpp` 通过，包括默认测试、`NEXTTASK_TASK_TRACKING` 专项和 `ENABLE_IL2CPP` 条件编译路径。
- `./scripts/bench.sh` 通过；宿主环境测得 `Yield` 100,000 次为 0 B/op，固定元数 `WhenAll`/`WhenAny` 的若干路径为 0 B/op。
- `python3 docs/mozi/scripts/check.py` 通过，报告生成前知识层检查为 37 项通过。
- `./scripts/release-check.sh` 通过。
- Unity EditMode 13/13、PlayMode XML 19/19；但 PlayMode Editor 随后段错误，项目测试脚本退出码为 1。因此不能把 Unity 全量验证记为完整通过。
- 工作区在审查结束时仍为干净状态，无源码、测试或配置改动。

### 1.3 不能据此宣称的结论

- `ENABLE_IL2CPP` 条件编译通过不等于 IL2CPP ARM64 真机通过。
- 宿主 stub 测试通过不等于真实 Unity PlayerLoop、渲染时序、资源释放和移动后台行为通过。
- NextTask 尚未与 UniTask 2.5.11 在相同 Unity 版本、相同构建配置、相同目标手机和相同业务负载下完成对照，因此不能宣称整体性能超过 UniTask。

---

## 2. 证据规则与范围

### 2.1 证据等级

本文“审查实测”均指同一会话上轮在上述基线执行的测试；本次落盘没有重跑这些命令。`/tmp` 产物属于临时证据，可能被系统清理，后续验收需重新运行并把带 SHA、环境和退出码的完整日志归档。

证据中的 `Runtime/` 均指 `src/NextTask/Assets/Plugins/NextTask/Runtime/`；未带目录的运行时文件名亦按此目录解析，`Stubs.cs`、`Tests*.cs` 指 `src/NextTask.NetCoreTests/`，除非明确标出 Unity Tests 路径。

- **实测**：审查阶段实际运行命令或读取测试产物得到的结果。
- **推断**：由当前源码、调用路径和已有测试覆盖追溯出的行为，需要新增复现确认。
- **猜测**：尚无足够代码或运行证据，需要目标环境实验才能裁决。

报告中的每个 finding 均注明等级。不能把“已有测试全绿”解释为未覆盖路径安全。

### 2.2 覆盖范围

已审查：

- `src/NextTask/Assets/Plugins/NextTask/Runtime/` 下自有运行时代码。
- `CompilerServices/AsyncNextTaskMethodBuilder.cs`、`TaskTracker.cs`、Editor Tracker 窗口。
- `src/NextTask.NetCoreTests/` 宿主测试、stub、基准和测试脚本。
- Unity EditMode/PlayMode 测试入口及相关测试。
- `README.md`、`docs/USAGE.md`、`docs/COMPATIBILITY.md`、`docs/MIGRATION.md`、`docs/RELEASING.md`。
- CI、发布检查、包元数据和既有 `.mozi/artifacts/` 方案文档。

未覆盖为实机证据：Android/iOS IL2CPP ARM64、HybridCLR 热更运行、真实渲染后截屏时序、移动系统后台恢复。

---

## 3. 风险总表

| ID | 优先级 | 类别 | 状态 | 影响 | 处置 |
|---|---|---|---|---|---|
| R-01 | P1 | 固定元数 `WhenAll` 旧回调污染新租客 | 推断 | 新组合错误失败、错误消费或结果错乱 | 修复代际安全订阅；新增 2/3/4 元回归 |
| R-02 | P1 | 数组 `WhenAny` 内联重入后新任务永久 Pending | 推断 | 任务永不完成，业务流程挂死 | 回调执行期间禁止回池或禁止旧回调继续访问实例 |
| R-03 | P1 | 数组 `WhenAll` 同步早故障遗漏后续 child | 推断 | child 不归池、Tracker 残留、故障丢失 | 结算后仍建立 drain/Forget 所有权 |
| R-04 | P1 | 协程异常清理污染重租 promise | 推断 | 新协程被清空，任务永久 Pending | 异常发布前先隔离旧状态或延迟回池 |
| R-05 | P1 | 协程取消时 `Dispose` 抛错导致 Pending | 推断 | 任务无终态、嵌套栈未完整清理 | 每层清理隔离异常，保证终态和诊断 |
| R-06 | P1 | `AsyncUnitSource` 无独立 lease version | 推断 | 旧 wrapper 可观察/消费新租客 | wrapper 自有代际号，内外 token 分离 |
| R-07 | P1 | 协程桥接不支持真实 `AsyncOperation` yield | 推断 | 迁移的普通协程直接抛 `NotSupportedException` | 明确支持/不支持边界，补真实 Unity 测试 |
| R-08 | P2 | wrapper fault/cancel 路径不回池 | 推断 | 池利用率下降，保留旧 source 引用 | `GetResult` 完成异常时 finally Release |
| R-09 | P2 | `WhenAny` 败者故障静默吞掉 | 推断/已声明语义 | 线上故障不可见 | 可配置 loser fault sink，默认策略文档化 |
| R-10 | P2 | 手动完成源 producer 无租约 token | 推断/契约缺口 | 旧 SDK 回调可完成新租客 | 强制一次性门、解绑回调或提供 lease API |
| R-11 | P2 | PlayerLoop 被外部重设后旧 runner 不再驱动 | 推断 | 任务挂起且缺少明显错误 | 提供重装/健康诊断和集成测试 |
| R-12 | P2 | 移动 pause/background 时间语义未定 | 推断/产品缺口 | Delay、Timeout 行为跨设备不一致 | 先定产品契约，再做 Android/iOS 真机矩阵 |
| R-13 | P2 | `WaitForEndOfFrame` 文档承诺超过证据 | 实测+推断 | 截屏、渲染后逻辑可能误迁移 | 改为近似或按 Unity 版本提供真实 end-of-frame 路径 |
| R-14 | P2 | 迁移文档与当前 API/基准不一致 | 实测 | 迁移代码和性能判断错误 | 发布前统一文档并加入一致性检查 |

---

## 4. P1 详细修复设计

### R-01：固定元数 WhenAll 的旧回调污染新租客

#### 现象与根因

`WhenAllPromise2/3/4` 的静态 callback 保存 `this`，`DoneN` 直接读取 promise 字段中的 awaiter。失败后，调用方消费聚合任务会触发 `Return`，清理字段并把 promise 放回池；旧 child 仍可能完成并调用旧 callback。下一租客重用同一个 promise 后，旧 callback 读取的是新租客的 awaiter。

证据位置：

- `Runtime/NextTask.WhenAll.cs:132-145`：失败和完成计数。
- `Runtime/NextTask.WhenAll.cs:178-185`：回池和字段重置。
- `Runtime/NextTask.WhenAll.cs:192-243`、`256-323`、`339-423`：固定元数 callback 与 `DoneN`。

#### 触发序列

1. 创建 `old = WhenAll(A, B)`，A/B 均 Pending。
2. A 失败，old 进入 Faulted。
3. 消费 old，使 promise 回池。
4. 创建 `next = WhenAll(C, D)`，重用同一个 promise。
5. B 完成，旧 callback 进入同一个 `Done2`，但字段已指向 D。
6. D Pending 时，next 可能错误 Faulted；D 已完成但 callback 尚未执行时，旧 callback 可能提前消费 D。

#### 修复方案

推荐统一复用数组组合器的“订阅节点 + 单调 generation”思想，但不能只在 callback 入口检查 generation：

1. 每个固定元数 child 使用独立的 pooled subscription node。
2. node 保存旧租客的 promise、child source、child token、child index、generation。
3. callback 先复制并清空 node 状态，再归还 node；promise 入口验证 generation。
4. promise 失败后仍必须接管剩余 child 的消费责任，不能只停止订阅。
5. promise 回池前，必须使旧 subscription callback 变成纯 drain/no-op，不再访问可复用字段。
6. 完成聚合 core 时避免在同一调用栈中继续访问可能已被用户 continuation 重租的 `this`；必要时用 active-callback 计数延迟回池。

#### 验收

- 2/3/4 元 `WhenAll`，fault-first、cancel-first、middle-fault 全部覆盖。
- 旧 child 完成后，新组合仍只受自己的 child 影响。
- 每个 child 最多消费一次；Tracker 回到场景基线。
- 同步完成、异步完成、异常、取消均通过宿主和 Unity 可用路径。

---

### R-02：数组 WhenAny 内联重入导致新租客永久 Pending

#### 现象与根因

`ArrayCombinePromiseBase.OnSourceCompleted` 在 generation 检查后调用 `OnOneCompleted`。typed `WhenAny` 先 `SettleWith`，这可能同步执行用户 continuation。用户 continuation 可以消费旧组合、立即重租同一 promise。旧 callback 返回后继续执行 `Bump`，此时 `this` 已是新租客，可能把新租客标记为 settled，却没有设置新租客 core 结果。

证据位置：

- `Runtime/NextTask.Combine.Array.cs:69-104`：callback 入口和 `Bump`。
- `Runtime/NextTask.Combine.Array.cs:117-135`：结算与计数。
- `Runtime/NextTask.Combine.Array.cs:185-195`：回池和重置。
- `Runtime/NextTask.Combine.Array.cs:314-321`：typed `WhenAny`。
- `Runtime/NextTaskSource.cs:253-258`：完成时同步调用 continuation。

#### 修复方案

优先方案：让 callback 在任何可能触发用户代码的操作前完成本次 child 的所有内部状态更新，并在调用用户 continuation 后不再访问 promise 实例。

更稳妥的方案：

1. 为组合器增加 active callback/refcount。
2. callback 进入时持有一次 active 引用；退出时释放。
3. `Return` 在 active callback 未归零时只能记录待归还，不能把实例放入可重新租用的池。
4. 不建议作为默认修复把全部用户 continuation 延迟到 PlayerLoop：这会改变已有同步完成、线程和帧阶段契约。若必须采用排队方案，应单列破坏性语义变更、比较延迟和分配，再通过明确决策批准。
5. generation 保护必须覆盖 callback 全执行区，而不是只覆盖入口。
6. 不允许旧 callback 在新租客上执行 `Bump`、`Deliver`、`SettleWith` 或读取结果字段。
7. 必须同时复核单 child `Bump → Deliver → SettleWith` 的结算认领：不能在 `Bump` 把 `settled` 置 1 后，再让 `Deliver` 调用会因 `settled == 1` 而直接返回的 `SettleWith`。仅补入口后 generation 检查不足以证明修复。

成本：active callback 计数增加状态和维护复杂度，收益是在不默认改变续体时序的前提下阻止过早复用；实际热路径成本须测量，不能预先承诺“极少量”。

#### 验收

- 单 child `WhenAny(old)` 的 continuation 内消费 old 并创建 `next`，next 只能由新 child 完成。
- 覆盖 typed/void、数组、固定元数 WhenAny。
- 覆盖同步完成和下一 PlayerLoop tick 完成。
- new task 不得永久 Pending；旧 child 不得消费新 child。

---

### R-03：数组 WhenAll 同步早故障遗漏后续 child

#### 现象与根因

`WhenAllArrayPromise<T>.Create` 和 void 版本在循环中发现 `promise.IsSettled` 后 `break`。如果输入前部已经同步 fault/cancel，后续已创建的 child 不再订阅，也没有 drain 责任。

证据位置：

- `Runtime/NextTask.Combine.Array.cs:209-232`。
- `Runtime/NextTask.Combine.Array.cs:254-279`。
- `Runtime/NextTask.Combine.cs:97-115`：已完成 child 的同步订阅路径。
- `docs/USAGE.md:534-536`：当前文档对固定元数失败后的不保证消费有说明，但数组路径文档承诺更强的接管/清理语义。

#### 修复方案

1. 创建阶段不要因为已结算就遗弃剩余 child。
2. 对每个剩余 source 建立 drain subscription，使用统一的 `Forget`/消费并上报策略。
3. 对 `FromResult` 等无 source 任务不做多余处理。
4. 对已经 fault/cancel 的剩余 child，消费结果并按既定 loser fault 策略上报或记录。
5. 如果订阅本身失败，继续处理剩余输入，不能让一个同步失败阻断所有 ownership 转移。

#### 验收

- fault/cancel 在输入首、中、尾三种位置。
- typed/void 数组、同步/异步 child。
- 聚合任务已 Faulted 后，所有剩余 child 最终都被消费或明确上报。
- `TaskTracker.Count` 回到场景基线，池中不留未解释租约。

---

### R-04/R-05：EnumeratorPromise 异常与取消清理

#### R-04 异常重入

当前异常路径为：`core.TrySetException(ex)` → 同步 continuation → promise 可能被消费并回池重租 → 旧 `MoveNextCore` 继续 `ReleaseStack(false)`。旧路径可能清空新租客 stack/depth，导致新协程永久 Pending。

证据位置：

- `Runtime/UnityAwaiters.cs:357-361`。
- `Runtime/UnityAwaiters.cs:371-384`。
- `Runtime/NextTaskSource.cs:389-419,448-454`。

修复原则：

1. 在发布可触发用户代码的完成结果前，先把旧协程 stack 与 wait 状态转移到局部变量并清空 promise 字段。
2. 或保证当前 `MoveNextCore` 完全返回后才允许回池。
3. 旧异常清理只能操作旧租约的局部状态，不能再次读取共享字段。

**关联 P2 资源风险（R-04b，推断，尚未复现）：** 当前 `ReleaseStack(dispose: false)` 仅丢弃引用。内层 `MoveNext`、`Current` 或 `keepWaiting` 抛错时，停在嵌套 yield 的外层枚举器可能未执行 `finally`，从而遗漏资源释放。源码证据为 `UnityAwaiters.cs:357-384`；不能假设 GC 会替代 Dispose 执行 iterator finally。建议先隔离旧租约栈，再逐层释放仍活跃的枚举器；每层隔离清理异常，保留最初业务 fault，不以清理异常覆盖它，二次异常进入明确诊断 sink。此为建议增加的清理契约，不宣称已与 Unity 原生停止行为完全等价。

新增验收：外层 `try/finally` + 内层抛错，验证每层清理恰好一次、原始异常保留、清理异常可见；在同一个故障 continuation 内立即创建第二个协程，新栈必须不受旧清理影响。还需用手写 `IDisposable` 与编译器 iterator 分别验证，不能只靠编译器自动执行内层 finally 的案例。

#### R-05 Dispose 抛错

取消路径先执行 `OnCancellationRequested()`，其中 `ReleaseStack(true)` 可能调用用户 `Dispose`/`finally`。若抛异常，`LoopPromise.MoveNext` 的 `core.TrySetCanceled` 不会执行；PlayerLoopRunner 只捕获并记录异常，任务可能永久 Pending。

证据位置：

- `Runtime/NextTaskSource.cs:389-397`。
- `Runtime/UnityAwaiters.cs:263-267,371-384`。
- `Runtime/PlayerLoopHelper.cs:184-195`。

修复原则：

1. 每层 Dispose 独立 try/catch，继续向外层清理。
2. 记录第一个清理异常，并保留取消终态；策略必须明确是“取消为主、清理异常进入诊断 sink”还是将清理异常作为 Faulted。
3. 无论 Dispose 是否抛错，promise 必须进入唯一终态并可回池。
4. 不允许 PlayerLoopRunner 仅日志后丢弃一个仍 Pending 的任务。

#### 验收

- 内层和外层 Dispose/finally 均抛错。
- 所有层均尝试清理。
- 任务不永久 Pending。
- 取消原因和清理异常可通过约定的诊断出口定位。

---

### R-06：AsyncUnitSource 独立租约版本

#### 现象与根因

`AsyncUnitSource` 只保存 inner source 和 `returned`，外层 `NextTask<AsyncUnit>` 继续使用 inner token。wrapper 重租到不同 inner source 后，如果 token 相同，旧 wrapper task 可通过新 inner 的 token 校验，读取或消费新租客。

**触发前提与定级：** 这里必须再次使用已经消费的旧任务，属于违反单次消费契约后的防护缺陷；不是合法单次 await 必然失败。报告将其列为租约隔离/诊断安全 P1，是因为内部 adapter 的防护不应使陈旧句柄影响新的合法调用；不得把它描述成正常单消费者路径已实测故障。

证据位置：

- `Runtime/NextTask.cs:46-58,70-109,114-127`。
- inner token 生命周期：`Runtime/NextTaskSource.cs:175-191,478-536`。

#### 修复方案

1. wrapper 必须使用独立租约版本，内部另存 inner token；不得把不同 inner source 的 token 当成 wrapper 租约身份。当前 `INextTaskSource` 和任务句柄使用 `short` token，不能直接改成无限长的 generation 而宣称零 API 改动。保留 `short` 时须递增并明示绕回边界，至少测 65,536 次复用；若要求任意长期旧句柄永久失效，则必须另外设计不可重用身份或改变公共接口并评估兼容性。不得承诺有限 token 永不 ABA。
2. wrapper 内部另存 inner token。
3. 外层 `NextTask<AsyncUnit>` 只携带 wrapper token，不携带 inner token。
4. `GetStatus`、`OnCompleted`、`GetResult` 先验证 wrapper token，再转发 inner token。
5. wrapper 回池时使 lease 失效，并清空 inner 引用。
6. pending `GetResult` 仍不得回池；fault/cancel/success 的完成消费必须最终回池。

#### 验收

- int inner → string inner 的跨泛型重租场景。
- 旧 wrapper 的 `Status`、`OnCompleted`、`GetResult` 均拒绝。
- 当前 wrapper 仍能正确完成并消费。
- success/fault/cancel/pending 四类状态均覆盖。

---

### R-07：真实 Unity 协程兼容边界

#### 现象

Unity 2022.3 的 `AsyncOperation` 属于 `YieldInstruction`。`EnumeratorPromise` 对未识别的 `YieldInstruction` 抛 `NotSupportedException`，因此普通协程中的异步加载 yield 不能按原生协程语义桥接。

证据位置：

- `Runtime/UnityAwaiters.cs:308-354`。
- Unity API：[AsyncOperation 2022.3](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/AsyncOperation.html)。
- 宿主 stub：`src/NextTask.NetCoreTests/Stubs.cs:177-191`，其继承关系不足以覆盖真实 Unity 分支。

#### 修复决策

在实现前必须二选一：

- **支持方案**：识别 `AsyncOperation`/`ResourceRequest`/`UnityWebRequestAsyncOperation`，明确完成事件、轮询、取消、Abort、资源所有权和异常语义。
- **边界方案**：明确 `await IEnumerator` 不支持这些 yield，并让迁移工具/文档在编译或静态检查阶段暴露，而不是把 NextTask 宣称为完整协程替代。

大型项目建议选择支持方案，但要以真实 Unity PlayMode 和目标平台资源释放测试为前提。

---

## 5. P2 修复设计

### R-08：AsyncUnitSource fault/cancel 回池

`AsyncUnitSource.GetResult` 当前在 inner `GetResult` 抛错时不会执行 `Release`。修复需满足：

- pending 状态调用 `GetResult`：拒绝且不释放 wrapper。
- 已完成 success/fault/cancel：无论 inner `GetResult` 是否抛错，wrapper 都必须在 finally 中释放。
- stale token：先由 wrapper 自身 token 拒绝，不能触碰当前 inner。

验收包括池计数、引用清理和高频 fault/cancel 分配变化。

### R-09：败者错误诊断

当前 `ConsumeQuietly` 会吞掉 child fault。由于这是已有文档声明语义，修复不能无声改变契约。

建议新增可配置策略：

- `Ignore`：保持兼容，默认可选。
- `Publish`：发布到 `UnobservedTaskException`/独立 loser sink。
- `Count`：只累计计数与类型摘要，不打完整异常日志。

必须明确 OCE 是否抑制、每个 child 是否只上报一次、关闭诊断时的成本。

### R-10：手动完成源生产者租约

`AutoResetNextTaskCompletionSource<T>.TrySet*` 没有 producer lease token。文档已明确 source 消费后不应继续使用，且桥接方应使用 `Interlocked.Exchange` 一次性门；这属于迁移契约和 API 易误用风险，不应无条件称为库缺陷。

建议：

1. 保留现有 API，但把最短示例改成完整的一次性回调桥接。
2. 提供带 lease 的桥接 helper，内部自动解绑 callback。
3. 对无法解绑的旧 SDK，使用不池化的 manual source 或持有独立 generation 的 producer handle。
4. 对跨线程完成明确“续体在哪个线程执行”的契约；当前文档已说明库不做线程编组。

### R-11：PlayerLoop 外部重设

`PlayerLoopHelper` 静态 runner 非空时会跳过重复初始化；若第三方之后以默认树覆盖 PlayerLoop，任务仍可能排入旧 runner。

建议：

- 提供健康检查：runner 已注册但当前 PlayerLoop 不含 runner 时报警。
- 提供幂等重装入口，重装不能丢失已有队列。
- 增加 ECS/第三方替换后的集成测试。
- 诊断中暴露每个 timing 的 pending、last-run frame/time 和注册状态。

### R-12：移动后台语义

Delay 使用 `Time.deltaTime`/`Time.unscaledDeltaTime`，协程时间等待依赖 Unity 时间和 PlayerLoop。必须先决定：后台暂停、恢复补时、取消，或按业务 token 取消。

建议按 Android/iOS、Editor、Mono/IL2CPP 分别记录：

- 应用进入后台时 PlayerLoop 是否继续。
- `timeScale=0` 与系统后台是否区分。
- Delay/Timeout/WaitForSeconds 的恢复时间。
- App quitting 时任务是否统一取消。

### R-13：WaitForEndOfFrame

UniTask 官方 2.5.11 README 明确 `LastPostLateUpdate` 不等价于原生 `WaitForEndOfFrame`；当前 NextTask 文档中仍存在“截屏无撕裂”等过强表述。

处理方式：

- 未完成真实截屏/回调顺序验证前，命名为近似并删除等价承诺。
- Unity 2023.1+ 评估 Unity 原生 `Awaitable.EndOfFrameAsync`。
- 旧版本提供明确的 MonoBehaviour coroutine runner 方案，或明确限制。

### R-14：文档和基准一致性

必须统一：

- 非泛型 `SuppressCancellationThrow` 的实际返回为 `bool`，而不是 tuple。
- `WhenAny` 2 元分配数字以当前可复跑基准为准，移除过期的 96 B/op 描述。
- `WaitForEndOfFrame` 的“近似/真实等价”表述。
- 宿主、Unity Editor、Unity Player、IL2CPP ARM64、HybridCLR 的验证状态。

文档变更必须由 `release-check`、样例编译和对应测试命令验证。

---

## 6. 推荐实施顺序

### 切片 A：建立失败证据与租约不变量

范围：只新增宿主回归测试/最小复现，不先改实现。

必须先失败的测试：

1. 固定 `WhenAll` 旧 callback → 新租客污染。
2. 数组 `WhenAny` continuation 内重入。
3. 数组 `WhenAll` fault-first 未接管 child。
4. Enumerator 异常重入。
5. Enumerator Dispose 抛错。
6. AsyncUnitSource 跨 inner 重租 token 撞击。
7. AsyncUnitSource fault/cancel 回池。

通过条件：每个测试在当前基线下能明确失败或证明当前行为差异；失败输出必须包含任务类型、租约、token/generation 和 tracker 基线。

### 切片 B：实现核心生命周期修复

按依赖顺序：

1. 统一 pooled callback node/generation 和 active callback 生命周期。
2. 修复固定元数组合器。
3. 修复数组组合器的 ownership/drain。
4. 修复 `EnumeratorPromise` 异常和 Dispose 清理。
5. 为 `AsyncUnitSource` 增加独立 lease token。
6. 修复 wrapper fault/cancel finally release。

每个子切片必须执行同一个新增回归命令并检查 diff；不允许同时捆绑性能优化或 API 扩展。

### 切片 C：真实 Unity 语义

1. 增加真实 `AsyncOperation` yield/取消/失败测试。
2. 增加 EndOfFrame 截屏/回调顺序测试。
3. 增加 inactive GameObject destroy、disable/destroy 测试。
4. 增加 PlayerLoop 外部替换和重复初始化测试。
5. 增加 domain reload disabled 多次 PlayMode 进入测试。

`./scripts/unity-tests.sh` 使用 `-batchmode -nographics`，只能作为无图形 EditMode/PlayMode 逻辑验证，不能作为真实 EndOfFrame、截屏或呈现顺序的准入证据。R-13 必须增加独立图形开启的 Editor 或 Development Player harness：固定 Unity 版本和目标平台，记录回调帧序号、截图/帧缓冲产物与 Editor/Player 日志，设置明确超时；通过条件是原生 `WaitForEndOfFrame` 与候选路径的相对顺序和截图结果在预设容差内一致，Editor/Player 正常退出。若没有该 harness，R-13 保持未验证，不得用 headless XML 的 passed 数量替代。

### 切片 D：诊断与文档

1. loser fault sink/策略。
2. PlayerLoop 健康检查。
3. 任务来源、等待时长、generation、取消原因诊断。
4. 修正文档、迁移表、基准数字和支持矩阵。

### 切片 E：目标平台准入

1. Unity Mono Player。
2. IL2CPP ARM64 Android。
3. IL2CPP ARM64 iOS。
4. HybridCLR 热更程序集（如项目使用）。
5. 目标手机真实业务负载对比 UniTask 2.5.11。

未通过一项，不得把对应平台标为已支持。

---

## 7. 测试和验证矩阵

| 层级 | 命令/操作 | 必须证明 |
|---|---|---|
| 宿主默认 | `./scripts/verify.sh` | 核心行为、异常、取消、组合器通过 |
| Tracker 专项 | `dotnet run -c Release --project src/NextTask.NetCoreTests -p:DefineConstants=NEXTTASK_TASK_TRACKING` | 每个新增场景回到 tracker 基线 |
| IL2CPP 条件 | `./scripts/verify.sh il2cpp` | 条件分支可编译并通过宿主行为；不替代真机 |
| 基准 | `./scripts/bench.sh` | 分配预算和正确性自检；不把宿主绝对数字当手机结论 |
| Unity headless | `./scripts/unity-tests.sh` | 无图形 EditMode/PlayMode 逻辑、协程和 PlayerLoop 非渲染行为；该脚本强制 `-batchmode -nographics`，不能证明 EndOfFrame 截屏/呈现顺序 |
| Unity graphics | 独立图形 Editor 或 Development Player harness；固定 Unity 版本/目标平台 | 原生 `WaitForEndOfFrame` 与候选路径的帧序号、截图/帧缓冲产物在预设容差内一致；日志完整、进程正常退出、超时失败 |
| 静态/元数据 | `python3 docs/mozi/scripts/check.py`、`./scripts/release-check.sh` | 文档知识层、UPM、meta、版本一致 |
| 真机 | 项目 Android/iOS/HybridCLR 流程 | 目标后端生命周期、资源、时序和性能 |
| 对照 | 固定 UniTask 2.5.11，同版本/配置/设备/业务负载 | 低分配、CPU、内存、GC、尾延迟不回退；“超过”需数字证明 |

### 7.1 每项回归的统一断言

- 任务最终状态只能是 Succeeded/Faulted/Canceled，不得无期限 Pending。
- 旧 token/generation 不能读取、消费或修改新租客。
- 每个 source 最多被消费一次。
- 池中保留对象数量有界；活跃对象不被 `ClearAll` 破坏。
- Tracker 回到测试开始时基线。
- 取消、异常和清理异常都有明确诊断归属。
- 同一场景重复运行结果一致。

---

## 8. 生产准入门槛

在以下条件全部满足前，NextTask 只能用于受控试点，不能全量替换 UniTask：

1. P1 finding 数量为 0，且所有新增确定性回归通过。
2. 宿主默认、Tracker 专项、`ENABLE_IL2CPP` 条件路径全绿。
3. Unity EditMode/PlayMode 测试报告完整生成，Editor 正常退出；失败不能只看 XML 的 passed 数量。
4. IL2CPP ARM64 Android/iOS 完成真实运行；HybridCLR 如使用则单独完成。
5. EndOfFrame、AsyncOperation、取消、资源释放和 PlayerLoop 重装契约已由目标 Unity 版本测试锁定。
6. 真实业务长跑无 tracker 单调增长、无 pending 永久挂起、无未解释异常丢失。
7. 与 UniTask 2.5.11 对照时，目标业务的 GC、CPU、峰值内存和尾延迟不回退；主张超过时给出可复核数据。
8. 有可开关的线上诊断：任务来源、持续时间、取消原因、异常、PlayerLoop backlog、池水位。
9. 文档、样例、包版本、CHANGELOG、支持矩阵和实际验证结果一致。
10. 有影子试点、回滚开关和发布后的异常/挂起监控。

### 明确禁止的上线条件

以下任何一种都不能作为生产准入替代：

- 只跑宿主 stub。
- 只跑 `ENABLE_IL2CPP` 条件编译。
- 只看 `Yield` 0 B/op。
- 只看 Unity XML 的 passed 数量而忽略 Editor 崩溃或退出码。
- 只依赖 Tracker Count，不检查 source 状态和异常归属。
- 只凭文档声称与 UniTask 语义相同。

---

## 9. 当前证据记录

### 9.1 实测

结论：宿主三趟验证、bench、知识层检查和 release-check 在当前基线通过。

证据等级：实测

证据：同一会话上轮审查实际运行的 `./scripts/verify.sh il2cpp`、`./scripts/bench.sh`、`python3 docs/mozi/scripts/check.py`、`./scripts/release-check.sh` 均退出 0；本轮落盘仅重跑知识层检查，未重跑其余命令。

剩余不确定性：仅覆盖宿主环境和条件编译；不覆盖目标移动后端。

结论：Unity EditMode 报告 13/13，PlayMode XML 报告 19/19，但 Unity Editor 随后段错误，Unity 测试脚本退出码为 1。

证据等级：实测

证据：`/tmp/nexttask-audit-232c4e2e/EditMode.xml`、`/tmp/nexttask-audit-232c4e2e/PlayMode.xml`、`/tmp/nexttask-audit-232c4e2e/PlayMode.log`、`./scripts/unity-tests.sh` 的输出。

剩余不确定性：段错误原因未被归因到 NextTask；必须先解决验证环境/进程退出问题再将 Unity 作为通过证据。

结论：本报告作者仅创建和修订报告，未执行运行时代码、测试或配置修改；最终工作区包含其他来源的并发代码改动，不能再声明整个工作区无源码变更。

证据等级：实测

证据：本轮 `git rev-parse HEAD` 返回 `232c4e2ea4474fb576038827a809cfeccc4caf11`；较早检查仅列本报告，最终检查显示 `scripts/verify.sh`、宿主 `Program.cs`/`Tests.cs`、多个 Runtime 文件被修改并新增 `Tests.Lifecycle.cs`。本作者写入操作仅针对本报告。

剩余不确定性：并发代码变更的来源、候选版本、测试结果与修复状态未在本轮核验；保持原样，不暂存、不提交。报告本身亦为未提交新增文件。

### 9.2 推断

结论：R-01、R-02、R-04 的核心生命周期风险来自完成回调可能同步执行用户代码，而对象池回收/重租允许同一实例在旧调用栈仍未退出时改变租约。

证据等级：推断

证据：`NextTaskSource.cs:253-258,389-419,448-454`；`NextTask.WhenAll.cs:132-185,192-423`；`NextTask.Combine.Array.cs:69-195,314-356`；`UnityAwaiters.cs:357-384`；`NextTask.cs:46-127`。

剩余不确定性：R-01、R-02、R-04 必须先写最小失败测试；报告不把静态路径当成已复现生产事故。

结论：R-03 是组合器 ownership/drain 缺口；R-05 是清理异常阻断终态；R-06 是 wrapper lease/token 隔离缺口；R-08 是 wrapper 异常回池缺口；R-07 是真实 Unity 引擎类型兼容缺口。这些不应被仅有 generation/refcount 的设计替代。

证据等级：推断

证据：`NextTask.Combine.Array.cs:216-229,265-275`；`NextTaskSource.cs:389-397,512-536`；`UnityAwaiters.cs:345-360,371-384`；`NextTask.cs:46-127`。

剩余不确定性：每项都需要独立失败测试和独立修复验收，不能由 R-01/R-02 的回归间接覆盖。

结论：真实 Unity 的 `AsyncOperation` 协程 yield 与宿主 stub 的继承关系不同，当前协程桥接存在兼容缺口。

证据等级：推断

证据：`UnityAwaiters.cs:308-354`、`Stubs.cs:177-191`、[Unity 2022.3 AsyncOperation API](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/AsyncOperation.html)。

剩余不确定性：需要真实 Unity PlayMode 覆盖具体异步类型和目标版本。

### 9.3 猜测

结论：`LastPostLateUpdate` 与 Unity 原生 `WaitForEndOfFrame` 在截屏/呈现相对顺序上可能不等价。

证据等级：猜测

证据：`docs/COMPATIBILITY.md:60-69` 已明确尚未证实；UniTask 2.5.11 README 也明确区分两者。

剩余不确定性：在目标 Unity 版本执行真实截屏和回调序号对照即可证实或推翻。

---

## 10. 交付后的下一步

本报告只完成方案落地，不启动修复。下一次实施任务应从**切片 A：建立失败证据**开始，而不是直接修改生产代码。

建议第一条实施任务的完成标准：

1. 新增 R-01 至 R-06 的最小失败回归。
2. 每个测试在当前基线下输出明确失败原因或证明触发条件。
3. 不修改运行时实现。
4. 运行宿主默认、Tracker 专项和 `ENABLE_IL2CPP` 条件路径，记录失败证据。
5. 再单独发起切片 B 修复，并为实现派发独立验收 B 和冷眼审查 C。

本报告建议用户重点审阅：

- 是否接受“延迟回池/延迟 continuation”带来的极少量开销，以换取生命周期可证明性。
- `WhenAny` 败者故障是否需要默认上报、仅计数或保持静默。
- `IEnumerator` 是否必须支持真实 `AsyncOperation` yield。
- 移动后台期间 Delay/Timeout 的产品语义。
- UniTask 对照测试的目标 Unity 版本、设备矩阵和业务场景。
