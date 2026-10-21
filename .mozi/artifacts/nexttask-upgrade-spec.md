# NextTask 升级方案规格

状态：方案已确认；未授权实施。本文只定义后续工作范围、顺序和验收条件，不代表已修复或已验证。

## 目标

让 NextTask 在 Unity 主线程异步场景中，以正确性、可诊断性、可验证性能和工程可用性胜过 UniTask 的对应使用体验；不以功能数量为目标，也不追求覆盖 UniTask 全部 API。

定位保持为：小而可靠、主线程优先、池化且热路径低分配的 Unity 异步运行时。当前不加入线程池、线程切换或完整 SynchronizationContext。

目标平台包括 Unity Mono、IL2CPP 与 HybridCLR。IL2CPP/HybridCLR 的真实运行验证依赖后续可用的 Unity 工程与目标设备；未完成时不得标记为通过。

## 决策

按 A → B → C → D → E 分阶段推进。每阶段拆为可独立验证的小切片；先建立复现/回归验证，再做修复。本文确认的是方案和范围，实施须由后续明确任务启动。

### 阶段 A：正确性与基础交付

- 修正 `ENABLE_IL2CPP` 条件编译路径中的 runner 归还委托，确保延迟归还保留并校验对应版本 token。
- 修正 pending 状态调用 `GetResult()` 时错误归还/重置对象池的问题。
- 令任务 `Status` 正确表达已完成但尚未 await 的状态，并复核 `AsNextTask`、`AsAsyncUnitNextTask` 快路径语义。
- 建立针对以上行为的回归用例，并建立 `ENABLE_IL2CPP` 条件编译检查。
- 确保宿主测试项目文件被版本控制并可从干净检出运行。
- 统一 Unity 最低版本、包元数据、UPM 包根目录和安装说明；补齐许可证及必要的包元数据，修正 `.gitignore` 中与本项目不符或误忽略的规则。

### 阶段 B：Unity 运行时稳健性

- 增加真实 Unity Test Framework PlayMode/EditMode 覆盖；验证 `WaitForEndOfFrame`、FixedUpdate、PostLateUpdate 等时序，不以宿主 stub 测试替代真实 PlayerLoop 验证。
- 保证 PlayerLoop 重复初始化及关闭 Domain Reload 场景下不重复注入、不遗失任务；避免重复订阅 Editor 生命周期事件。
- 将未观察异常派发到 Unity 主线程安全执行的位置，禁止在 finalizer 线程直接执行可能调用 Unity API 的用户处理器。
- 审查并优化 PlayerLoop runner 的锁与重入行为；优化必须有功能回归和性能证据，不以无测量的“去锁”为目标。
- 为对象池设定有界、可配置的保留策略，并提供必要的池统计/清理能力。
- 明确对象销毁取消的边界行为，特别是销毁后再次读取 token 的语义，并用真实 Unity 测试锁定。
- 评估手动完成源延迟回调可能污染重用实例的风险，确定并验证句柄/token 防护方案。

### 阶段 C：性能与诊断差异化

- 优化 2/3/4 元 `WhenAll`、`WhenAny` 热路径，使用强类型池化组合器，避免 `object[]`、装箱和不必要的异步解包分配；`IEnumerable` 保留为冷路径。
- 将 Tracker 登记/移除从全表清理/线性扫描改为可扩展实现；Editor 可选记录创建堆栈、挂起时长并标记超时任务。
- 增加任务/池/PlayerLoop 时机的必要统计和错误上下文；详细诊断可关闭，发布构建不承担不必要的堆栈与跟踪成本。
- 建立可复跑基准，对同步完成、异步完成、异常、取消及组合任务场景测量分配与耗时。不得把单一 `Yield` 路径的零分配结果泛化为全部 API 的保证。

### 阶段 D：有限的高价值 API

在 A～C 稳定后评估并实施：`NextTask.Forget()`、`WithCancellation`、`Timeout`、`SuppressCancellationThrow`，以及 Unity `AsyncOperation`、`UnityWebRequest`、`IEnumerator` 的取消桥接。

