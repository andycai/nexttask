# LESSONS

> 运行期入口：初始化时通读本文件。教训在纠错的当下直接写入，不延迟到会话结束。

## 条目格式

`- [YYYY-MM-DD｜来源] **简要标题：** 发生了什么 -> 正确做法 ｜ 执行者: <check|test|type|doc|无>`

来源为闭集：用户纠正、命令失败、缺陷、更优做法、用户偏好。日期、来源与执行者的取值、`->` 分隔、活跃条数与单条长度由写的人与复审执行——知识层不再带自检脚本，没有机械判定。

## 条目

> 你自己的教训写在下面；条目只来自本项目真实发生过的错误。

- [2026-10-21｜更优做法] **诊断冲突时以 primary LSP + build + 实跑裁决：** 辅助扫描器对本次新建的 .cs 报 CS0246/CS0103「类型/字段不存在」（复现：把已能编译的旧文件复制成新名字，立刻 113 条错）。 -> 跑 `./scripts/authority.sh`；冲突以它为准并在回复里写明。 ｜ 执行者: check

- [2026-10-21｜缺陷] **测试污染全局 tracker：** 取消/放弃类测试留下未消费任务，打挂后续用例的 tracker 断言（已发生两次） -> EditMode 加 `[TearDown]` 断言 `TaskTracker.Count == 0` ｜ 执行者: test
- [2026-10-21｜用户纠正] **测量方式错当成结论：** 管道后取 `$?` 得到的是 `tail` 的状态；`timeout` 在 macOS 不存在，导致"解析失败"是假的 -> 退出码单独取或读 `${PIPESTATUS[0]}`，探针先自证可用 ｜ 执行者: doc
- [2026-10-22｜缺陷] **fake-null 当成真 null：** `== null` 判空把已销毁对象当成调用错误抛 ArgumentNullException，销毁后启动的任务泄漏 -> 先 `(object)x == null` 认真 null，再 `x == null` 认已销毁、返回已取消 token ｜ 执行者: test
- [2026-10-22｜缺陷] **把 `yield` 当成一帧：** `await IEnumerator` 只调 `MoveNext()` 不看 `Current`，嵌套协程与 `WaitForSeconds` 被静默压成一帧 -> 协程语义对着引擎量：PlayMode 里同一条协程分别交给 Unity 协程与我们的 await 再比帧数 ｜ 执行者: test
- [2026-10-22｜命令失败] **batchmode 里的假基准：** `-batchmode -nographics` 下真实 `WaitForEndOfFrame` 永不返回，且帧 delta 只有几十微秒 -> 按帧断言前设 `Time.captureDeltaTime`，且不拿 `WaitForEndOfFrame` 当基准 ｜ 执行者: test
- [2026-10-22｜缺陷] **代际号用 core.Version：** 新实例 version=0、回池又归零，陈旧订阅节点与新租客撞号并把旧结果写进已 Reset 的 core -> 代际号用独立单调计数器，0 永不发放 ｜ 执行者: test
- [2026-10-22｜缺陷] **把已交付的结果清掉：** 池化 Return 里 `Array.Clear` 了刚交给调用方的结果数组，`WhenAll<T>` 交付全 0 -> 回池只丢引用，不碰已交付对象；池化对象清空字段前先问「这东西还是我的吗」 ｜ 执行者: test

- [2026-10-25｜缺陷] **池化对象的外部入口先验租约/代际：** 陈旧 producer 把停放中的 source 写成“出生即成功”；结算回调同步重入时旧 `Bump` 改写新租户 -> 生产/订阅/回调都验租约，回池等回调栈退出 ｜ 执行者: test

- [2026-10-25｜缺陷] **改默认语义只改了手边那份文档：** `Timeout` 改成墙钟后只改了 USAGE 两处，另六处仍写旧契约，MIGRATION 那句恰好说反，靠复审才抓到 -> 改默认值后先 grep 旧契约关键词扫全仓文档再提交 ｜ 执行者: doc
- [2026-10-25｜缺陷] **阶段标记要对相位，取消不能依赖它：** `WaitForFixedUpdate` 在 Update 轮询按帧率跑、丢步；直接迁到 Fixed runner 又让取消依赖物理步 -> 池化固定步节点驱动、promise 留 Update 看门狗 ｜ 执行者: test

