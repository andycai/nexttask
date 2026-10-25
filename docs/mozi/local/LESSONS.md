# LESSONS

> 运行期入口：初始化时通读本文件。教训在纠错的当下直接写入，不延迟到会话结束。

## 条目格式

`- [YYYY-MM-DD｜来源] **简要标题：** 发生了什么 -> 正确做法 ｜ 执行者: <check|test|type|doc|无>`

来源为闭集：用户纠正、命令失败、缺陷、更优做法、用户偏好。日期、来源与执行者的取值、`->` 分隔、活跃条数与单条长度都由 [`scripts/check.py`](../scripts/check.py) 判定（`check.py lessons`）。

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

- [2026-10-25｜缺陷] **命名空间别用 `Next.Task`：** 它让 `namespace Next.Tasks` 里的 `Task` 解析成同级命名空间而不是 BCL 类型（样例的 `Next.Task.Samples` 触发） -> 样例改为 `Next.Tasks.Samples`，新文件可写全限定名兜底 ｜ 执行者: type

## 什么时候写

- 同一类错误在本项目出现第二次；一次性笔误与 3 个月内不会再遇到的事件不写，当场改正即可。
- 写之前先搜相近标题：已有同类条目就改写它，不新增重复条目。

## 执行者

按可靠性从高到低：`check`（已进 `scripts/check.py`）> `test`（有测试覆盖）> `type`（类型或 lint 拦住）> `doc`（只有文字，没有失败信号）> `无`（连文字约束都没有，复审优先处理）。规则的强度由执行者决定，不由措辞决定；同一条教训第二次复发，就把执行者往上一级抬。
