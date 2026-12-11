# 对标 UniTask：runtime 缺失功能与健壮性体检（执行模式）

- 目标：列出本库相对 UniTask runtime 的缺失能力与健壮性缺陷，给出移植方案；本次不改代码。
- 完成判据：每条候选带位置、证据等级、方案、验证命令；用户逐项确认后才执行。

## 已确认范围（2026-12-11）

用户指示「按全部执行做」：**#1–#7 全部在范围内**，按报告顺序逐项实现，每项一个 commit；
可选 API（#3–#7）不再二次停下确认，改为在最终报告中逐项列出交付物与证据。
- 本库基线：`8497667`（main，clean）；`./scripts/verify.sh` 三趟 `ALL TESTS PASSED`，exit=0（实测，2026-12-11）。
- 主参照：Cysharp/UniTask `a77a1b4`（2.5.11-17），MIT；只做行为对照，不复制代码。
- 不可比范围：README「不做（唯一权威清单）」中的 async LINQ、Channel、Triggers、AsyncLazy/ReactiveProperty、uGUI/DOTween/Addressables、16 个 PlayerLoopTiming、cancelImmediately、ContinueWith、5 元以上强类型组合器。性能 parity 未同 workload 实测，记为 `未知`。

## 建议执行

**#1 销毁 token 对从未激活的 GameObject 永不取消**｜缺陷｜P1
- 位置：`Runtime/CancellationTokenExtensions.cs` 中的 `GameObjectDestroyCanceller`，只靠 `OnDestroy`。
- 证据：本库没有 `Awake` 或任何监视逻辑（实测，grep 结果为 none）。UniTask 的 `Triggers/AsyncDestroyTrigger.cs:24-85` 用 `awakeCalled` 加 `AwakeMonitor`（Update 轮询 `trigger == null`）补这个洞（实测）。Unity 只对激活过的对象调用 `OnDestroy`（推断，依据引擎文档语义）。
- 后果：在 inactive 对象上取 token，之后对象被 Destroy，挂在 token 上的任务永久 pending 并泄漏。
- 方案：canceller 记 `awakeCalled`；首次发 token 时若未 Awake，就挂一个池化的 `IPlayerLoopItem`，见到 fake-null 时走与 `OnDestroy` 同一条取消路径。Awake 或已取消时退出。
- 验证：PlayMode 新增 inactive 对象 → 取 token → `Destroy` → 2 帧内 `IsCancellationRequested`；宿主 stub 加同形用例；跑 `./scripts/verify.sh il2cpp` 和 `./scripts/unity-tests.sh`。
- 规模：约 40 行加 2 个测试。风险：监视项每帧多一次 `== null`，只在未激活对象上存在。

**#2 README 自相矛盾：声称已有 `WaitUntilValueChanged`**｜缺陷｜P2
- 证据：`README.md:48` 写「已有 `WaitUntil`/`WaitUntilValueChanged`」，runtime 里 grep 不到该符号；`docs/MIGRATION.md:18` 写「没有」（实测）。
- 方案：把 README:48 改为与 MIGRATION 一致。如果选做 #6，就以实现后的状态为准一起改。
- 验证：`grep -rn WaitUntilValueChanged README.md USAGE.md docs/ src/` 的结果与实现一致。

## 可选（都会新增公开 API，执行前按停下条件 2 再确认一次）

**#3 player-loop 驱动的 CTS 超时：`CancelAfterSlim` / `TimeoutController`**｜能力缺失｜P2
- 差距：本库只有任务级的 `Timeout`，没有「按游戏时钟让 CTS 到期」的办法。BCL `CancelAfter` 依赖 `System.Threading.Timer`，在 WebGL 无线程时不可用（推断），也不认 `timeScale`。UniTask 的对应实现见 `CancellationTokenSourceExtensions.cs:22` 和 `TimeoutController.cs`。
- 方案：做一个池化 `LoopPromise` 风格的定时项，复用 `NextTaskClock` 的 deadline，返回 `IDisposable`。`TimeoutController` 复用同一个定时项实现可重复使用、零分配的超时 token。
- 验证：宿主用例覆盖到期取消、Dispose 后不取消、`DelayType` 三种时钟；`bench.sh` 给出 0 B/op 预算。

