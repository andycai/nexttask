# Agent Note: 多消费者完成源与池化源分家

Status: implemented

## 问题

回调式生产者需要一个能交给多个等待方的任务：发起一次加载，把任务交给排队的三个消费者。池化的
`AutoResetNextTaskCompletionSource<T>` 做不到这件事，而且它的失败方式不是抛异常，是**给错数据**：

1. 池化实例完成、被消费后回池。之后任何一次 `Create()` 都可能把同一个实例交给另一个任务，于是
   一个“完成两次”的陈旧回调会把新租客的任务写成成功，值是别人的。
2. 消费一次就 `core.Reset()`，所以第二次 `await task` 走的是 `ValidateToken` 的版本检查，抛
   `Token version mismatch`。这对“任务只能等待一次”是对的，对“给三个消费者各发一个任务”是错的。
3. 完成后 `Status` 不再可信：实例可能已经在池里，或者已经被下一个租客改写。

于是出现一个两难：想支持多消费者，就得让实例不被复用；想保持零分配，就得复用实例。二者的边界必须
画清楚，否则“顺手把池化源改成多消费者”会重新引入第 1 条。

## 决策

新增 `NextTaskCompletionSource` / `<T>`，与池化源并列存在，各自把取舍写死：

| | `NextTaskCompletionSource` | `AutoResetNextTaskCompletionSource<T>` |
| --- | --- | --- |
| 多次 await | 支持 | 不支持（第二次抛版本不匹配） |
| 完成后读 `Status` | 支持 | 不可靠（实例可能已重租） |
| 分配 | 每次实例一个；`gate` 仅在真的有人 await 时创建 | 池化，热路径零分配 |
| 陈旧引用风险 | 无（实例归调用方终身所有） | 有：未退订的回调可完成下一个租客的任务 |

具体约定：

1. **实例不再生。** 没有 `Reset()`，没有回池，`core.Version` 那套复用防护在这里不需要存在。token
   固定为 `0`：同一个源的所有任务共用一个 token，第二次 await 因此不会被版本检查拒绝。token 只在
   单个源内部比较，所以这与池化侧“0 不发放”的约定并存而不冲突。
2. **注册续体走锁，发布走 `Volatile`。** 多注册方需要的是“全部记下来”，不是无锁；把正确性押在一个
   自制的无锁多注册方握手上，换来的只是这个非热路径的一点延迟。`gate` 惰性创建，完成早于任何 await
   时不分配。
3. **先写 payload，再 `Volatile.Write(status)`，最后 flush。** 反过来的顺序在弱序 CPU（ARM64：所有
   Unity 移动目标与 Apple Silicon）上会让消费者看到 `Succeeded` 却读到 `default(T)`，或看到 `Faulted`
   却读到 `null` —— 前者是静默的错误值，后者是把真因盖成 `NullReferenceException`。认领与发布因此是
   **两个字段**：把认领编码进 `status` 会撞上 `NextTaskStatus.Succeeded == 1`，让已完成的源报 `Pending`。
4. **`TrySetException(OperationCanceledException)` 按取消结算，但保留原异常实例。** 与
   `NextTask.FromException` 的分流规则一致；保留实例是为了让“谁取消的”、堆栈与 `catch` 类型仍然成立，
   与本类型“每个等待方看到同一个异常实例”的契约一致。
5. **`ExceptionHolder` 只在赢得认领后创建。** 抢锁前创建会让输掉的调用留下一个永远不会被消费的
   holder，它的终结器会在 GC 时发布一条不存在的“未观察异常”。
6. **被放弃的故障要上报，被观察的不要。** 从未 await 的故障实例在终结器里入队到
   `NextTaskScheduler`，真正的派发在 player loop 上——终结器线程不碰 Unity API，也不跑用户代码。
   `GetResult` 一旦把结果或异常交给调用方就 `SuppressFinalize`，因此同一条故障不会报两次。Pending
   时误用 `GetResult` 不算“已观察”，否则一次误用会把之后真正的故障永久静音。

## 曾考虑的替代方案

- **把 `AutoResetNextTaskCompletionSource<T>` 改成支持多消费者。** 否决。它被池化的前提就是“一个实例
  同时只属于一个任务”；支持多消费者等于取消复用，而保留复用又会让第 1 条里“给错数据”的窗口重新打开。
  两个语义挤在一个类型上，代价是每个使用点都要读文档才能确定自己拿到的是哪一种。
- **用 `UniTaskCompletionSource` 式的“单槽 + 次级列表”，完全无锁。** 否决。`UniTask` 用的是 `gate`
  加 `VolatileRead`，不是无锁；自己写一个正确的无锁多注册方握手，风险与收益不成比例（这不是热路径）。
- **保留 `short` token 并把 0 让给新类型。** 否决。0 已被池化侧用作“未发放/已释放”的哨兵，语义冲突
  只能靠注释协调；把 token 放宽到 `int` 后，0 在单源内部只是一个等价值，两类约定各自自洽。
- **不要终结器，靠使用点自己 `Forget()`。** 部分否决。`Forget()` 覆盖了显式放弃，但覆盖不了“生产者
  出了故障、消费者在别的分支上返回了”这种真实遗漏，而那正是最难查的静默挂起。代价见「后果」。

## 后果

- 每一次 `NextTaskCompletionSource` 实例都进终结化队列，因此至少需要两轮 GC 才回收。这是为“沉默的
  故障”付的钱；池化源不付（它走自己的归还路径）。文档把这个类型定位在回调式生产者，不在逐帧热路径。
- 取消型放弃默认不会产生日志：`NextTaskScheduler.PublishUnobservedTaskException` 对
  `OperationCanceledException` 直接返回（除非打开 `PropagateOperationCanceledException`）。终结器里的
  取消分支因此默认是空转。这是与池化侧一致的行为，不在这里另立规则。
- 一个已完成的源可以任意次被读取，因此 `GetResult` 不再有“消费即失效”的语义——它与池化源的调用点
  不能混用同一个心智模型，文档里用一个表并排写出。
- 回归执行者：`src/NextTask.NetCoreTests/Tests.CompletionSource.cs` 的 `NEXTTASK_TESTING` 发布接口（在 payload
  写完、status 发布前插入一个钩子；发布构建里整段被编译掉，实测产物中零残留）。断言是确定的：钩子里
  `Status` 必须是 `Pending`，`GetResult` 必须抛。 `scripts/verify.sh full` 专门跑一趟定义该符号的构建。

  这里曾经先写了一个 20 000 轮双线程竞态版。实测（把它装到旧实现上跑 8 次）在 0–3835 之间摆动，
  其中 4 次在 fault 道一次也没抓到——概率守卫在这里不算守卫（单核 CI 上可能永远不命中），
  而且单趟耗时 4–7 秒、全套要跑四趟。换成确定性接口后既 100% 可红、又回到毫秒级。