- [2026-10-30｜缺陷] **被既有测试否决的快路径不要凭「这次不一样」重加：** 给 `WithCancellation` 加「token 不可取消 / 源已完成就返回 this」的短路，3 个既有用例立刻变红——它们记录的正是这三种短路为什么被移除（结果优先、放弃由 wrapper 承担、每次 race 独占消费；返回 `this` 让两个 wrapper 变成同一个任务，双双成功） -> 动一个已有语义点之前先跑它现有的用例并读用例注释，红了的断言优先于我的推理 ｜ 执行者: test
- [2026-11-01｜缺陷] **`await Delay(period)` 当周期会累积漂移：** 样板里 200 ms 周期在 16 ms tick 上跑 14 次后
  迟了 113~118 ms（每次 resume 都可能晚半帧，误差累加）；换成 `WaitUntil(() => clock >= next)` 按绝对 deadline
  排，同一轮只迟 1~9 ms -> 周期任务一律按 deadline 排，`Delay` 只用于一次性等待 ｜ 执行者: test
- [2026-11-01｜更优做法] **别把「桥接 BCL」的分配算到库头上：** 实测 await+resume 是 `NextTask.Yield` 0 B、
  `NextTask.Delay` 0 B、`Task.Delay().AsNextTask()` 168 B/op -> 评估分配时先分清是库的机制还是被 bridge 的 Task ｜ 执行者: doc
- [2026-11-01｜更优做法] **服务端/无引擎构建用一个编译期符号开接缝，不 fork 源码：** 三处 Unity 依赖
  （注入驱动、时钟、日志）若各抽一层接口，会在 Unity 热路径上加间接层；用 `NEXTTASK_NETCORE` +
  `NextTaskClock.Provider` 一个 `Func` 接缝，Unity 侧热路径一行不变，服务端侧拿到可替换时钟 ->
  先问「这个接缝在热路径上吗」，是就用编译期符号 + 单点 `Func`，不是才考虑接口 ｜ 执行者: check
- [2026-11-01｜缺陷] **跨构建的零分配断言要先热身到同样的规模：** 把 100k 的测量直接接在 1k 的热身后面，
  第一次运行报了 34512 B；用 100k 热身再测得 0 B —— 差值来自 runner 首次扩容 `pendingItems` 数组，是一次性成本 ->
  零分配断言的热身必须与测量同规模，且 `GC.Collect()` 后再空跑几 tick 把 finalizer 里的发布排空 ｜ 执行者: test
- [2026-10-25｜缺陷] **命名空间别用 `Next.Task`：** 它让 `namespace Next.Tasks` 里的 `Task` 解析成同级命名空间而不是 BCL 类型（样例的 `Next.Task.Samples` 触发） -> 样例改为 `Next.Tasks.Samples`，新文件可写全限定名兜底 ｜ 执行者: type

- [2026-12-09｜更优做法] **`SpinLock` 在本运行时比 `Monitor` 慢好几倍：** 为去掉一把无争用锁，把 `PlayerLoopRunner` 的两把
  monitor 换成一把 `SpinLock`，`pump-only` 137 -> 561 ns（+308%），`nextframe`/`delayframe` 各 +200% 以上；改成「一把 monitor」
  同一处是 137 -> 81 ns（−41%）。.NET 的 thin lock 无争用时比 `SpinLock.Enter` 便宜，`SpinLock` 只在真正自旋时才划算 ->
  短临界区先减锁的数量，别换锁的类型；换类型必须有 `./scripts/bench.sh vs <ref>` 的前后对照 ｜ 执行者: check
- [2026-12-09｜更优做法] **跨二进制 bench 差异不能当优化收益：** 线程本地池缓存与 `567cbc7` 比时 typed 组合器「快 −19%」，
  同一二进制内用环境开关做 A/B（`off on on off`）却是「慢 +14%」——差值来自两棵树的代码布局与内联决策，不是改动本身 ->
  要判一个改动赚不赚，先做同一二进制开关 A/B；跨提交比较只用来发现「有没有变慢」，不用来记账 ｜ 执行者: doc