**#4 `NextTask → Task`（`AsTask`）**｜能力缺失｜P2
- 差距：目前只有 `Task.AsNextTask` 单向桥，服务端构建和 BCL API（`Task.WhenAll`、xUnit）无法消费 NextTask。UniTask 的对应实现见 `UniTaskExtensions.cs:74/128`。
- 方案：`TaskCompletionSource` 加 `SourceOnCompleted`，按 GetResult 结果映射为 faulted/canceled。每次调用分配一个 TCS，在文档中注明不属于零分配路径。
- 验证：宿主用例覆盖成功、异常、取消三种映射，以及源被消费一次后回池。

**#5 `TimeoutWithoutException`**｜能力缺失｜P3
- 差距：`Timeout` 以 `TimeoutException` 结束（`NextTask.Cancellation.cs:217`），`SuppressCancellationThrow` 只吞 OCE，因此没有不抛异常的超时写法。
- 方案：在 `RacePromise` 上再加一种配置（超时时 `TrySetResult(true)`），与现有三种共享 `MoveNextCore`，语义不会分叉。
- 验证：复用 Timeout 现有用例，改为断言返回值。

**#6 `WaitWhile` / `WaitUntilCanceled` / `WaitUntilValueChanged`**｜能力缺失｜P3
- 方案：`WaitWhile` 给 `WaitUntilPromise` 加一个取反标志，不新增类型；另两个各需一个新 promise。README 当前把前者列为「本轮不做」，执行即同时修改该清单。
- 验证：宿主帧数用例；跑 `bench.sh` 确认不分配。

**#7 小件**｜能力缺失｜P3：`Never(ct)`、`Forget(Action<Exception>)`、`ToCoroutine()`（供 `[UnityTest]` 和遗留 `StartCoroutine` 调用方使用）。每件约 20–40 行，可按需挑。

## 不建议

- 16 个 PlayerLoopTiming、`InjectPlayerLoopTimings`：属于 README 的范围决策；`IsTimingInstalled` 已覆盖诊断需求。
- `cancelImmediately` 与基于 token 注册的取消：当前取消靠轮询，因此不存在注册泄漏，这是刻意取舍（README 已写明）。
- `WhenAny(UniTask<T>, UniTask)` 双路版本、`Unwrap`、`ContinueWith`：可用顺序 `await` 表达，增加的是重载矩阵而非能力。

## 已核通过（不进清单）

- runner 单项异常隔离加日志：`PlayerLoopHelper.cs:233`、`:411`（实测）。
- `LoopPromise` 基类兜底终态：`NextTaskSource.cs` 中的 `MoveNext` catch（实测）。
- 未观察异常：处理器逐个隔离、队列上限、重装 loop 后 `RetryPendingUnobserved`（`PlayerLoopHelper.cs:740`、`.Manual.cs:39`，实测）。
- 空数组 `WhenAny` 抛 `ArgumentException`，与 UniTask `WhenAny.cs:186` 一致；订阅失败时节点归还池（`NextTask.Combine.cs`，实测）。

## 未知

- 真机 Mono/IL2CPP/WebGL 行为：沿用 `docs/COMPATIBILITY.md` 的待验证状态。
- ~~与 UniTask 同 workload 的耗时与分配对比：未跑。~~ 2026-12-11 已跑（见「追加：C/D」）：
  耗时 1.4–1.8×，分配在 200k 并发下 NextTask 约 125 B/task、UniTask 稳态 0 B/task（池上限所致）。

状态：全部已执行并交付（见「执行记录」与「收尾验证」）。

## 已确认范围（2026-12-11）

用户确认「按全部执行做」：执行 #1–#7 全部七项，含可选组的 `CancelAfterSlim`、`TimeoutController`、`Never`、`Forget(Action<Exception>)`、`ToCoroutine`。

执行顺序：#1 → #3 → #4 → #5 → #6（含 #2）→ #7。每片一个 commit，逐片通过 `scripts/verify.sh`；收尾跑 `scripts/unity-tests.sh` 与 `bench.sh`，并派独立验收（B）与冷眼审查（C）。

## 执行记录（2026-12-11，worktree `unitask-parity`）

七项全部执行；每片一个 commit，逐片 `./scripts/verify.sh` 通过。证据等级：`实测`。

