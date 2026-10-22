# Agent Note: 让 tracker 断言可证伪

Status: implemented — 已交付；原先"永远通过"的断言现在能红

## 问题

`TaskTracker.TrackActiveTask` 带 `[Conditional("UNITY_EDITOR")]`，宿主测试工程不定义这个符号，因此宿主里
所有 `TaskTracker.Snapshot().Count == 0` 断言在编译期被删掉——它们永远"通过"，验收表里的"Tracker 归 0 ✅"
没有被验证过。更糟的是打开跟踪后才发现：`Dictionary<INextTaskSource, Entry>` 的 key 是**强引用**，tracker
自己钉住了所有未消费任务，连 `ExceptionHolder` 的 finalizer 都不再触发（"未观察异常"测试当场转红）。

## 决策

1. `TrackActiveTask` / `RemoveTracking` 增加第二个 `[Conditional("NEXTTASK_TASK_TRACKING")]`：Unity 侧靠
   `UNITY_EDITOR`，宿主侧靠这个符号。两个 `Conditional` 是 OR，互不干扰。
2. 存储换成 `ConditionalWeakTable<INextTaskSource, Entry>`：按引用身份作弱键，任务一可回收条目即消失，
   手写 `Purge` 删除。强键字典是"诊断工具制造它要找的泄漏"，不可接受。
3. `TaskTracker.Enabled` 默认 `false`：Editor 里每个任务一次 `Entry + WeakReference` 是真实开销，
   而玩家构建里调用点本来就被编译删除。Tracker 窗口开着时置 `true`，测试显式打开。
4. `RemoveTracking` **不**受 `Enabled` 约束：开关关掉时也必须能删掉已有的条目，否则残留条目会一直挂到
   任务被回收。
5. 宿主断言改成"与本场景基线比较"：`MarkTrackerBaseline()` + `CheckTrackerDrained()`。原因是库里
   "已完成但未消费的任务仍被跟踪"是**设计**，早先场景故意留下的任务不该算到后续场景头上；差值 > 0 才算泄漏，
   失败信息会连 `类型#id` 一起打印（`TaskTracker.DescribePending()`）。
6. `./scripts/verify.sh` 默认就跑两趟（默认 + `NEXTTASK_TASK_TRACKING`），`il2cpp` 再加第三趟。
   零分配断言在 tracker 趟标记 `SKIP` 并打印实测值——那一趟按设计分配，零分配结论属于发布构建。

## 曾考虑的替代方案

- **给宿主工程全局定义 `UNITY_EDITOR`**：否决。那会同时打开其它 editor-only 分支，测的就不再是发布形态；
  而且 `verify.sh` 的每一趟都该只表达一件事。
- **保留强键字典，靠 `WeakReference` + 手动 `Purge` 兜底**：否决，实测证明它会让 finalizer 测试失败；
  弱键表顺带让注册变成真正的 O(1) 且不需要探测阈值。
- **让 tracker 默认开启，只在基准里临时关闭**：否决。默认开启等于把诊断开销装进每个用 Editor 的项目；
  反过来（默认关、窗口/测试开）让"谁需要谁付钱"。
- **把 `Enabled` 也加到 `RemoveTracking` 上**（对称好看）：否决，会造成关闭开关后条目永久残留。

## 后果

- `TaskTracker.Count` / `Snapshot()` / `Clear()` 变成枚举实现（O(n)，只服务诊断与测试，不在热路径）。
- `ConditionalWeakTable` 的 `Clear()` 在部分 Unity profile 上缺失，所以用枚举 + `Remove` 实现。
- tracker 趟的断言数从 160 涨到 168：新增了正向对照与按基线归因的 drained 断言。
- 执行者：`scripts/verify.sh` 的 tracker 趟（可证伪：破坏 `RemoveTracking` 立即 4 条红），加上
  Unity EditMode / PlayMode fixture 的 `[SetUp] EnableTracking` + `[TearDown]` 归零断言。