- [2026-12-09｜更优做法] **先量地板价，再量库的开销：** 把 `exception: 10k faulted awaits` 当成库的性能问题去优化，
  实测发现这一行 23.8 µs 里约 22 µs 是平台 `throw`/`catch` 本身的成本（复用异常实例是 22.8~23.0 µs，反而略慢），
  库只占约 1.8 µs（≈8%）而其中 `Capture` 只占 0.14~0.25 µs ->
  任何「某一行很慢」先量同操作的地板价（纯 `throw`、空 pump、空 Task），地板之上的差值才是自己的份额 ｜ 执行者: doc

- 冻结候选 SHA 前先看 `git status --short`：Unity 计数可能来自未跟踪的测试文件。本次 PlayMode `InteropTests.cs` 一直没入库，README 声称的 31/31 在该 commit 的干净树上只有 29/29；`scripts/unity-tests.sh` 现在会对此打印 `WARN unity-tests: working tree differs from HEAD`。——`check`（2026-12-11，P8 验收）

## 什么时候写

- 同一类错误在本项目出现第二次；一次性笔误与 3 个月内不会再遇到的事件不写，当场改正即可。
- 写之前先搜相近标题：已有同类条目就改写它，不新增重复条目。

## 执行者

按可靠性从高到低：`check`（已进可复跑命令，如 `scripts/ci.sh`）> `test`（有测试覆盖）> `type`（类型或 lint 拦住）> `doc`（只有文字，没有失败信号）> `无`（连文字约束都没有，复审优先处理）。规则的强度由执行者决定，不由措辞决定；同一条教训第二次复发，就把执行者往上一级抬。
- 对单次几十纳秒的操作，用环境变量开关做同二进制 A/B 不可用：开关本身（`GetEnvironmentVariable`）+ 旧分支的分配，前提开销与被测量同量级或更大，结果不可解释；这类改动只能靠两个二进制各自跑、并用分配计数作旁证。——`doc`（2026-12-09，P2 续体槽位）
- 判「是不是本次改动引入的回归」前，先确认同一条断言在基线树上也出现过：`pool return race`（`Tests.Lifecycle.cs:131`）是本仓库已知偶发，报告 §9.3 基线整跑就撞到过；证据应是「失败代码逐字相同 + 基线已见过 + 本轮采样」，不是「我这轮过了」。——`doc`（2026-12-09，P2 验收）
- 跨二进制 `bench vs` 里用 `sync` 行当温度计：它不碰 player loop，它的偏移就是整张表的倾斜度；|x| > 5% 时表里所有个位数行都当漂移读。装置已强制打印 `temperature:` 行（`scripts/bench.sh`），不要再靠人记得。——`check`（2026-12-09，空闲机器首跑）
- 判断某个 `#if` 分支是否被 bench/测试覆盖时，先查 `DefineConstants` 属于哪个 csproj，不要凭宏名推断：`NEXTTASK_NETCORE` 只定义在发布用的 `src/NextTask.NetCore/NextTask.NetCore.csproj:10`，而 `src/NextTask.NetCoreTests` 直接编 Runtime 源码（`DefineConstants=TRACE;DEBUG`），所以 bench 跑的是 Unity 分支。验证方式不是读代码，而是往该分支注入一次 `throw` 看谁崩。——`doc`（2026-12-09，P6 机制被独立验收推翻）
- 别用帧数当真实时钟的替代：headless Player（`-batchmode -nographics`）帧率远高于 60 fps，`DelayFrame(60)` 会在 0.05s 的 realtime 期限之前跑完，`CancelAfterSlim` 这类断言就假红。要等真实期限时按 `Time.realtimeSinceStartupAsDouble` 轮询，帧数只用于「帧序」类断言。——`doc`（2026-12-11，macOS IL2CPP smoke）
- Unity 类型混进共享代码路径时，`verify.sh` 的宿主测试永远看不见（它编译时带 `NEXTTASK_NETCORE`），只有 server 构建会报 CS0246；发布前跑 `ci.sh` 时才发现已经晚了。 -> `verify.sh` 现已包含 `dotnet build src/NextTask.NetCore` 这条 Unity-free 编译；改共享文件后跑它，别只跑宿主测试。 ｜ 执行者: check