| 项 | commit | 交付 |
| --- | --- | --- |
| #1 未激活对象的销毁 token | `b807448` | `GameObjectDestroyCanceller` 记 `awakeCalled`，未 Awake 时挂 `AwakeMonitor` player-loop 项；宿主 stub + PlayMode 用例 |
| #3 `CancelAfterSlim` / `TimeoutController` | `0d1a0bb` | 池化 `LoopTimer`，`CancelAfterSlimHandle`（struct），三种 `DelayType`；宿主用例覆盖到期/Dispose/时钟 |
| #4 `NextTask.AsTask` | `329edaa` | 成功/异常/取消三映射，源消费一次；文档注明每次一个 TCS |
| #5 `TimeoutWithoutException` | `d1defb9` | `RacePromise` 第四种配置；返回 `Succeeded` 的 `(IsTimeout, T)` / `bool` |
| #6 `WaitWhile` / `WaitUntilCanceled` / `WaitUntilValueChanged`（含 #2 文档纠偏） | `5769f5e` | `WaitWhile` 复用取反标志；两个新 promise；README/ MIGRATION 与实现一致 |
| #7 `Never` / `Forget(Action<Exception>)` / `ToCoroutine()` | `6199708` | `NeverPromise`；`ForgetState` 增加 handler 路由；`NextTask.Coroutine.cs` + PlayMode `InteropTests` |
| 文档一致性（#2/#3/#4/#7） | `98e4c0d` | README / USAGE / MIGRATION / CHANGELOG 同步；PlayMode 计数当时 31/31，审查修复后 32/32 |

收尾验证（全部 `实测`，exit=0；运行时代码候选 `94262ba`，文档收尾 `0c09a9f`，基线 `8497667`）：

- `./scripts/verify.sh full`：5× `ALL TESTS PASSED`，含 `uninit: failed scheduling returns its rent (tracker 0/0)`。
- `./scripts/unity-tests.sh`：EditMode 13/13，PlayMode 32/32；`InteropTests` 的 3 个 `[UnityTest]` 全过。
- `./scripts/bench.sh`：`verified=True runtime=8.0.16 gc=False`。
- 提交序列：8 个实现/文档 commit（`b807448`…`98e4c0d`，加报告记录 `8cd5304`）+ 7 个审查修复/收尾 commit（`b98b733`、`c49b6a2`、`d8b6028`、`bb86a47`、`69feccb`、`add9ee6`、`94262ba`）+ 文档收尾 `0c09a9f`。

审查轮修复（每轮都有独立 B/C 复核，`b98b733` 起）：

- 所有 `Rent()` 后 `PlayerLoopHelper.AddAction` 的点（`NextTask.Delay.cs` 的 Yield/NextFrame/Delay/DelayFrame/Never/WaitUntil×2/WaitUntilCanceled/WaitUntilValueChanged、`UnityAwaiters.cs` 的协程与 AsyncOperation、`CancellationTokenSourceExtensions.cs` 的 LoopTimer、`CancellationTokenExtensions.cs` 的 AwakeMonitor）都在失败时归还池项；`uninit` 探针断言 tracker 与池复原。
- `WaitUntilCanceled(None)` 路由到 `Never`；`Never(None)` 零排程。
- `ToCoroutine`：`StopCoroutine` 之后到达的故障发布到 `UnobservedTaskException`；续体槽用 CAS/Exchange 单一交付，停止与故障竞争时由任一方取回并报告；文档不再建议对已注册续体的实例调用 `Forget`。
- `TimeoutController.Dispose` 在 `Cancel()` 抛错时仍释放；`AwakeMonitor.Release` 幂等，fake-null 取消回调抛错进 sink；`LoopTimer`/`AwakeMonitor` 支持 runner Clear 的 `OnLoopDropped`。
- `scripts/unity-tests.sh` 在脏树上打印 WARN：Unity 计数不得被当作某个 SHA 的证据（`docs/mozi/local/LESSONS.md` 已记）。

已知缺口（`推断`）：

- `ToCoroutine` 提前 `StopCoroutine` 不取消任务（文档已写明）；IL2CPP/真机未验证（沿用 `docs/COMPATIBILITY.md`）。
  - 2026-12-11 后续：新增 `scripts/il2cpp-smoke.sh` + `PlayerSmoke`，macOS arm64 IL2CPP Player 实跑 12/12（提交 `d6174e9`，`dbe4114` 复审收紧）。这条缺口收窄为「macOS Player 之外的真机未验证」。第二/三轮复审（`0d14339`、`5bd3387`、`30bda93`）后，`30bda93` 上独立角色复跑仍 exit=0、12/12，`verify.sh full` 5× `ALL TESTS PASSED`，运行前后工作树干净；断言边界（GC/延迟归还无独立断言）已写进 COMPATIBILITY；见 [`docs/mozi/agent-notes/implemented/testing/2026-12-11-il2cpp-player-smoke.md`](docs/mozi/agent-notes/implemented/testing/2026-12-11-il2cpp-player-smoke.md)。
