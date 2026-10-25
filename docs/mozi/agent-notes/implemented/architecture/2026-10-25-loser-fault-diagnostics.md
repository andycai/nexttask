# Agent Note: 组合器败者结果的可见性策略

Status: implemented

## 问题

组合器结算之后，仍在运行的子任务（`WhenAny` 的败者、已故障 `WhenAll` 的兄弟）必须被消费，否则它们的
池化实例永远不归池。消费时如果该子任务已经故障，`GetResult` 会抛出它的异常，而消费方没有任何等待者可以
接收——旧实现直接在 `ConsumeQuietly` 里 `catch { }` 吞掉。

结果是线上一种很难查的形态：`WhenAny(超时, 请求)` 里请求失败、超时先赢，请求的异常就彻底消失了。
既不在 `UnobservedTaskException` 里，也没有计数，日志里也没有。这不是意外，而是文档写明的“静默消费”；
问题在于它是**唯一**选项，调用方无法按需打开可见性。

## 决策

把“怎么处理败者结果”变成一个显式策略，默认保持历史行为：

1. `NextTaskScheduler.LoserFaultPolicy`（`Ignore` / `Count` / `Publish`），默认 `Ignore`。
2. `Ignore`：只做一次 `enum` 比较后返回，不计数、不入队、不分配。相对没有诊断的版本，每次败者消费仍多一次
   `GetStatus`——那是“先判状态再消费”的代价，用来让陈旧句柄保持静默，不能宣称零增量。
3. `Count`：`LoserFaultCount` 加一，记录 `LastLoserFaultType`（存 `Type`，不分配），不发布。
4. `Publish`：在计数之外，把异常交给既有的 `NextTaskScheduler.UnobservedTaskException` 通道，
   由它按既有规则在 player loop 上发布（并沿用 `PropagateOperationCanceledException` 的 OCE 过滤）。
5. **取消不是故障**：内核把 `OperationCanceledException`（包括经 `TrySetException` 传入的）归类为
   `Canceled`。这类败者只进 `LoserCancellationCount`，**永不**发布——否则“调用方放弃”会变成告警噪音。
6. 判定“这是子任务的故障”而不是“句柄已经被消费过”：消费前先读 `GetStatus(token)`，陈旧句柄在
   `GetStatus` 上就抛错并静默返回，不会把 token mismatch 误报成业务故障。

## 曾考虑的替代方案

- **保持静默，只在文档里写清楚**：文档已经写了，仍然在评审里被判为“线上故障不可见”。文档不能替代
  一个可打开的开关。否决。
- **默认就发布**：会改变已声明的语义（`WhenAny` 的败者故障从“不报”变成“报”），既有项目会突然收到
  新告警，且无法区分“库升级”与“真的出问题”。否决为默认，保留为可选项。
- **新增每调用参数（`WhenAny(options, ...)`）**：语义更局部，但要改公开签名、加泛型重载，并让所有组合器
  都背上一个参数；对一个“诊断开关”而言过重。否决，用与 `PropagateOperationCanceledException` 同级的
  静态开关。
- **把败者故障塞进聚合任务的结果**：会让 `WhenAny` 的返回形状随“谁先完成”变化，破坏现有契约。否决。
- **只在 `Count` 模式保留类型摘要字符串**：`Type` 已经够用且零分配；字符串会每故障分配一次。否决。

## 后果

- `NextTaskScheduler` 多一个可写属性、两个计数器与一个只读类型字段。策略与类型字段用 volatile 存取：
  组合器的完成回调可能跑在后台线程上，普通 auto-property 无法保证可见性。
- 发布是**延迟**的（走 player loop 的 drain 队列），与既有的未观察异常行为一致：同一 tick 内不会同步
  回调用户处理器。
- 败者取消不计入故障计数，也不发布——这条边界写进了文档，`Count`/`Publish` 都不例外。
- 执行者：`src/NextTask.NetCoreTests/Tests.Diagnostics.cs`（三档策略、类型记录、胜者结果不受影响、
  败者确实被消费、OCE 归取消、“完成调用内不发布”与“一个 pump 后恰好一次”）。
- 已知分类窗口：`ConsumeQuietly` 先读状态再消费，两次之间若另一个消费者重置了该子任务，`GetResult` 的
  token-mismatch 会被当成业务故障上报。该用法本身违反单次消费契约，未加字符串判断去兜（不值得为违规用法
  引入脆弱分支）。
- 与 [组合器改成池化订阅节点](2026-10-22-pooled-combiner-nodes.md) 的关系：那条决定了“败者必须被消费”，
  这条决定“消费时看到故障怎么办”。两条都活跃，互不取代。
