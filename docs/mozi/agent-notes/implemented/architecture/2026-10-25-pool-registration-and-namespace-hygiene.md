# Agent Note: 统一池注册的原子性与测试命名空间

Status: implemented

## 问题

两处遗留的卫生问题会在下一次改动里变成真问题。

- **池的惰性注册是“先查后设”。** 到 2026-10-25 为止，12 个池化类型在首次 `Rent` 时检查一个
  `bool` 标志，再调用 `TaskPool.RegisterPool`（三个线程桥池在 base 上已经是 CAS）。线程投递落地后，任意工作线程都能触发首次使用；两个线程同时通过检查时，
  同一个池会被登记两次，`TaskPool.PoolTypeCount` 与 `PooledCount` 会重复计数，`ClearAll()` 也会
  对同一个池清两次。功能上没有损失（`TaskPool<T>` 自身由 CAS 保护），但统计与清理的契约不再成立。
  这类竞态无法在测试里确定性复现：32 线程的首次使用探针在旧代码上也没有触发重复登记。
- **Unity 测试命名空间是 `Next.Task.Tests`。** 只要同一编译里存在 `Next.Task…` 命名空间，
  `Next.Tasks…` 命名空间里的 `Task` 就会解析到同级命名空间而不是 BCL 类型——样例的
  `Next.Task.Samples` 已经踩过一次（见 `local/LESSONS.md`）。新加的线程 PlayMode 用例沿用了同一个命名空间，等于把陷阱留给下一次编辑。

## 决策

- **所有池注册点统一用原子比较交换。** 标志改为 `int`，首次检查本身就是抢占：
  `if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) != 0) return;`。
  恰好一个线程执行 `TaskPool.RegisterPool`，其余直接返回。全限定写法与 `NextTask.Threading.cs`
  的三个桥池一致，不需要额外的 `using`。
- **Unity 测试命名空间统一为 `Next.Tasks.Tests`（Editor 为 `Next.Tasks.Tests.Editor`）**，
  两个 `.asmdef` 的 `rootNamespace` 同步。装配名保持 `Next.Task.Tests.Runtime` /
  `Next.Task.Tests.Editor`：装配名不参与 C# 类型解析，而 Unity 的测试运行器、`.asmdef` 的
  `references` 与 `.meta`/GUID 都绑在装配名上，改名只会制造一次无收益的连带变更。
- **API 索引补上公开构造函数**：`SwitchToMainThreadAwaitable(PlayerLoopTiming, CancellationToken)`。
- **被替换的机制要标注。** 2026-10-22 的协程记录里“PlayMode 用 600 帧预算”是当时的实现；预算已在
  2026-10-25 改成 5 秒真实时间 + 帧上限，原句补上指向新记录的说明，而不是改写历史结论。

## 验收判据

- C-1：Unity 测试源码中不再出现 `namespace Next.Task.Tests`，两个 `.asmdef` 的 `rootNamespace` 为
  `Next.Tasks.Tests` / `Next.Tasks.Tests.Editor`；EditMode 与 PlayMode 全绿，装配名不变。
- C-2：运行时代码中不存在 `static bool poolRegistered` 或“先查后设”的注册写法，每个注册点都以
  `Interlocked.CompareExchange` 的返回值决定是否登记；宿主测试全绿。
- C-3：API 索引列出 `SwitchToMainThreadAwaitable(PlayerLoopTiming, CancellationToken)`；
  README 的 PlayMode 计数与实际运行一致；旧 note 的 600 帧预算已标注取代；`check.py` 通过。
- C-4：行为等价：默认 / tracker / `ENABLE_IL2CPP` 三趟宿主测试的 PASS+SKIP 计数与 base（`7fad3ca`）
  逐项相同且 0 失败，两个独立探针、bench 分配预算与 `release-check.sh` 的结果不变；条数随测试增删
  而变，不在判据里写死。

## 曾考虑的替代方案

- **改掉 `.asmdef` 的装配名。** 否决：装配名不参与类型解析，改名要同时动文件名、Editor 装配的
  `references` 和任何按名字过滤测试的 CI 配置，收益只是名字好看。命名空间才是 `Task` 解析的作用域。
- **给 `TaskPool.RegisterPool` 加类型键去重。** 否决：CAS 已经保证每个池恰好登记一次；再在注册表里
  做一层去重，是用第二份状态去兜第一份状态的底。注册表保持“调用方保证只调用一次”的窄契约。
- **用锁代替 CAS。** 否决：注册每类型只发生一次，锁的重量与它保护的工作量不成比例；而且锁会让
  `Rent` 的热路径多一次分支判断。
- **把 600 帧的原句直接改成新预算。** 否决：那会让 2026-10-22 的记录描述一个当时不存在的实现；
  历史结论保留，补一行指向取代它的记录。

## 后果

- **收益**：每个池的登记次数由类型系统之外的并发原语保证；统计与 `ClearAll()` 不再可能重复计数。
  测试程序集不再制造 `Next.Task` 命名空间，未来在测试里使用 BCL `Task` 不需要全限定名兜底。
  文档索引与实际公开构造函数一致。
- **代价**：装配名仍以 `Next.Task.Tests` 开头，读者可能误以为命名空间还在——`.asmdef` 的
  `rootNamespace` 与源码已指向 `Next.Tasks.Tests`，新文件会落在正确命名空间。
- **一次性的登记**：标志在 `TaskPool.RegisterPool` 之前置位；如果登记本身抛错（OOM），标志不复位，
  该池对 `PooledCount`/`ClearAll()` 不可见。旧写法同样如此，不是本次引入的回归；登记只影响统计与
  清理，不影响租借。
- **执行者**：CAS 与命名空间由复审与 grep 判据（C-1、C-2）钉住；竞态的“恰好一次”无法用测试确定性
  复现，属 `推断`（`Interlocked` 的语义）而不是 `实测`。

> 后续（2026-11-03）：装配名已按 Unity 官方 Package layout 统一为
> `NextTask.Editor.Tests` / `NextTask.Tests`（命名空间仍是 `Next.Tasks.Tests`，
> 上文的命名空间结论不受影响）；本文档的装配名记录属于当时状态。