新增 API 必须先统一取消与异常语义，避免仅为追齐 UniTask 而扩展。async LINQ、Channel、Triggers、DOTween、Addressables、uGUI 等不在本方案范围内。

### 阶段 E：工程化与发布

- 增加 CI，运行宿主测试、IL2CPP 条件编译检查及适用的基准/质量检查。
- 建立 Unity PlayMode 测试入口、样例、包内文档、CHANGELOG 和版本/tag 发布流程。
- 提供 Unity/Mono/IL2CPP/HybridCLR 支持矩阵；实际未验证的平台明确标为待验证。
- 补充 API 文档和迁移/差异说明，记录已知限制、线程模型、组合 API 分配语义及取消时序。

## 验收标准

1. 干净检出后，文档给出的宿主测试命令可运行，且所有测试失败均使进程/CI 返回非零。
2. 回归测试证明 pending `GetResult()` 不会让活跃 promise/runner 重置或重复入池；完成但未 await 的任务状态正确。
3. `ENABLE_IL2CPP` 编译检查通过；真实 IL2CPP/HybridCLR 验证单独记录环境和结果，不得用条件编译通过替代真机验证。
4. UPM 包根、最低 Unity 版本、依赖和安装文档一致；本地路径与 Git URL 安装方式均可由干净环境验证。
5. PlayMode 测试验证实际 PlayerLoop 时序、销毁取消和重复初始化/域重载场景；无法在自动化环境验证的项目注明阻塞条件及证据等级。
6. 未观察异常不在 finalizer 线程直接调用订阅者；池化实例不会因过期 token/回调污染新租用实例。
7. `WhenAll/WhenAny` 优化前后提供相同环境下的分配与耗时基准；只有实测达到的具体路径才可声明低分配/零分配。
8. Tracker 高诊断能力仅在启用时产生可接受开销；关闭时热路径没有额外堆栈采集成本。
9. CI、版本说明、样例和支持矩阵随发布内容维护；未验证的平台与功能不标记为已支持。

## 执行纪律

- 本 spec 不启动实施；后续实施需另行发起任务。
- 每个缺陷先建立失败用例或最小复现，再修复并运行回归。
- 关键结论标记为 `实测`、`推断` 或 `猜测`；无法复现的审查发现先验证，不直接当作已确认缺陷。
- 每一切片完成时运行对应测试/构建并检查 diff；不得把未运行的 Unity/IL2CPP/HybridCLR 验证写成通过。
- 保持现有用户改动；阶段内只修改必要文件。

## 已知审查发现与验证边界

- `实测`：本次宿主命令 `dotnet run -c Release --project src/NextTask.NetCoreTests` 返回全部通过；其中 `Yield` 100,000 次路径测得 0 字节分配。此结果只覆盖宿主 stub 与该路径。
- `推断`：核心审查指出 `AsyncNextTaskMethodBuilder.cs` 的 `ENABLE_IL2CPP` 委托签名、pending `GetResult()` 归还对象池、完成状态读取等风险，需按阶段 A 编写复现/回归后确认。
- `推断`：工程审查指出测试 `.csproj` 可能被 `.gitignore` 忽略、UPM 路径/版本声明不一致、Tracker 与首帧测试覆盖不足；实施前须以 Git 跟踪状态和干净检出验证复核。
- `推断`：组合器当前存在 `object[]`/装箱冷路径，属于阶段 C 的性能优化候选；是否为项目主要瓶颈需基准确认。
- `猜测`：`LastPostLateUpdate` 与 Unity `WaitForEndOfFrame` 的绘制/呈现时序可能不等价。由真实目标 Unity 版本的 PlayMode 截屏/回调时序测试证实或推翻；阶段 B 验证前不承诺等价。

## 不在本次确认范围内

- 不要求实现完整 UniTask API，不因 API 数量作为优劣判据。
- 不加入线程池和线程切换，保留纯主线程模型。
- 不在本次创建 CI、修代码、补测试或更改包元数据；这些属于后续阶段实施。
- 阶段 D API 的具体签名和语义须在 A～C 结果基础上另行设计，不由本 spec 预先冻结。