- `ToCoroutine` 停止与故障竞争的窗口已用 CAS 收口，但该时序没有测试能稳定钉住，证据是审查推演 + 代码结构（`推断`）。
  - 2026-12-11 后续：`NextTaskCoroutineSeam`（`NEXTTASK_TESTING`）+ `Tests.CoroutineRace.cs` 把四个窗口（含
    跨线程的取回分支）变成确定性用例，34 条 `ToCoroutine` 断言全过；分支级负向对照：删取回分支 → 2 条红，
    再删 claim 前发布 → 共 4 条红（提交 `a06532f`，`实测`）。这条缺口关闭。
- #1 的 fake-null 监视依赖每帧一次 `== null`；该钩子只在 `awakeCalled == false` 的路径安装（`CancellationTokenExtensions.cs` 的 `if (!awakeCalled && !monitorStarted)` 门控，`推断`），因而“从未激活就取 token”的对象才多这一项开销。
## 追加：C/D（2026-12-11，main）

用户指令（`m03604`）：先合并回 main、清理分支、发布 0.3.0（E），然后在 main 上把 `ToCoroutine`
停止/故障竞争变可测（C）并做性能 parity bench（D），做完停下再讨论 Mono/x86_64（A）与文档口径（B）。

### C：`ToCoroutine` 停止/故障竞争可测

- 运行时只在 `NEXTTASK_TESTING` 下新增接缝 `NextTaskCoroutineSeam`（`BeforeClaim` / `AfterClaim` /
  `BeforeDelivery`，`Runtime/NextTask.Coroutine.cs`）；交付条件本身是原有逻辑，只是提成具名局部变量，
  发布版行为不变（`实测`：`verify.sh full` 的普通编译与 `NEXTTASK_TESTING` 编译都过）。
- 新用例 `src/NextTask.NetCoreTests/Tests.CoroutineRace.cs`：基线重抛、停止落在 claim 前/后/交付判定后、
  完成后未恢复即停止、取消不进入 claim 路径、抛异常的 hook 被计数、双 Dispose、泛型 `ToCoroutine`，以及
  「停止卡在写 abandoned 与取槽之间」的跨线程取回分支（`InStopBeforeExchange` 接缝 + 辅助线程），
  共 34 条断言（`实测`）。
- 分支级负向对照（逐条删，随后还原）：只删取回分支 → 2 条断言红；再删 claim 前发布 → 4 条红（说明两个
  分支各有断言盯着，第一轮的「2 条红」其实只证明了 claim 前分支）。
- 提交 `a06532f`；`./scripts/ci.sh` 全绿（5× `ALL TESTS PASSED`、server 53/57 checks）。

### D：整条链 100 万 task 的 parity

宿主（`Bench.cs` 新增行，`./scripts/bench.sh` 可复跑）——1M 个任务同时挂起、各 `await DelayFrame(1)`：
4 轮后 `verified=True`，中位 1551.2 ns/task（min 1085.3，max 2254.6，spread 75%），最差 216.80 B/task
（宿主 `GC.GetAllocatedBytesForCurrentThread`，`实测`）。

Unity 真 loop 内、与真 UniTask 同场对比（`./scripts/parity-bench.sh`，200k/轮 ×7 轮 + 预热 = 每库 1.4M
个任务；两库交替先后；UniTask 以 `Packages/com.cysharp.unitask` 临时嵌入，跑完由 trap 删除）：

| 轮次 | NextTask CPU ms/200k | UniTask CPU ms/200k | NextTask B/task | UniTask B/task |
| --- | --- | --- | --- | --- |
| 首跑（load 57–84） | 中位 909.0 | 中位 664.9 | 中位 313.0（live-heap 增量） | 中位 52.0 |
| 复跑（load 31–68） | 中位 1441.5 | 中位 809.2 | 后 4 轮 124–163 | 后 4 轮 0–2.7 |

