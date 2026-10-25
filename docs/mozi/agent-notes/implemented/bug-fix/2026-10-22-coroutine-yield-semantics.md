# Agent Note: 协程桥接的 yield 语义

Status: implemented — 已交付的缺陷修正，语义对着 Unity 量过

## 问题

`await someEnumerator` 的 promise 每 tick 只调一次 `IEnumerator.MoveNext()`，从不读 `Current`。于是：

- `yield return OtherCoroutine()` 被当成一帧：子协程的 `yield` 全部丢失，父协程在下一步就继续；
- `yield return new WaitForSeconds(1)` 与 `yield return null` 无法区分，时序静默错 1 秒；
- `yield return customYieldInstruction` 的 `keepWaiting` 从未被轮询。

宿主探针实测（修前）：外层 `null + 内部 5 帧 + null` 只用 2 帧就结束，Unity 需要 7 帧。

## 决策

照 Unity 的调度实现，而不是照直觉：

1. 维护一个嵌套 `IEnumerator` 栈，子协程被推到栈顶后先被驱动，父协程不前进。
2. `yield return null` 恰好占一个 tick；时间等待用**绝对时间戳比较**（`Time.timeAsDouble`），不累加 delta。
   `yield return new WaitForFixedUpdate()` 是阶段标记：由一个池化的固定步节点在 `FixedUpdate` 相位驱动，
   每个固定步恢复一次；promise 本身仍留在 `Update` runner 上做取消看门狗，所以暂停（没有固定步）时取消
   与 `finally` 不依赖物理恢复。
3. 判断顺序固定为 `CustomYieldInstruction` → `IEnumerator` → `AsyncOperation` → `WaitForSeconds` → 阶段标记 → 未知值。`CustomYieldInstruction` 必须排在 `IEnumerator` 前，因为它本身就是 `IEnumerator`；`AsyncOperation` 必须排在通用 `YieldInstruction` 抛错前，因为真实 Unity 里它就继承自 `YieldInstruction`。
   `yield return someAsyncOperation`（`Resources.LoadAsync`、`LoadSceneAsync`、`SendWebRequest`）每 tick 轮询
   `isDone`，在观察到完成后的下一个 tick 恢复一次；已经完成的操作仍占一个 tick，与 Unity 不在 yielding 帧
   恢复一致。取消只放弃等待，**不** `Abort`/`Dispose` 操作——它归调用方所有。
4. `WaitForSeconds` 只能读私有字段 `m_Seconds`（Unity 无公开访问器）。读不到时抛 `NotSupportedException`。
5. 取消时由内向外 `Dispose` 整个栈，每层 `finally` 都执行。
6. 帧数对照 Unity 2022.3 实测（`Time.captureDeltaTime = 1/60`），数字与唯一的已知偏差记在 [docs/COMPATIBILITY.md](../../../../COMPATIBILITY.md)：我们统一比 Unity 晚 1 帧开始（首次 `MoveNext` 在创建后的下一 tick），因此断言比较的是**相对同一基线的增量**；例外是“子协程第一步就结束”时 Unity 多花 1 帧而我不留。

## 曾考虑的替代方案

- **保持原样 + 文档警告**：这是 UniTask 的行为，文档里写清楚即可。否决：`README` 里的示例 `await transform.MoveCoroutine()` 正好踩着这个坑，`WaitForSeconds` 静默变一帧是正确性缺陷，不是风格选择。
- **读不到 `m_Seconds` 时降级为一帧 + `Debug.LogWarning`**：否决。静默降级正是原缺陷的形态；“看起来在跑、时序是错的”比直接失败更难查。因此选择 `NotSupportedException`，把失败留给调用栈。
- **自己维护一套协程调度表（不注入 player loop）**：否决，会与现有 `LoopPromise` 生命周期、池化和取消语义分叉。
- **精确复刻 Unity 的“首步即结束多一帧”**：否决。这是引擎内部队列行为的产物，复刻它只会让代码更脆；我们早一帧恢复，方向上是更快而不是更慢。
- **把 promise 自己迁移到 `FixedUpdate` runner**（第一版修复）：能对上相位，但取消只能等下一个固定步；
  `timeScale = 0` / 暂停时没有固定步，被取消的协程会一直 Pending、`finally` 不跑。否决。
