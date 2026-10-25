# Agent Note: 拆卸归还、记账断言与 PlayMode 预算

Status: implemented

## 问题

上一轮把“回池”推迟到 runner 交出 Update 登记之后，留下四个收尾缺口：

- `PlayerLoopRunner.Clear()`（play-mode 退出）直接丢弃 `pendingItems` / `waitQueue`，不调用
  `MoveNext`；已经完成、只等登记的实例永远回不了池。关闭域重载时池逐会话缩小，Tracker 还会残留。
- `updateEntries` 是私有不变量；记账漂移只会表现为“永不回池”，没有任何失败信号。
- `epoch` 守卫的用例只覆盖“陈旧节点打已回池实例”（那里 `waitKind` 已经先挡住），真正目标——旧节点
  打一个**新租户的新固定等待**——没有测试；删掉 epoch 比较仍然全绿。
- PlayMode 的等待循环没有帧预算，回归会挂住整个套件；“`await` 固定步结束的协程后代码在 FixedUpdate
  相位”只有文档，没有断言。

## 决策

1. 新增 `internal interface IPlayerLoopItemDropped`；`Clear()` 把条目复制出来后在**锁外**通知。
   `EnumeratorPromise` 在收到通知时先清空 Update 登记计数，再完成已经请求的延迟归还；`FixedStepNode`
   清空引用并回池（`live` 标记防重复入池）。新增 `PlayerLoopHelper.ClearTiming`（internal）供宿主测试
   模拟拆卸。
   真实 play-mode 拆卸是**每个 timing 先 `Run()` 再 `Clear()`**，且 Update 先于 FixedUpdate：停在固定步
   的协程会被 Update.Clear 丢弃，随后 Fixed 节点仍会跑完它；清空计数让这次完成能立即回池。从未完成的
   被丢弃任务仍按既有 `Clear()` 语义放弃（不 Dispose、不取消）。
2. `NEXTTASK_TASK_TRACKING` 构建里，`BeforeMoveNext` 发现 `updateEntries == 0` 直接抛错。
3. 新增 47g：取消并消费旧协程 → 重租同一实例 → 新协程停在自己的固定步 → 同一 Fixed tick 两个节点
   都触发，断言只有一次恢复。把 epoch 比较删掉时该用例变红（变异验证）。
   新增 47h：部分拆卸只清 FixedUpdate 时，节点回池并把等待降级到 Update 看门狗，协程继续而不是挂住。
4. PlayMode 增加 `SettleOrFail`，预算按**真实时间**（5 s）加帧上限而不是固定帧数——batchmode 的帧
   只有几十微秒，固定 600 帧会把 50 ms 的合法等待判成挂起（第一版就是这样翻的车）。新增
   `AwaitingCodeAfterAFixedEnd_ContinuesInTheFixedPhase`，用 `Time.inFixedTimeStep` 断言 `await`
   之后的代码仍在固定相位。

## 曾考虑的替代方案

- **让 `Clear()` 直接取消未完成任务**：改变“Clear 只丢弃、不完成”的既有语义，还会在拆卸时机跑用户
  `finally`；否决。
- **在锁内通知条目**：通知会回池/重置，可能重入 runner 的锁；否决，改为锁外。
- **用 `Debug.Assert` 做记账断言**：Release 构建里被编译掉，起不到执行者作用；改为在
  `NEXTTASK_TASK_TRACKING` 下抛错。
- **用 MonoBehaviour 的 FixedUpdate 计数器判断相位**：受注入顺序影响；`Time.inFixedTimeStep` 是引擎
  自己的答案，更直接。

## 后果

- 新增一个 internal 接口与一个 internal 测试钩子；`Clear()` 在拆卸时多一次数组分配（不在热路径）。
- 部分拆卸（只清 FixedUpdate）不再搁浅：节点回池并把等待降级到 Update 看门狗；产品拆卸顺序（Update
  先于 FixedUpdate，且每个 timing 先 Run 后 Clear）仍是唯一支持的路径。
- 回归执行者：`Tests.Lifecycle.cs` L12、`Tests.UnityAwaiters.cs` 47h、PlayMode
  `AwaitingCodeAfterAFixedEnd_ContinuesInTheFixedPhase` 与预算化后的等待循环。
- 不覆盖：IL2CPP/ARM64 真机、真实 Player 暂停、`WaitForEndOfFrame` 的呈现时序。

## 验收判据

- C-1：真实拆卸顺序（每个 timing 先 `Run()` 后 `Clear()`，Update 先于 FixedUpdate）下，停在固定步的协程被丢弃后仍由固定节点完成并回池，tracker 归零；已消费但登记未清空的实例被 `Clear()` 丢弃时立即回池（host tracker 趟，两个用例）。
- C-2：陈旧固定步节点不能驱动新租户；删除 epoch 比较时该用例变红。
- C-3：`NEXTTASK_TASK_TRACKING` 构建里 Update 记账漂移会让 runner 重新抛出并终止该趟测试，而不是只记日志；默认构建保持安静。
- C-4：PlayMode 协程等待按真实时间预算（5 s + 帧上限）在永不完成时失败而不是挂住；`await` 固定步结束的协程后代码在 FixedUpdate 相位（`Time.inFixedTimeStep`）。
- C-5：三趟宿主 + EditMode + PlayMode 全绿，bench 分配预算不变，`check.py` 与 `release-check.sh` 通过。