- 耗时：两次运行的 CPU 中位比 1.37× 与 1.78×，均 <2×（`实测`，机器 load 均值 31–84，wall clock 不可用，
  表里只比 CPU 列）。
- 口径：CPU 列是 `Process.TotalProcessorTime` 的全线程增量（Editor 的后台线程也在内），所以是上界；表中
  已丢弃脚本输出的 wall/frames 列，不做解读。分配列是 `GC.GetTotalMemory(false)` 差分，不是分配总量。
- 分配：NextTask 稳态约 125 B/task，UniTask 稳态 0 B/task——**不满足「分配同量级」的严格读法**（`实测`）。
  原因是保留上限：`TaskPool.MaxPoolSize = 65536`（`NextTaskSource.cs:874`），200k 并发里约 134k 个
  source 每轮重新分配；UniTask 的池在几轮后饱和，故为 0。把上限提到 ≥并发数即可归零，代价是常驻内存
  （`推断`，未改）。
- 限制：`GC.GetTotalMemory(false)` 差分只统计「分配后尚未回收」，批内若发生 GC 会偏低；所以分配列读方向，
  不读绝对值。宿主 1M 行用的是精确的 `GetAllocatedBytesForCurrentThread`（`实测`）。

### 第二轮复审（C）后的修复

独立审查（`0f91fea0`）指出四个实质问题，均已修并锁进 `verify.sh`（提交 `3c7a181`）：

1. 取消用例假绿：`BeforeClaim` 在 `catch (OperationCanceledException)` 之后，`TrySetCanceled` 永远走不到，
   原来的 `published.Count == 0` 断言恒真。改为「停止先于取消投递」+ 断言 hook 从未进入 claim 路径。
2. 取回分支（`NextTask.Coroutine.cs:94-99`）单线程不可达：三个插点都在重读之前，停在 hook 里做一次完整
   `Stop` 只能被 claim 前分支或 finally 接住。新增 `InStopBeforeExchange`（finally 里置 abandoned 之后、
   取槽之前）+ 辅助线程用例，分支第一次被执行；只删该分支 → 2 条断言红（`实测`）。
3. 队列隔离：用例入口断言 `PendingUnobservedCount == 0`，出口断言归零；`published` 断言前先 `Pump`，
   之前「取回后为 1」的断言其实读到的是排空后的队列。
4. 接缝泄漏与假绿：`verify.sh` 在普通构建上 `strings` 断言 dll 不含 `NextTaskCoroutineSeam`（正向对照：
   define 构建里存在该串，`实测` 1 处），并在 `NEXTTASK_TESTING` pass 上按标记行确认 race 用例真的编译进来；
   hook 抛异常现在记 `NextTaskCoroutineSeam.Failures`，用例断言它等于 1。

### 独立验收（B）顺带发现的基线缺陷：池重复入池（已修，见 `fix: make the pool return claim a single atomic step`）

B 在 `191b6ef` 上重跑 `NEXTTASK_TESTING` 全量时 2/10 次判红：
`FAIL  pool return race: no pooled source is pushed twice (double pushes: 1)`，并伴随
`duplicate rent at round 108: same-object=True`——池真的把同一实例租给两个租户。我自己复跑 8 次也中 1 次。
与该批交付无关（`ToCoroutine` 用例 10/10 绿），是基线上一直存在的竞争：

- 机制：`NextTaskCompletionSourceCore.TryClaimReturn` 先 `if (token != version)` 再 CAS `returnClaim`；
  `Reset()` 会把 `version += 1` 并把 `returnClaim` 清 0。输家读到旧 token 后、CAS 之前，赢家已重置，
  于是输家在被清空的认领位上 CAS 成功，再 `Reset()` 并二次 `pool.TryPush`。
- 修法：版本号放高位、认领位放 bit 0，合成一个 `int claimAndVersion`；`TryClaimReturn` 是单次 CAS，
  `Reset` 一次写入 `(Version+1) << 1`。版本因此降到 31 位（`Version => claimAndVersion >> 1`）。
  否决了「认领后再校验版本、不匹配就释放」的备选：它仍留一个「已认领待校验」的状态要与后续 `Reset` 竞争。
- 证据（`实测`）：修复前 1/8 次红，修复后 10/10 次绿；`./scripts/ci.sh` CI PASSED；
  `./scripts/unity-tests.sh` EditMode 13/13、PlayMode 32/32；`./scripts/il2cpp-smoke.sh` 12 checks on AOT backend。