- **在 promise 内部维护固定步计数器、仍从 Update 轮询**：否决。它只能“至少等够一个固定步”，低帧率时
  仍然每个渲染帧恢复一次，恢复时刻也不在固定步里。

## 后果

- `Runtime/UnityAwaiters.cs::EnumeratorPromise` 成为唯一的 yield 解释点：新增引擎指令只改这里。
- 反射读 `m_Seconds` 每次 `WaitForSeconds` yield 装箱一个 `float`（不是每帧）；字段被裁剪时行为是明确失败。
- 收尾（独立交付）：runner `Clear()` 会通知被丢弃的条目（`IPlayerLoopItemDropped`），延迟回池的实例在
  play-mode 拆卸时仍会入池；PlayMode 用预算把“永不完成”变成失败而不是挂住（当时是 600 帧，后改为 5 秒真实时间
  + 帧上限，见 [2026-10-25 收尾](../bug-fix/2026-10-25-teardown-drain-and-test-hardening.md)），并用
  `Time.inFixedTimeStep` 断言 `await` 固定步结束的协程后代码仍在 FixedUpdate 相位。
- `WaitForFixedUpdate` 由池化的 `FixedStepNode` 在 `FixedUpdate` 相位驱动，每个固定步恢复一次；节点带
  租约（epoch），取消/回池后的旧节点不会驱动新租户。promise 留在 `Update` 做取消看门狗，暂停时取消
  仍在下一帧生效。固定步完成时 promise 仍有一条 Update 登记，回池推迟到这条登记被消费（否则新租户会拿到
  两条登记、一帧走两步；见 [池化对象的租约、代际与回调重入](../architecture/2026-10-25-pooled-lifecycle-lease.md)）。
  PlayMode 用同一条协程与 Unity 自身 `StartCoroutine` 比较恢复次数与固定步长。
  `WaitForEndOfFrame` 仍是“至少一个 tick”的近似，不承诺“渲染之后”——该边界仍标为 `猜测`，见
  [docs/COMPATIBILITY.md](../../../../COMPATIBILITY.md)。
- 拒行器（执行者）：宿主 `src/NextTask.NetCoreTests/Tests.UnityAwaiters.cs` 钉死 tick 数；PlayMode `EnumeratorSemanticsTests` 在同一帧序里同时跑 Unity 协程与我们的 `await` 并比较。改语义必须同时改这两处。
- `AsyncOperation` 路径的执行者是 PlayMode 的两条用例（真实 `Resources.LoadAsync`：完成、恰好一次恢复、
  取消仍跑 `finally`）加宿主 `Tests.UnityAwaiters.cs` 的对应场景；宿主 stub 的 `AsyncOperation` 必须继承
  `YieldInstruction`，否则宿主编译会把“认不出来”的分支藏起来——这正是该缺陷此前只在真机出现的原因。

## 验收判据

- C-1：协程 `yield return new WaitForFixedUpdate()` 后在 `FixedUpdate` 相位恢复，每个固定步恰好一次；`await` 3 个固定步对应 3 次 FixedUpdate 恢复（host 相位断言）。
- C-2：固定步等待之后的 `yield return null` 回到 `Update` 相位恢复（host）。
- C-3：停靠在固定步上的协程被取消后在下一个 `Update` 帧进入 Canceled（即使没有固定步 / `timeScale = 0`），`finally` 执行，且不再恢复（host + tracker 归零）。
- C-4：PlayMode 里同一条协程分别交给 Unity 的 `StartCoroutine` 与 `await`，恢复次数相同，相邻恢复的 `fixedTimeAsDouble` 差为一个 `fixedDeltaTime`。
- C-5：既有协程语义（嵌套 / `WaitForSeconds` / `CustomYieldInstruction` / `WaitForEndOfFrame`）与三趟宿主验证仍全绿，基准分配预算不退化。
- C-6：文档写明“`WaitForFixedUpdate` 由 FixedUpdate runner 驱动、`WaitForEndOfFrame` 仍是近似”，`check.py` 与 `release-check.sh` 通过。
- C-7：固定步完成、同一帧重租时，新协程只有一条 Update 登记（3 个 `yield return null` 仍是 4 个 pump）；陈旧登记不得把池化 core 写成 Canceled，下一个租约必须 Pending 且正常完成。

