# 提速 100× 与代码减半：方案与实施记录

日期：2026-12-08 起 ｜ 状态：§0–§8 是方案，§9 是逐轮实施记录。**先读 §9.12（终稿索引）**，再看 §9.13（空闲机器上的第一条真判决）
与 §9.14（P6，含一次机制更正）
本文件的 `PASS` 只认实跑的命令输出；每轮由谁跑的、缺口是什么，都写在各轮小节里。

---

## 0. 结论先行

| 目标 | 判定 | 依据 |
| --- | --- | --- |
| 速度提升 100× | **按当前口径不可达，且当前不可判定** | 纯内存路径实测已到 4.6–5.0 ns/op（`sync` 行；P2 之前是 16–18 ns），100× 要求 0.046 ns/op ≈ 十分之一个时钟周期，物理上不可能；同时 §2 里同一二进制的两趟单行抖动最高 63× |
| 不破功能砍一半代码 | **两个条件互斥** | 测试占受控代码 48%（7 707 / 16 063 行）。只删测试就能"达标"，但那正好让"不破坏功能"不可验证 |
| 可达的诚实目标 | 热路径 **1.5–4×**；发布面代码 **−18% ~ −25%** | 见第 4、5 节 |

这不是拒绝任务。下面给出：为什么现在的数字不能用（第 2 节，实测）、把测量修成可判定的一步（第 3 节）、以及拆开后的真实收益路径（第 4、5 节）。

**做完之后的实际结果见 §9.13**（对照 `30d022a`）：热路径真正兑现在派发与续体两条线上
（`runner` −57.5%、`yield` −52.9%、`pump-only` −39.8%、`delayframe(1)`/`nextframe` 各 −38%），
八个方向里五个被测量证否；`src/` 净 **+120 行**（505 增 / 385 删，性能改造的净增来自
槽位结构与注释），离 §0 说的 −18~−25% 很远——重复块实测上限只有 176 行，见 9.2。

---

## 1. 行数账本（实测，`wc -l` 于本次会话）

受控代码共 **16 063 行**：

| 区域 | 行数 | 占比 |
| --- | --- | --- |
| Runtime（发布面） | 7 090 | 44.1% |
| Editor（发布面） | 148 | 0.9% |
| Samples~ / ServerSample | 94 + 499 | 3.7% |
| Unity 测试 | 1 298 | 8.1% |
| 宿主测试 `NextTask.NetCoreTests` | 5 810 | 36.2% |
| 服务端测试 | 599 | 3.7% |
| `scripts/` | 525 | 3.3% |

- **测试合计 7 707 行 = 48.0%**
- **发布面（Runtime + Editor）= 7 238 行**，砍半后需剩 3 619 行
- 文档另计 2 668 行（README 385 / USAGE 1 516 / CHANGELOG 302 / COMPATIBILITY 259 / MIGRATION 121 / RELEASING 85）
- 13 个最大的 runtime 文件里：注释 961 行 + 空行 865 行 = 1 826 行，占这些文件 26.6%
- 运行时共 97 处 `#if/#else/#endif/#region`，10 处 `NEXTTASK_TESTING` 接缝

---

## 2. 现状测量：两趟同一二进制，数字自相矛盾（实测）

同一台机器、同一编译产物、同一命令，连续跑两趟：

| 场景 | 第 1 趟 ns/op | 第 2 趟 ns/op | 抖动 |
| --- | ---: | ---: | ---: |
| runner: 50k continuations | 5 783.8 | 295.2 | **19.6×** |
| pool overflow: 200k | 611.7 | 2 322.3 | 3.8× |
| yield: 100k awaits | 3 053.7 | 1 653.8 | 1.8× |
| nextframe: 10k | 3 374.6 | 2 069.2 | 1.6× |
| delayframe(1): 10k | 3 531.3 | 5 834.8 | 1.7× |
| **sync: 10k FromResult chains** | **15.9** | **18.3** | **1.15×（唯一稳定行）** |
| whenall 2-ary | 12 536.5 | 199.9 | **62.7×** |
| whenall 3-ary | 164.0 | 206.9 | 1.3× |
| whenall 4-ary | 215.5 | 900.2 | 4.2× |
| whenall typed array-of-3 | 933.0 | 296.0 | 3.2× |
| whenall 3 pending (nodes) | 11 689.9 | 4 113.5 | 2.8× |
| whenany 3 pending (nodes) | 17 826.5 | 19 997.2 | 1.1× |
| whenall typed list-of-3 | 530.5 | 3 280.6 | 6.2× |
| whenany 4-ary typed | 3 093.7 | 508.4 | 6.1× |
| exception: 10k faulted | 245 448.9 | 5 901 624.8 | **24.0×** |
| cancel: 10k pre-canceled | 196 801.1 | 5 321 756.3 | **27.0×** |

整趟耗时：第 1 趟 **50 s**，第 2 趟 **4 min 40 s**（5.6×）。

### 三个反证

1. **同形状不同量级**：`WhenAll` 2 元与 3 元走同一个 `CombinePromiseBase<TSelf,TResult>` 引擎、同样零分配，第 1 趟相差 **76×**（12 536 vs 164 ns），第 2 趟又变成 1.0×。差 76 倍不可能是代码结构差异。
2. **工作量与耗时反相关**：`runner: 50k`（5 万个续体 + 2 帧）第 1 趟 289 ms，而 `pool overflow: 200k`（20 万个 + 分配）第 1 趟只有 122 ms。做 4 倍工作反而快 2.4 倍。
3. **地板已经很低**：`sync` 行当时 16–18 ns/op，且跨两趟只变 15%；P2 之后同一行降到 **4.6 ns**（§9.13 的装置复测，与 §0 一致）。这行只做「await 一个已完成任务」，不碰 player loop、不碰池。**它就是本库纯内存路径的地板 ≈ 14 个时钟周期。** 若要在这类行上快 100×，等于要求 0.14 个时钟周期。

结论：`scripts/bench.sh` 目前**不能**用来判定任何倍数，包括"有没有变快"。拿它当 100× 的验收器，跑出来的任何数字都会被后来的读者误当成证据。

---

## 3. 阶段 0：先把测量修成可判定（阻塞项，必须先做）

没有这一步，第 4 节任何优化都无法证明有效，用户的 100× 也无法判真假。

### 3.1 加一行"空转基准"

在 `Bench.cs` 里加一个不创建任何任务的场景：

```
pump-only: 100k empty frames
```

之后每个场景都满足 `库内成本 ≈ row_ns − pump_ns`。这一行是把"库变快了"和"机器忙了"分开的唯一手段，也是第 4 节所有上限表的输入。

### 3.2 其余三条测量纪律

| 编号 | 要求 | 判据（可失败） |
| --- | --- | --- |
| M1 | 每场景 ≥3 次预热、≥5 次取样，报**中位数**与 min–max | 同场景跨两趟的中位数偏差 < 10% |
| M2 | 场景按轮次交错跑（round 1 全跑一遍、round 2 再全跑一遍），不按场景连续跑 | 2 元/3 元 `WhenAll` 同形状比 < 2× |
| M3 | 每场景前后打印 `GC.CollectionCount(0/1/2)` 与 `GC.GetTotalPauseDuration()` 增量 | 能定位"一次性停顿"落在哪个场景 |
| M4 | 记录 CPU 型号、`nproc`、负载（`uptime` 首行）写进输出表头 | 换机器/换负载时数字不可比这件事写进 stdout，不靠人记 |

`TieredCompilation=false` 是刻意保留的（finalizer 测试需要），但它意味着首次调用的全量 JIT 落在计时窗口里 —— M1 的预热次数要按此设定，而不是照抄默认 JIT 的经验值。

### 3.3 验收

```
./scripts/bench.sh > /tmp/a.txt && ./scripts/bench.sh > /tmp/b.txt && diff <(cut -c1-46,59- /tmp/a.txt) <(cut -c1-46,59- /tmp/b.txt)
```

判据：除耗时列外无差异；中位数逐行偏差 < 10%。达不到就先修测量，不谈优化。

---

## 4. 阶段 1：提速（按预期收益排序）

标注：`实测` = 本次跑过；`推断` = 读码追溯；`猜测` = 明说。

### 4.1 上限由 Amdahl 决定，不由优化技巧决定

每行的可达倍数 = `row_ns / 库内成本`。库内成本占比越大，天花板越低。所以**先做 3.1**，否则下表只能给区间。

| 优化动作 | 目标位置 | 机制 | 预期 | 置信 |
| --- | --- | --- | --- | --- |
| P1 派发去锁 | `PlayerLoopRunner.AddAction` / `RunCore`（`PlayerLoopHelper.cs:149,205`） | 现在每次入队 2 把锁、每帧 2 把锁。改单生产者环形队列（`Interlocked` 取位 + `Volatile` 写），跨线程与满载回退到现有 `waitQueue` | 派发 2–6× | 推断 → **已交付：单 gate，`pump-only` −41%（§9.8）** |
| P2 续体不进池 | `ContinuationAction.Create` / `MoveNext`（P2 前的 `PlayerLoopHelper.cs:54-92`，该类型已随 P2 删除） | 每次 await 一次 rent+push（2 次 CAS + 2 次字段写 + 一层间接跳）。runner 内改用续体槽位直存 | 单次 await −15~30% | 推断 → **已测：池往返 27~32 ns，转正（§9.10）** |
| P3 池改线程本地 | `TaskPool<T>.TryPop/TryPush`（`NextTaskSource.cs:977,999`，当时行号） | 每次租/还一个全局 CAS 门；单线程下比不复用还贵。改 `[ThreadStatic]` 自由表 + 批量搬运 | 租/还 2–4× | 推断 → **已测：净负，证否（§9.7）** |
| P4 取消改注册 | `LoopPromise.MoveNext`（`NextTaskSource.cs:599`） | 每个挂起 promise 每 tick 查一次 token；8000 个挂起就是 8000 次/帧。改 `Register` 回调置脏位，保留一 tick 延迟门以守住"下一 tick 才观察到取消" | 大量挂起时数倍；微基准无感 | 推断 → **已测：该行即 throw 地板价，证否（§9.10）** |
| P5 异常路径 | `ExceptionHolder` / `TrySetException`（`NextTaskSource.cs:67,431`） | `ExceptionDispatchInfo.Capture` 在 *set* 时就抓栈。改为 holder 存 `Exception`，在 `GetResult` 重抛时再 capture | 故障路径 1.5–3× | 推断 → **已测：那一行是 throw 地板价，证否（§9.9）** |
| P6 主线程判定缓存 | `PlayerLoopHelper.IsMainThread`（`:338`） | 每次 `Delay`/`NextFrame` 创建都读 `Thread.CurrentThread.ManagedThreadId`（`Delay` 路径同一答案问了两遍）。缓存到 `[ThreadStatic]` | 小，但零风险 | 推断 → **已测：0.3 ns/次，交付（§9.14）** |

### 4.2 为什么 100× 不在上表里

要单行 100×，必须满足二者之一：

- **该行库内成本 ≤ 1% 总时间** —— 那么剩下的 99% 是 harness 或引擎，优化库无意义。`yield` 行（1.65 ms）里每 op 还含一整帧 pump，属于此类。
- **当前存在一次性缺陷**（O(n²)、每 op 重编译、锁膨胀）—— 那属于"修 bug"或"修环境"，不是优化。第 2 节的三处 20–60× 抖动正是这类嫌疑，而它们在第 2 趟自己消失了。

按现有证据，真实天花板是 **1.5–4×**。若 3.1 的 `pump-only` 行显示泵本身占了 90%+，所有含帧场景的上限还会进一步压低，此时"提速"的正确提法是"降每帧固定开销"，而不是每 op 倍数。

### 4.3 验收（每片都要跑）

```
./scripts/verify.sh            # 宿主行为 + 零分配断言
./scripts/verify.sh il2cpp     # 含 tracker 真断言一趟
./scripts/server-tests.sh full # 服务端形态 + 分配预算
./scripts/bench.sh             # 分配预算超了直接 FAIL，见 Bench.cs:54
# ./scripts/unity-tests.sh     # 需带 license 的编辑器，不在 CI 内
```

每片必须同时满足：三套断言全绿 + `Bench.cs` 里既有的分配预算不回归（`whenall 2/3/4-ary` 0 B/op、typed array 40 B/op 等）。**允许耗时变动的只有被优化的那一行**，其余行的中位数偏差也必须在 M1 的 10% 内。

---

## 5. 阶段 2：精简

### 5.1 账本先说清楚

- 若"代码库" = 全部受控代码（16 063 行）：砍半 = 8 032 行。**只删掉测试（7 707 行）就到 8 356 行，正好"达标"** —— 代价是"不破坏功能"从此无法验证，第 4 节的验收也全部失效。
- 若"代码库" = 发布面（7 238 行）：砍半 = 3 619 行，需删掉 3 619 行**功能代码**，等于砍掉 README「不做」清单之外的大半个 API。

所以"砍一半"必须改口径，否则两个条件不可能同时成立。

### 5.2 免费收益：去重（不删任何 API）

| 编号 | 对象 | 现状 | 预估 |
| --- | --- | --- | --- |
| S1 | `AsyncNextTask<TStateMachine>` vs `<TStateMachine,T>`（`AsyncNextTaskMethodBuilder.cs:139,252`） | 112 + 113 行，除返回类型外逐行同构 | −70 ~ −90 |
| S2 | `LoopPromise.GetResult` vs `AutoResetNextTaskCompletionSource.GetResult`（`NextTaskSource.cs:658,832`） | 同一段"pending 不许回池"的守卫在 `LoopPromise`、`AutoResetNextTaskCompletionSource`、`CombinePromiseBase`、`AsyncNextTask<,>` 中各写一遍 | −30 |
| S3 | `CombinePromiseBase` 的 2/3/4 元订阅循环（`NextTask.WhenAll.cs` 的三个 `Create`、`NextTask.Combine.Array.cs` 的三个循环） | 6 处近同构手写循环 | −120 |
| S4 | `#if NEXTTASK_TESTING` 接缝（10 处） | 分散在池/组合器/返回路径 | 抽出后行数持平，可读性↑ |
| S5 | 注释压缩（13 个主文件 961 行注释） | 大量注释记录的是"为什么不是看起来那样"，**是本仓库最贵的资产** | −400 ~ −600，但会毁掉复审依据 |

S1–S3 合计约 **−220 ~ −240 行**，无功能损失、无分配回归（都是同构合并，不引入数组/装箱）。

**实际结论**：S3 与桥合并已交付（净 −61 与 −71 行，§9.1）；**S1、S2 都判定不可交付**（§9.2：合并要在热路径加
vtable 槽或改公开 API）；S4 未做（行数持平，纯可读性）；S5 不做（注释是本仓库最贵的资产）。

### 5.3 有代价收益：删功能菜单（每项都要连带删测试）——**已否决，不执行**

> 2026-12-09 拍板：**不做**。原话「§5.3 不做，不能删功能」。下面的菜单保留为记录：它说明
> 「再瘦 27.5%」的代价是砍掉一半公开 API，这个方向到此为止，后续瘦身只在零 API 损失的范围内做。

下表带 `≈` 的行数是 `推断`（按文件/类型范围估算，未逐项 `wc`）；不带 `≈` 的是整文件 `实测`。执行前对每项单独取数。

| 删什么 | 代码行 | 连带测试行 | 破坏什么（README/CHANGELOG 明写的能力） |
| --- | ---: | ---: | --- |
| 协程桥（`IEnumerator` / `CustomYieldInstruction` / `WaitForSeconds`） | ≈480 | ≈470 | 「Unity 对象 await」整节、`EnumeratorSemanticsTests`、PlayMode 协程逐帧对照 |
| `UnityWebRequest` awaiters + 取消桥 | ≈130 | ≈150 | 4 条 README 用法、错误分类契约 |
| `AsyncOperation` / `ResourceRequest` awaiters | ≈170 | ≈120 | 同上 |
| 多消费者 `NextTaskCompletionSource` | 364 | 352 | CHANGELOG「Unreleased / Added」头条 |
| `TaskTracker` + Editor 窗口 + 构建门 | ≈349 | ≈266 | 诊断章节、`verify.sh` tracking 趟 |
| IL2CPP 延迟归还兜底 | ≈120 | — | IL2CPP/ARM64 目标（本就未真机验证） |
| 手动/服务端构建 | ≈280 | 599 | README 表格第二行、服务端形态、`server-tests.sh` |
| 2/3/4 元组合器（换数组适配器） | ≈278 | ≈300 | **README 明写的 0 B/op 预算** —— 见 5.4 |

全删 ≈ **2 170 行 runtime + 2 257 行测试 ≈ 4 427 行（27.5%）**，且公开 API 少一半。

### 5.4 两个目标在这里打架（2026-12-09 已裁决：不删功能，接受互斥）

- 2/3/4 元 `WhenAll`/`WhenAny` 存在**唯一理由**是"不分配 params 数组、不装箱"（`NextTask.WhenAll.cs` 的 `Create` 注释、README 分配表）。
- 合并成数组适配器能省 ~200 行，但每次调用多一次数组分配，`bench.sh` 里 0 B/op 的预算立刻变红。
- 同理 S1 若引入一层抽象基类，热路径多一次间接调用。
- 结论：**去重与零分配在本库是同一枚硬币的两面**，任何"减行"都要先问"这一步在热路径上吗"（`docs/mozi/local/LESSONS.md` 2026-11-01 已有同结论）。

### 5.5 可达的精简目标

| 口径 | 目标 | 组成 |
| --- | --- | --- |
| 发布面行数（7 238） | **−18% ~ −25%**（→ 5 400 ~ 5 900） | S1–S3 去重 240 + 注释压缩 600 + 删 IL2CPP 兜底 120 + 删 tracker 349 + 精简 `#if` 结构 |
| 全部受控代码（16 063） | **−25% ~ −30%** | 上项 + 服务端形态（含测试 879） |
| 要 −50% | 必须删掉 3/4 的测试 + 1/4 的库 | 不建议：验收能力同时归零 |

---

## 6. 执行顺序

1. **P0 / 3.1–3.3 修测量** —— 半天。产出：可判定的基线 + `pump-only` 行。在这一步之前不要动 runtime 一行。
2. **P1 + P3** —— 收益最大、风险集中，一片一提交；每片跑 3.3 的对照。
3. **P2、P5、P6** —— 小步，逐片验。
4. **P4** —— 需要新场景（8 000 个挂起 `Delay`）才能证明，否则是猜测。
5. **S1–S3 去重** —— 与 2–4 交错做，每片都必须让分配预算保持原值。
6. **S5 注释压缩** —— 放最后，且逐文件复审；注释删多了下一轮复审没有依据。

每片结束的固定动作：`./scripts/verify.sh` + `./scripts/bench.sh` 对照 + 本地提交（未推送）。

---

## 7. 需要任务发起人决定的三件事

> **2026-12-09 已全部结算，保留为历史**：第 1、2 条的答案是「不换口径，按物理与量级判定」（§0、§4.2）；
> 第 3 条由本人裁决**不删功能**，§5.3 的菜单因此作废（见 §5.3 顶部横幅与 Agent Note
> `simplification/2026-12-09-slimming-stops-before-api-loss.md`）。

1. **"100×"的口径**：是"某一行 ns/op"、"每帧 N 次 await 的总墙钟"、还是"某个真实游戏场景的帧耗时"？三者可达量级差一个数量级。建议取第三个，并把判据写成一条可复跑命令。
2. **"代码库"的口径**：全部受控代码（含测试）还是发布面？前者只能靠删测试达标。
3. **"不破坏功能"的边界**：README 里的「不做」清单是边界，那么「已做」清单里的项（协程桥、多消费者源、诊断、服务端形态）是否允许删？允许删哪几项，我按 5.3 的菜单执行并连带删测试。

---

## 8. 本次会话做过什么

- 读码（通读）：`NextTaskSource.cs`、`NextTask.cs`、`NextTask.Delay.cs`、`NextTask.Cancellation.cs`、`NextTask.Combine.cs`、`NextTask.Combine.Array.cs`、`NextTask.WhenAll.cs`、`NextTask.Threading.cs`、`PlayerLoopHelper.cs`、`AsyncNextTaskMethodBuilder.cs`、`TaskTracker.cs`；`Bench.cs`、`HostLoop.cs`、`Stubs.cs`、`NextTask.NetCoreTests.csproj`、`scripts/bench.sh`、README、CHANGELOG 前 60 行；知识层四份。
- **未通读**：`UnityAwaiters.cs`、`NextTask.CompletionSource.cs`、`CancellationTokenExtensions.cs`、`PlayerLoopHelper.Manual.cs`、`NextTaskLog.cs`、`NextTaskVoid.cs`、全部测试文件、USAGE/COMPATIBILITY/MIGRATION。涉及这些文件的结论（5.3 中协程桥、awaiter、多消费者源）只依据行数与类型清单，属 `推断`。
- 实跑：`dotnet run -c Release --project src/NextTask.NetCoreTests -- bench` 两趟（第 2 节数据）。
- 未修改任何代码。`project.assets.json` 因沙箱无网络先失败一次、随后用 `dotnet restore` 还原成功，内容与仓库状态一致。

---

## 9. 实施记录

### 9.0 怎么读这一节

**关于 `file.cs:行号`**：正文里的行号是**记录那一刻**的行号。P1（一把 gate）与 P2（续体进槽位）两个提交重排了
`PlayerLoopHelper.cs`、`NextTaskSource.cs` 的文件结构，所以早先几轮的行业务行号会漂移几行到几十行。要定位就
`grep -n <标识符>` 找符号，别把行号当契约；§9.12 与以后各节用的行号是终稿 HEAD 上的。终稿验收时修正过的：
`PlayerLoopHelper.cs:338`（`IsMainThread`）、`NextTask.Delay.cs:292`（`canReadNow`）、`Tests.cs:742`（worker 断言）。

9.1–9.5 是**第一轮快照**（当时只有 P0/S3/桥合并三片，性能方向全部阻塞），9.6–9.11 是其后四轮：
桥合并复审、P3 证否、P1 交付、P5 证否、P4 证否与 P2 交付。**当前状态以 §9.12 为准**；
各轮小节保持原样不改，因为里面记的是当时拿到的证据与当时的判断，改它等于伪造记录。

### 9.1 已交付

| 切片 | 提交 | 内容 | 证据 |
| --- | --- | --- | --- |
| P0 测量装置 | `30d022a` | `scripts/bench.sh` 加空转行、9 轮采样、负载门与 CPU 时间列（`Bench.cs`）；判据改用**最小值**（干扰只会给墙钟做加法） | 稳定性未证明，见 9.3 |
| S3 组合器序言 | `4f239a0` | 十个组合器形状（WhenAll 2/3/4 元、WhenAll 数组 typed/void、WhenAny 2/3/4 元、WhenAny 数组 typed/void）重复的订阅序言合并成 `CombinePromiseBase.SubscribeChild` 两个重载；净 −61 行 | `./scripts/verify.sh il2cpp` exit 0 / 2363 PASS / 5×`ALL TESTS PASSED` / 0 FAIL，与基线 `1fdc312` 同值 |
| S3 复审处置 | `d5020ba` | 两处 P3 注释修正（文件头注释与实现矛盾、`SubscribeChild` 未说明「true 不等于订阅成功」）；第三处 P3（把基类挪出 `NextTask.Combine.Array.cs`）判为纯 churn，仅记录 | 同一命令复跑：exit 0 / 2363 / 5× / 0 FAIL |
| 桥合并 | `f178626` | `TaskBridge` / `TaskBridge<T>` 合并成 `TaskBridge<TResult>`（`Task` 字段 + `AutoResetNextTaskCompletionSource<TResult>`；空桥就是 `TaskBridge<AsyncUnit>`）；净 −71 行（16 增 / 87 删），两个类原本都是 `internal`，公开面零移动 | verify exit 0 / 2363 PASS / 5× / 0 FAIL；B 5/5 PASS；C 无 P0/P1 |
| 桥合并复审处置 | `7a94178` | C 的两条 P2 落地：回退臂从三元改成 `else if (t is Task<TResult> typed) … else { Debug.Assert(typeof(TResult) == typeof(AsyncUnit)); s.TrySetResult(default); }`；补 `Tests.Threading` 的「无结果桥」用例——该分支此前**零覆盖**（唯一走 `TaskBridge<AsyncUnit>` 的是示例程序 `ServerSample/Program.cs:108,259`） | 同一命令复跑：exit 0 / 2375 PASS（+12）/ 5× / 0 FAIL |

### 9.2 判定为不可交付的切片（不是没做，是做了并证否）

- **S1 合并两个 `AsyncNextTask<SM>` / `<SM,T>` builder**：`IStateMachineRunnerPromise.Task` 与 `<T>.Task` 的返回类型不同，而 builder 的 `Task` 属性被 async 方法返回类型绑定 —— 合并要么改公开 API，要么双接口显式实现（热路径加 vtable 槽）。三个 builder 逐字重复的 `AwaitOnCompleted`/`AwaitUnsafeOnCompleted`/`Start` 的差异点正是「调哪个 runner」，抽不干净。
- **S2 合并 `LoopPromise` / `AutoResetNextTaskCompletionSource<T>` 的 pending 不回池守卫**（`NextTaskSource.cs:701`、`:851`）：需要共同基类，等于在热路径上加虚调用。
- **自建重复块探测**（剥注释、数字归一、最大重复区段）：发布面 ≥20 行的重复只有 6 组、冗余 ≈176 行；最大一对是合并前 `NextTask.Threading.cs:234` 的 `TaskBridge` 与 `:312` 的 `TaskBridge<T>`（47 行，差异只有 `TrySetResult(AsyncUnit.Default)` vs `TrySetResult(t.Result)`；`f178626` 之后只剩 `TaskBridge<TResult>`）。**因此 §0 的「发布面 −18~−25%」在本轮不可达**，上限就是这 176 行。

### 9.3 仍然阻塞的（需要一台空闲机器）

> **已过时**：2026-12-09 15:35 机器空闲后 `./scripts/bench.sh compare` **PASSED**（§9.13），
> P1–P6 与 S1/S2 也都处理完了（§9.7–§9.11、§9.14）。本节保留为「当时为什么卡住」的记录。

`./scripts/bench.sh compare` 在本会话的每一次尝试都是 `BLOCKED`：墙钟偏差 14–30%，改用进程 CPU 时间后仍偏 20–45%，load1 依次 15.1 / 19.7 / 25.6 / 129.97 → 85.3 → 37.75（8 核 Apple M2）。常驻占用与本次改动无关：`airportd` 87%、`WindowServer` 53%、`猫猫云` 45%、`mDNSResponder` 26%、`ControlCenter` 23%，另有其它会话的 `Server.Host` / `Tests` / 多个 `pi`。**P1–P6 全部未动**，因为 §4.3 要求每片都有前后对照，而对照现在没有判定力。

### 9.4 交付证据（四段）

- **A 自测**：`./scripts/verify.sh il2cpp` 三次（基线一次、候选两次），全部 exit 0 / 2363 PASS / 5×`ALL TESTS PASSED` / 0 FAIL。基线首次跑出现过一次 `FAIL pool return race: no pooled source is pushed twice`（`Tests.Lifecycle.cs:131`），同趟连跑 5 次全 0 → 罕见交错，非本次引入。
- **B 验收**（独立 worktree `verify-4f239a0`，非作者）：5/5 PASS。基线与候选逐行 `diff` PASS 集合，差异只有 sampler 采样数与线程编号等非确定性值。反向检查选「反向搜索」（假设漏了一处序言或删掉了仍需要的分支）。
- **C 审查**（另一个非作者，不看 B 的结论）：结论 `OK with notes`，**无 P0/P1/P2**，3×P3：两处注释已改，一处（基类寄居在 `NextTask.Combine.Array.cs`）仅记录。残余风险：C 未跑测试、只能逐段比对；`SubscribeChild` 是否被内联未实测（只影响指令数，不影响 B/op）。
- **D 报告**：即本节。缺口：B/C 都只有声明级独立性（无宿主 trace）；候选 SHA 之后的两处注释改动未重跑 B，仅由作者复跑同一命令。

### 9.5 下一步（按收益排序，都等空闲机器）

> **已过时**：第 1 条见 §9.13，第 2 条见 §9.7–§9.11 与 §9.14，第 3 条已完成（`f178626` + `7a94178`）。

1. `./scripts/bench.sh compare` 复跑，让 P0 的判据第一次真正给出 PASS/BLOCKED 之外的判决。
2. P1 + P3（§4 表格里收益最大的两项），一片一提交，每片带前后对照。
3. ~~`TaskBridge` / `TaskBridge<T>` 去重~~ —— 已作为第二轮完成（`f178626` + `7a94178`），见 9.6。

### 9.6 第二轮：桥合并的补充证据与缺口

- **结构不变量（为什么零行为变化）**：桥结果类型已在 `NextTask<bool>` 上（`SourceOrNull` / `CompletedResult`），所以只留 `TaskBridge<TResult>` 一个类就够；`AsNextTask(this Task)` 只喂 `TaskBridge<AsyncUnit>`，`AsNextTask<T>(this Task<T>)` 只喂 `TaskBridge<T>`，失配分支只在 `TResult == AsyncUnit` 时可达，而 `AsyncUnit.Default` 就是 `default`（`NextTaskSource.cs:64`），"没读到"与"读到单位值"同值。守卫从约定升级为 `Debug.Assert`（`7a94178`），并由新用例覆盖。
- **B 的残余不确定性**：IL2CPP 段落只在宿主运行时编译验证（`scripts/verify.sh` 自述，非 IL2CPP/HybridCLR 真机）；`t is Task<TResult>` 的 AOT 泛型类型检查未在真机实测；正确性依赖「`Rent` 只被这两个扩展方法调用」。三项都留原样，未用父级自测冒充。
- **C 的核实结论（采纳）**：`Task` 与 `Task<T>` 的 `GetAwaiter().GetResult()` / `IsCanceled` / `Exception` 语义一致，取消路径与基点泛型桥逐字节相同（token 等价）；`pool`/`poolRegistered` 按闭合类型各一份，与原「非泛型一份 + 每个 `T` 一份」1:1 对应，`TaskPool.ClearAll()` 覆盖面不变；`NextNode` 是 `ref TaskBridge<TResult>`，`TResult` 不出现在 `ref`/字段布局位置，无装箱。
- **未采纳的 C 建议**：把回退臂改成抛 `InvalidOperationException`（+2 行）。否决理由：那条路径今天只能由「未来新增的内部错配调用」抵达，抛异常等于给不可达路径写生产分支；`Debug.Assert` 在 release 里不存在，代价为零，且同样会让错配在 Debug/测试里立刻炸。
- **取舍**：B/C 只对 `f178626` 的生产代码作数；`7a94178` 之后只改了注释、断言与测试，作者复跑同一命令（2375 PASS），未再派 B——这是本轮的缺口，如实记在这里。
- **可复跑的探测**：`./scripts/bench.sh compare` 与上面的 verify 命令是唯一入口；本轮没有新增临时脚本。

### 9.7 第三轮：P3（线程本地池缓存）实测证否

机器的负载在 3.7–4.7 之间，`bench.sh vs` 已能给出稳定判决，于是先把 §4 里收益最大的 P3 做完再判。

**做了什么**：`TaskPool<T>` 在共享表前加一个每线程每闭合类型的小自由表（`LocalCapacity = 32`、`BatchSize = 8`），命中是一次字段交换，只有补批/退批才碰 `gate`；`Clear()` 用 `Interlocked.Increment(ref generation)` 让所有线程的槽位一次性失效，`Size` 遍历线程链并按 generation 过滤，因此 `ClearAll()` 的语义不变。全部 18 处 `TryPop`/`TryPush` 调用点未改。

**判决一（跨提交，两次复现一致）**：`./scripts/bench.sh vs 567cbc7` → `REGRESSED`。

| 行 | 基线 | P3 | Δ |
| --- | --- | --- | --- |
| `runner: 50k continuations in one Update` | 37.3 ns | 62.8 ns | **+68%** |
| `pool overflow: 200k continuations over the cap` | 36.2 ns | 53.9 ns | **+49%** |
| `whenany: 10k x void list-of-3` | 54.4 ns | 64.0 ns | +18% |
| `whenall: 10k x void list-of-3` | 56.1 ns | 65.5 ns | +17% |
| `whenall: 10k x typed list-of-3` | 63.1 ns | 72.7 ns | +15% |
| `whenany: 10k x 2-ary typed` | 68.2 ns | 55.1 ns | −19% |
| `whenany: 10k x 2-ary` | 67.7 ns | 55.2 ns | −19% |
| `whenall: 10k x 2-ary` | 67.6 ns | 56.3 ns | −17% |
| `whenany: 10k x 3-ary typed` | 68.9 ns | 58.7 ns | −15% |
| `whenall: 10k x 3-ary` | 71.2 ns | 62.9 ns | −12% |
| `whenall: 10k x typed array-of-3` | 70.5 ns | 63.0 ns | −11% |
| `yield: 100k awaits` | 212.7 ns | 195.6 ns | −8% |

变慢的五条恰好全走 `ContinuationAction`（`PlayerLoopHelper.AddContinuation`）：它的 `MoveNext` 先把 `this` 推回池、再 `call.Invoke()`，于是每条续延都是「推入 → 立刻被自己或下一条取走」的高频短循环。

**判决二（同一二进制内部 A/B，比跨提交更可信）**：给 `TaskPool<T>` 加一个临时环境开关 `NEXTTASK_POOL_LOCAL=0`，让同一次构建既能跑缓存版也能跑原门版，按 `off on on off` 交错各取两趟最小值（对照组 `pump-only: 100k empty frames` 只差 −0.2%，说明这组测量有分辨力）：**25 行里 21 行缓存版更慢**（+7% ~ +68%），只有 `yield` 快 9%。即：跨提交那张表里「typed 组合器 −19%」是跨二进制比较的假象（代码布局/内联决策差异），缓存本身不赚。

**为什么不做第三次尝试**：`gate` 在 M2 上无争用时只有约 2 ns，而缓存版每条操作多一次 TLS 读、一次内联边界和一次 `Shed`/`Refill` 判定——赚不回来。TLS 本身不是瓶颈：`/tmp/tlsbench`（net8 Release）量到泛型 `[ThreadStatic]` 2.8 ns/op、`object[]` 槽位 + 强转 1.9 ns/op，非泛型 `[ThreadStatic]` 反而 26.5 ns/op。

**顺带修掉的一个真实缺陷（保留，`0782136`）**：本轮测试在 `loop abort` 场景报 `nothing stayed tracked (leaked 1)`。诊断结论是**既有测试对 GC 时机的依赖**，不是 P3 的语义回归——把 `TaskPool` 换回 HEAD 算法并只留诊断补丁，同样 FAIL，泄漏条目稳定是 `NextFramePromise`，来自 `Tests.PlayerLoop.cs:574` 的 `var after = NextTask.NextFrame();`：该 promise 只被轮询 `Status`、从未被消费，归还池（进而 `TaskTracker.RemoveTracking`）只能等实例被回收。改成 `RunUntilComplete(after).GetAwaiter().GetResult()` 消费它，连续 3 次 `verify.sh il2cpp` 全绿（2375 PASS / 5×`ALL TESTS PASSED` / 0 FAIL）。

**回退后的对照**：`git checkout` 掉 P3 后 `./scripts/bench.sh vs 567cbc7` → **25 行全部 `same`（|Δ| ≤ 2.0%）**，verify exit 0 / 2375 PASS。P3 的完整实现与测量已记进 [rejected note](../../../docs/mozi/agent-notes/rejected/architecture/2026-12-09-thread-local-pool-cache.md)，将来谁再提「用 TLS 自由表减少池争用」不必重走这两小时。

### 9.8 P1 派发去锁：一把 monitor 取代两把（已交付 `c0e1b76`）

P3 被证否后换到 P1。原计划是「单生产者环形队列 + `Interlocked` 取位」，但先量了一个更小的前提：那把锁到底值多少钱。

**两次否定的尝试**（都不提交，数字留在下面）：

- 把两把 `lock` 换成一把 `SpinLock`：`pump-only` 137.6 → 561.4 ns（**+308%**），`nextframe` +217%、`delayframe` +251%、
  `whenany/whenall 3 pending` 各 +210%。即在本运行时上，无争用 `Monitor.Enter` 比 `SpinLock.Enter` 便宜得多，
  `SpinLock` 只在真的自旋时才划算。
- 结论：P1 的正确定义是「**减少锁的数量**」，不是「换掉锁的类型」。环形队列（零锁）留待有争用证据时再谈。

**实际交付**：`PlayerLoopRunner` 的 `runningAndQueueLock` + `arrayLock` 合成一个 `gate`，把「取走 pending 数组」与
「置 `running`」放进同一个临界区（顺带关掉原实现里"置标志与交换数组之间生产者可插入"的窗口），`Clear()`、`EndRun`
重排队、异常路径全部走同一个 gate，用户代码仍然一行都不在锁内。

`./scripts/bench.sh vs 567cbc7` 跑两次，数字稳定、17 行不变、无任何行变慢、分配零增长：

| 行 | 基线 | 交付 | Δ |
| --- | --- | --- | --- |
| `pump-only: 100k empty frames` | 137.8 ns | 81.1 ns | **−41%** |
| `delayframe(1): 10k awaits` | 368.4 ns | 258.7 ns | −30% |
| `whenall/whenany: 10k x 3 pending (nodes)` | 898 / 905 ns | 658 / 661 ns | −27% |
| `yield: 100k awaits` | 212.8 ns | 163.1 ns | −23% |
| `nextframe: 10k awaits` | 231.8 ns | 187.0 ns | −19% |
| `pool overflow: 200k continuations over the cap` | 36.3 ns | 31.8 ns | −12% |
| `runner: 50k continuations in one Update` | 37.3 ns | 33.1 ns | −11% |

`./scripts/verify.sh`（3×`ALL TESTS PASSED`）、`./scripts/verify.sh il2cpp`（2375 PASS / 5×）、
`./scripts/server-tests.sh full`（57 checks）全绿。每帧固定开销从 137 ns 降到 81 ns，是本轮第一处真正兑现的收益。

**独立验收（B）与并发审查（C）**，候选 SHA `27b0705`，各自在
`/Users/andy/Workspace/github/andycai/nexttask/.worktrees/verify-c0e1b76` 独立 worktree 里跑，互不看结论：

- B：5/5 PASS。`verify.sh` exit 0 / 3×`ALL TESTS PASSED` / 1425 PASS / 0 FAIL；`verify.sh il2cpp`
  5×`ALL TESTS PASSED` / 2375 PASS / 0 FAIL / 182 SKIP（第一次与宿主套件并行跑时两个 `dotnet` 抢同一个 `obj/`
  导致构建失败，串行重跑通过——是 B 自己的执行方式问题，不是改动）；`server-tests.sh full` 53/57 checks 全过；
  `bench vs 567cbc7` 无慢行无分配增长。B 机器 load 15.5，绝对值整体抬高（`pump-only` 183.8 → 101.4），
  但比例与作者跑的一致：−44.8% / `yield` −28.8% / `nextframe` −24.8% / `delayframe` −33.7% /
  `3 pending (nodes)` −31%、`runner` −15.6%、`pool overflow` −17.6%。
  反向检查（判据与交付一致性）：全文 `lock (` / `Monitor.` 共 7 处，全部为 `lock (gate)`，用户回调一律在锁外。
- C：`Merge verdict: OK with notes`，**无 P0/P1/P2**。两条 P3：`RunCore` 交换处要补一条「跨线程 add 现在并入本帧」
  的注释；本次决策要有一份 Agent Note。两条均已处置——注释补在 `PlayerLoopHelper.cs` 交换处，Note 见
  `docs/mozi/agent-notes/implemented/architecture/2026-12-09-player-loop-single-gate.md`。
  C 同时声明了残余风险：没有 git 工具，未执行 `git show c0e1b76`，改前版本取自 `probe-p3` worktree 对照；
  `Clear()` 与进行中的 run 的交互只能按单世界线程契约论证，无法从代码证明；`failedAt` 作为「None」哨兵依赖
  `AddAction` 的 `count + 1` 上界。

### 9.9 P5（异常路径）经测量否决：那一行量的是运行时，不是库

报告 §4 的 P5 写的是「`ExceptionDispatchInfo.Capture` 在 set 时就做，改成重抛时再 Capture」。先测量再动手，
测量在独立 worktree `.worktrees/probe-exc`（HEAD `0a90ea8`）里用一个一次性探针完成（`ExcProbe.cs`，net8 Release，
每格 10k 次、5 次取中位数、跑两轮），两轮数字一致：

| 探针 | 每操作成本 |
| --- | --- |
| `throw new InvalidOperationException(); catch {}`，普通方法 | **21.96 / 21.99 µs** |
| 同上，但复用同一个异常实例 | 22.82 / 23.01 µs |
| `throw+catch` 放在 `async NextTaskVoid` 里 | 22.86 / 23.49 µs |
| `NextTask.FromException(e)` 创建后**不 await** | **0.245 / 0.140 µs** |
| 直接 `await` 一个 faulted promise 并消费异常 | 24.32 / 23.97 µs |
| `catch` 后 `await FromException(e)`（一次循环里抛两次） | **46.16 / 46.39 µs** |
| bench 那一行的本体（`FaultAwaitAsync().Forget()` ×10k） | 23.84 / 23.78 µs |
| 同上 + `HostLoop.Pump(4)` | 23.77 / 24.18 µs |

结论（**实测**）：

1. 这一行 23.8 µs 里约 **22 µs 是平台抛异常本身的成本**（复用同一个异常实例是 22.8~23.0 µs，反而略慢约 4%，
   所以贵的是分发/栈回溯，不是分配）。
2. 库自己的份额是 **23.8 − 22.0 ≈ 1.8 µs（≈8%）**；表里最贴近本行的 `直接 await faulted promise` 是 24.0~24.3 µs，
   相对地板 +2.0~2.4 µs，所以取整说「不到 2.5 µs / 不到 11%」更稳。其中 `NextTask.FromException`（含
   `ExceptionDispatchInfo.Capture` 与分配）只有 0.14~0.25 µs，**其余约 1.6 µs 我没有单独隔离**（**推断**：
   EDI 分发本身 + 状态机与承诺的分配），因此不能把它归给 `Capture`。
3. 「一次循环抛两次」的探针是 46.2~46.4 µs，相对单抛地板 22.0 µs 约 **2.1×**、相对本行 23.8 µs 约 1.94×——
   量级上印证「每一跳同价」，但它还多含一次 `FromException`，所以「正好 2×」「每一跳完全等价」都是**推断**。

因此 **P5 被否决**：把 `Capture` 从 set 时挪到重抛时，能动的最多是这 0.14~0.25 µs（本行的 **1%** 量级，
不是上面的 1.8 µs——那 1.8 µs 的大头是 EDI 分发与分配，挪 `Capture` 动不到），代价是改变调用方看到的栈
（异常会在重抛点捕获帧。这对排查问题的人是负收益），并且要重新论证「多消费者各拿一次 EDI」的语义。
留档：`docs/mozi/agent-notes/rejected/architecture/2026-12-09-lazy-exception-capture.md`；
`Bench.cs` 那一行上方补了「读作 throw 的地板价，不要当库开销追」的注释。

**这一行的正确读法**：它现在的意义是「本机一次 throw 的地板价 ≈ 22 µs」，和 `pump-only` 一样属于标尺行。
真正的库开销要看 `cancel`（23.0 µs；**推断**它与本行同源——每循环也抛一次 `OperationCanceledException`，
但我没有单独测它）、`yield`（163 ns）、
`nextframe`（187 ns）这些没有异常参与的行。

**独立验收（B）对 `a934f41` 的结论与处置**（worktree `.worktrees/verify-a934f41`）：

- PASS `verify.sh`（3×`ALL TESTS PASSED`）、PASS `verify.sh il2cpp`（5×`ALL TESTS PASSED` / 2375 PASS / 0 FAIL）。
- FAIL `bench vs 567cbc7`：首跑 10 行 SLOWER、复跑 15 行，末行 `REGRESSED or incomplete`。判为**环境干扰**：
  该提交只有注释与 `.md`，不可能改变性能；B 自己在同一个二进制里看到 18% 的行间漂移，而那段时间我自己也在跑
  `bench.sh`，两边互相干扰。我在 B 结束后的两次 `bench.sh vs 567cbc7`（load1 3.1）都是
  `no regression across 25 rows`。**教训**：派 B 跑性能判据时，父级不能同时在同一台机器上跑 bench。
- FAIL 反向检查（声明与证据一致性）——**这条是真 finding，四处**：
  1. 我写「库的份额约 1 µs（≈4%）」，而 23.8 − 22.0 = **1.8 µs（≈8%）**；最近邻探针（24.0~24.3 µs）说不到 2.5 µs。
  2. 「剩下的是状态机里第二次 `Capture`/`Throw`」是归因，却写在「结论（**实测**）」标题下，没有任何探针隔离过它。
  3. 「抛两次正好 2×」实际是 2.10×/2.11×（对地板）或 1.94×（对本行），且该探针多含一次 `FromException`。
  4. 「复用异常实例成本相同」实际是 22.8~23.0 对 22.0，**略慢约 4%**——支持「不更快」，不支持「相同」。
  四处已全部改正（提交 `4e31e76`），P5 的否决结论不变：能动的只有 `Capture` 那 0.14~0.25 µs，约本行的 1%。

### 9.10 第四轮：P4 证否、P2 转正（一次合并探针，`c5a43a2` 上跑两次）

一次性探针 `ProbeP4P2.cs` 在临时 worktree `.worktrees/probe-p4p2`（detached `c5a43a2`）里跑，**不入库**。
同一次进程、同一份 harness，两轮取中位数（10k / 1M 次，5 次重复）：

| 探针 | 轮 A | 轮 B |
| --- | --- | --- |
| 裸 `throw/catch` `OperationCanceledException`（地板） | 25363.7 ns | 25157.4 ns |
| `new OperationCanceledException()` 只构造 | 657.1 ns | 122.0 ns |
| `NextTask.FromCanceled(...)` 只创建 | 147.8 ns | 132.3 ns |
| bench `cancel` 那一行本体 | 28864.7 ns | 24056.0 ns |
| **行的库份额**（对地板） | **+3501 ns（12.1%）** | **−1101 ns（−4.6%）** |
| `throw <stored>`（栈重置） | 22663.8 ns | — |
| `ExceptionDispatchInfo.Throw()`（栈保留） | 23828.1 ns | — |

**P4（取消路径）证否。** 两轮的库份额一次 +12%、一次 −5%，跨度比要解释的差异还大——这一行在噪声里就等于
「一次 `throw` 的地板价」，和 `exception` 行同源（`cancel` 每循环也抛一次 `OperationCanceledException`）。
唯一还存在的杠杆是把 `ExceptionDispatchInfo.Throw()` 换成 `throw <stored>`：实测 22.7 对 23.8 µs，**只省 4.7% 的行价
（≈0.3% 的 bench 总分），代价是重置异常栈**——和 P5 被否是同一个交易，同样不接受。
留档：`docs/mozi/agent-notes/rejected/architecture/2026-12-09-cancel-path-throw-floor.md`。

**P2（续体不进池）转正——这是目前唯一被测出还有肉的方向。**

| 探针 | 轮 A | 轮 B |
| --- | --- | --- |
| `ContinuationAction.Create(a).MoveNext()`（rent + return + invoke） | 28.1 ns | 33.5 ns |
| `Cached.Invoke()`（只调委托） | 1.5 ns | 1.6 ns |
| bench `runner` 那一行（50k `AddContinuation` + `Pump(2)`，每项） | 30.6 ns | 32.9 ns |
| **池往返 + 接口分发**（= 第一行 − 第二行） | **26.7 ns** | **32.0 ns** |

即：派发一次续体，**几乎全部**（27~32 ns）花在 `TaskPool` 的 rent/return（两次 CAS）、`IPlayerLoopItem.MoveNext`
的接口分发和两次字段写上，真正调用户委托只要 1.5 ns。这也是 `yield`（163 ns）里约五分之一。

候选设计（**尚未实现，需独立切片**）：把 runner 的条目从 `IPlayerLoopItem` 引用换成一个小结构槽位
（`Action` 或 `IPlayerLoopItem` 二选一），续体直接以 `Action` 存进队列，取消 rent/return 与接口分发。
**必须守住**：仍只有一条队列、一个 gate（P1 的结论），续体与 promise 条目的**帧内顺序不变**——所以不能加
第二条快车道数组，只能在同一个槽位里做判别联合。风险：动的是热核心，必须自己走一遍 A/B/C 并用
`bench vs` 对自己的父提交做同二进制对照。

**诚实边界**：探针里的绝对值比 `Bench.cs` 行的高（同一 `cancel` 行 bench 23.0 ns/次 vs 探针 24~29 ns/次），
地板行也随之抬高——所以这里只用**同一轮内**的比值，跨轮绝对值不作结论（LESSONS 已有这条）。

**下一步**：先做 §5.2 的 S1–S3 去重（不依赖机器空闲、零功能损失），再把 P2 当独立切片做。

### 9.11 第五轮：P2 落地——续体直接进队列槽位（`804120b`）

按 §9.10 的测量动手：`AddContinuation` 不再把续体包进 `ContinuationAction` 再从池里租还，
队列元素改成一个小结构 `LoopSlot`（要么 `IPlayerLoopItem`，要么裸 `Action`）。
**仍是一条队列、一把 gate、同一帧内顺序**——P1 的形状没变；`ContinuationAction` 整个类删掉（−44 行），
`PlayerLoopRunner` 的公开面从 `AddAction` 变成 `AddAction` + `AddContinuation` 两个入口。

净变化 `130 +-`：59 行新增、79 行删除（含删掉的池注册与类）。

**同一父提交的 `bench vs c588517`（min-of-2-runs / 10% 门槛 / 25 行）：**

| 行 | 前 | 后 | 变化 |
| --- | --- | --- | --- |
| `runner`: 50k continuations in one Update | 33.1 ns | **16.8 ns** | **−49.2%** |
| `pool overflow`: 200k continuations over the cap | 32.7 ns / 21.51 B/op | **16.7 ns / 0.00 B/op** | **−49.0%** |
| `yield`: 100k awaits | 166.1 ns | **106.7 ns** | **−35.8%** |
| `nextframe`: 10k awaits | 198.0 ns | **146.6 ns** | **−25.9%** |
| `delayframe(1)`: 10k awaits | 280.1 ns | **227.8 ns** | **−18.7%** |

末行 `bench vs: no regression across 25 rows`。`pool overflow` 的分配从 21.51 B/op 掉到 0，
正好印证「每次续体不再分配一个包装对象」——这条分配证据比时间数字更难被噪声伪造。

**行为面**：一个被丢弃的续体仍然会执行（原来靠 `ContinuationAction.OnLoopDropped` → `MoveNext`），
现在由 `Drop(in LoopSlot)` 直接调用；抛出异常的条目照旧记进 `LoopItemFailureCount`，
名字对续体是 `"continuation"`（原来会是包装类型的全名）。

**诚实缺口（都等着空闲机器一起结）：**
- `whenany` / `whenall` 有 10 行落在 **+5~+10%**，低于 10% 门槛所以记 `same`，但在 load 7.5 的机器上分不清。
  物理上可能的解释是槽位 16 字节、引用 8 字节，append 时拷贝量翻倍；也可能只是漂移。
- 我试过同二进制 A/B（`NEXTTASK_AB_WRAPPER` 开关 + 一个包装类），**这次方法本身是错的**：
  开关里每次续体都要一次环境变量查找，包装分支还要分配一个对象——前提成本比被测量本身还大。
  A/B 结果显示 `runner` 只 −10~−14%，并伴随 ±50% 的行间噪声（同一行两轮 −14.5% 与 +47.5%），
  不能作为结论，只能作为「跨二进制 −49% 不是纯噪声」的弱旁证。开关与包装类已删除（不在任何提交里）。
- 进入 LESSONS：对单次几十纳秒的操作，环境变量开关式的同二进制 A/B 不可用，前提开销会淹没效应。

**A 段自测（`804120b` 的代码，跑在本 worktree）**：`verify.sh` 3× `ALL TESTS PASSED`（含 tracking 定义那趟）、
`verify.sh il2cpp` 3× `ALL TESTS PASSED`、`server-tests.sh full` → `ALL SERVER TESTS PASSED (57 checks)`。
新增断言：「一个抛异常的续体被计一次并命名为 `continuation`，且不阻断 runner」。

**B（独立验收，`.worktrees/verify-9103fd0`）**：4 项判据里 3 项 PASS、1 项**有条件 FAIL**——
`verify.sh` 三次整跑中有一次 `EXIT=1`，失败行是
`FAIL pool return race: no pooled source is pushed twice (double pushes: 1)`。B 的归属论证比我自己的更有用：

- `git diff --stat c588517..9103fd0 -- .../NextTaskSource.cs` 为空 → 失败断言所在的 `TryClaimReturn` / `DoublePushCount`
  两棵树逐字相同（**实测**）；
- 报告 §9.3 早已记录**基线树**首次整跑出现过同一条失败（**实测阅读**）；
- B 自己的采样：head 树 17 过 / 1 败，基线树（`git archive c588517` 解到 /tmp）16 过 / 0 败。

所以这是**先于本次改动就存在的偶发**，但「基线 16/16 全过」并不能在统计上证明它更常见——我不把它写成「已排除」，
只写「代码路径未变 + 基线已见过 + 本轮 17/18」，并进 LESSONS：判回归前先查基线。

**C（冷眼审查）判决 `Merge verdict: OK with notes`，无 P0/P1/P2 级缺陷**，两条：门边界三个接触用户代码的点
(`:228-229`、`181-184`、`280-283`) 全在锁外；正常/abort/`Clear()` 三条路径都没有「跑两次」或「搁死」的
可达交错。C 的 8 条 P3 处置：

| finding | 处置 |
| --- | --- |
| 注释 `PlayerLoopHelper.cs:53` 还写着 "Pooled wrapper" | 删掉 |
| abort 注释说「through OnLoopDropped」，对续体不成立 | 改成 `Drop()`（条目走 OnLoopDropped、续体直接调用） |
| `Clear()` 的 XML 文档没写它会**执行**用户代码 | 补上 |
| `LastLoopItemFailureItem` 文档写「Timing and type name」 | 改成 name + 说明续体是 `"continuation"` |
| `Tests.PlayerLoop.cs:533` 旧的包装理由注释与新断言矛盾 | 删掉 |
| 重命名后的失败路径没有测试 | 已新增（见上） |
| 疑似回归：`AddContinuation(null)` 现在被静默吞掉 | **不是回归**：旧 `ContinuationAction.MoveNext` 也是 `if (call != null)` 静默跳过（`git show c588517:…PlayerLoopHelper.cs` 实测）；不改语义 |
| 槽位 16 字节、队列内存翻倍（200k 排队约 3 MB 而非 1.6 MB） | 补进 Agent Note 的「放弃了什么」 |
| （P2）结论缺 `verify.sh`/IL2CPP 证据 | 已在上方补齐 |

C 声明的残余不确定性：无 shell，未执行 `git show 804120b`，旧形态靠 Agent Note 与报告重建；IL2CPP/AOT 对
16 字节结构在 `Queue<T>`/`Array.Copy`/`in` 参数上的代码生成只能靠 `verify.sh il2cpp` 这道门（本轮已跑过 3 次）；
`Clear()` 与编辑器 drain 在续体抛异常时没有 try/catch（旧形态同样暴露，非本次引入）。

### 9.12 终稿：交付、否决、待办

**一句话**：热路径的两条主线真的兑现在了数字上（派发与续体），八个方向里五个没有落地——三个被自己的测量判死（P3、P4、P5），两个结构上不划算（S1、S2，见 §9.2 的推断），
精简只能做到「去重」，做不到「功能不变砍一半」。空闲机器上的第一次真判决在 §9.13。

#### 交付（基线 `1fdc312` → 代码末提交 `f01352a`，其上还有测试提交 `6df91b8`；`src/` 551 增 / 389 删，净 **+162 行**）

性能数字的基线是 `30d022a` 而不是 `1fdc312`——后者早于 `BENCHROW` 标记，`bench vs` 读不到它的任何一行（§9.13）。

| 切片 | 提交 | 收益 | 证据 |
| --- | --- | --- | --- |
| P0 测量装置 | `30d022a` | 空转标尺行、9 轮采样取最小值、load/CPU 时间列、与任意基线对比 | 本身不优化，但后面每个数字都靠它 |
| S3 组合器序言 | `4f239a0` `d5020ba` | 十处订阅序言合一，首提交净 −61 行，含复审 −57 | verify/il2cpp 2 363 PASS |
| 桥合并 | `f178626` `7a94178` | `TaskBridge` 两态合一，首提交净 −71 行，含复审 −57 | 2 375 PASS；B 5/5；C 无 P0/P1 |
| P1 派发去锁 | `c0e1b76` `4f41231` `0a90ea8` | 一把 gate 取代两把：`pump-only` −41%、`delayframe(1)` −30%、`yield` −24% | bench vs + B 5/5 + C OK |
| P2 续体槽位 | `804120b` `819865a` `9103fd0` | 续体不进池：`runner` −49%、`yield` −36%、`nextframe` −26%，分配 21.51→0 B/op | bench vs + B（1 项有偶发）+ C OK |
| P6 主线程判定 | `f01352a` `6df91b8` | 每线程缓存 `IsMainThread`，`Delay` 路径重复读合一：实测 0.3 ns/次，bench 不可见 | 探针 + 变异检查 + §9.14 |

每片的数字都是对**自己的父提交**跑 `bench vs` 得到的，两次都以 `no regression across 25 rows` 收尾：

| 行 | 基线 `567cbc7` | P1 后（`27b0705` vs） | P2 后（`9103fd0` vs `c588517`） |
| --- | --- | --- | --- |
| `pump-only` | 137.8 ns | 81.1 ns | 82.1 → 86.1（`same`，噪声内） |
| `yield` | 213 ns | 163 ns | 166.1 → 106.7 ns |
| `nextframe` | 232 ns | 187 ns | 198.0 → 146.6 ns |
| `runner`（50k continuations） | 37.3 ns | 33.1 ns | 33.1 → 16.8 ns |

两次 `bench vs` 的 25 行里没有任何一行被判定变慢超过 10% 门槛；唯一的悬案是 §9.11 记的
`whenany`/`whenall` +5~+10% 那 10 行——已按待办 2 降级（安静机器上同一行 +0.2%，§9.13）。别把这张表横着加：每一列的分母与机器状态都不同。

#### 否决（做了、测了、判死，每条都有留档）

| 方向 | 判死的依据 | 留档 |
| --- | --- | --- |
| P3 线程本地池缓存 | 同二进制 A/B 慢 20~40%，跨二进制收益是漂移 | `docs/mozi/agent-notes/rejected/architecture/2026-12-09-thread-local-pool-cache.md` |
| P5 异常惰性捕获 | 那一行 23.8 µs 里 22 µs 是 `throw` 地板价，库份额 1.8 µs，能动 0.14~0.25 µs | `docs/mozi/agent-notes/rejected/architecture/2026-12-09-lazy-exception-capture.md` |
| P4 取消路径 | 两轮探针份额 +12% / −5%，就是 throw 地板价；唯一杠杆重置异常栈 | `docs/mozi/agent-notes/rejected/architecture/2026-12-09-cancel-path-throw-floor.md` |
| P1-lite `SpinLock` | `pump-only` +308% | 报告 §9.8 + LESSONS |
| S1/S2 合并 | 要在热路径加 vtable 槽或改公开 API | 报告 §9.2 |

#### 待办

1. ~~`./scripts/bench.sh compare` 复跑~~ —— **2026-12-09 15:35 已 PASSED**，见 §9.13。
2. ~~`whenany`/`whenall` 的 +5~+10% 悬案~~ —— 已降级：安静机器上同一行从 +7.3% 落到 +0.2%（§9.13），
   幅度小于本机可测范围，不再当待办；要拿回那可能的 3 ns 需把队列改成两条等长数组，不值。
3. ~~P6 主线程判定缓存~~ —— **2026-12-09 已交付**，见 §9.14：实测只有 0.3 ns，bench 确实会调用它
   （测试宿主不带 `NEXTTASK_NETCORE`，走的是 Unity 分支），但 0.3 ns 在 ~140 ns 的行里不可见；
   真正没被计时覆盖的是被删掉的那次重复读（`Bench.cs` 没有 `Delay` 行）。
4. ~~§5.3 的删功能菜单~~ —— **已否决**（2026-12-09）：不删功能。§5.4 的两个目标因此仍然互斥，
   按「不砍 API 就达不到 0 B/op 以外的更多目标」收档。

#### 复跑一切的命令

```bash
./scripts/verify.sh                  # 行为判据（含 tracking 定义那趟）
./scripts/verify.sh il2cpp           # AOT/IL2CPP 判据
./scripts/server-tests.sh full       # 57 checks
./scripts/bench.sh compare           # 同一二进制两趟，判装置本身稳不稳（PASSED / BLOCKED）
./scripts/bench.sh vs 30d022a        # 与本次基线逐行对照（25 行 / 10% 门槛 / 分配不得增长）
# 不要用 vs 1fdc312：那个提交的 Bench.cs 里没有 BENCHROW，装置读不到它任何一行（§9.13）
```

### 9.13 空闲机器上第一次拿到真判决（2026-12-09 15:35，load 3.2）

`./scripts/bench.sh compare` **第一次 PASSED**：25 行同一二进制两趟，每行最小值的偏差 0.1%~7.9%
（`whenall: 10k x 2-ary` 0.7%、`runner` 0.2%、`pool overflow` 0.6%），全部在 10% 门内。
P0 那个装置到这里才第一次给出 BLOCKED 之外的判决。

#### 累积对照：用 `30d022a` 而不是 `1fdc312` 当基线

`./scripts/bench.sh vs 1fdc312` **永远不可能成功**：`1fdc312` 的 `Bench.cs` 里没有 `BENCHROW` 标记
（`git show 1fdc312:…/Bench.cs | grep -c BENCHROW` = 0，`30d022a` 起才有），所以它跑出来的行一行也读不到。
第一次撞上时脚本报了 25 行 `row missing from one of the four runs`，看起来像 25 个独立回归——已给脚本加了
前置检查：任一趟没有 `BENCHROW` 行就直接 `FAIL run N produced no BENCHROW rows (does the ref predate the harness?)`。
**能当基线的只有 `30d022a`**（装置落地、产品代码未动）。

`./scripts/bench.sh vs 30d022a`（第一趟 load 3.2→5.2 在爬升，第二趟 4.7）：

| 行 | `30d022a` | 现在 | 变化 |
| --- | --- | --- | --- |
| `runner`: 50k continuations | 43.5 ns | **18.5 ns** | **−57.5%** |
| `pool overflow`: 200k | 40.1 ns / 21.51 B/op | **17.9 ns / 0.00 B/op** | **−55.4%** |
| `yield`: 100k awaits | 254.4 ns | **119.8 ns** | **−52.9%** |
| `pump-only`: 100k frames | 163.3 ns | **98.4 ns** | **−39.8%** |
| `delayframe(1)`: 10k | 397.7 ns | **245.9 ns** | **−38.2%** |
| `nextframe`: 10k | 258.9 ns | **160.0 ns** | **−38.2%** |
| `whenall`: 10k x 3 pending (nodes) | 960.6 ns | **703.3 ns** | **−26.8%** |
| `whenany`: 10k x 3 pending (nodes) | 965.5 ns | **704.0 ns** | **−27.1%** |

第二趟末行 `bench vs: no regression across 25 rows`。第一趟报了一行 `SLOWER whenall: 10k x 2-ary +10.7%`，
第二趟同一行 +5.0%，而**不可能受本次改动影响的** `sync: FromResult chains` 在第一趟是 +6.8%、第二趟 −0.4%
——第一趟那点整体倾斜是负载爬升（3.2→5.2）带来的，不是改动。这也是本条要留下的教训：
`vs` 的两棵二叉交替只压掉漂移的均值，压不掉单调爬升；同一次运行里 `sync` 就是那个「温度计行」。

**已经把它做成装置而不是提示**：`bench.sh vs` 现在每趟末尾多打一行
`temperature: sync: 10k FromResult chains -0.4% (this row cannot see the diff; treat |x| > 5% as drift)`。
第三趟 `vs 30d022a`（温度 −0.4%）复现了同样的量级：`delayframe(1)` −41.1%、`nextframe` −41.5%、
`whenall: 10k x 3-ary` **+0.2%**、`whenall typed array-of-3` +5.9%，`no regression across 25 rows`。
三轮里 `whenall 3-ary` 从 +7.3% 掉到 +0.2%，所以那 10 行的正号更像是「每轮都在噪声带里偏高」，
而不是稳定的 3 ns 代价——§9.11 的悬案到这里降级为「幅度小于本机可测范围」，不再当待办。

#### `whenany` / `whenall` 那 10 行的悬案：从「+5~+10% 未知」收窄到「+2~+9%，且有解释」

两次对照里这些行始终是正的、幅度随机器变（+2.5%~+9.9%），而 `sync`/`cancel`/`exception` 在安静那一趟
基本归零。它们每轮都会把一个 promise 条目入队，而 **`LoopSlot` 是两个引用（16 B），旧元素是一个引用（8 B）**，
`Append` 与 survivor 回填的拷贝量翻倍——这是 §9.11 里就写下的假设，现在有了正号的方向一致性。
代价估计：`whenall 2-ary` 70 ns 行上约 3 ns。

若要把这 3 ns 拿回来，唯一干净的路子是把队列改回两条等长数组（`IPlayerLoopItem[]` + `Action[]`，同一个
下标，仍是一条队列、一个 gate、同一顺序）。**不做**：收益 ~3 ns/行、复杂度换回一个「两条数组必须同步推进」
的新不变量。留作候选，写在这里而不是待办里。

### 9.14 P6 主线程判定缓存：交付了，且装置**确实**走到了它（2026-12-09 15:56，16:00 更正机制）

**这一节有一次更正。** 第一版写的是「bench 根本走不到 `IsMainThread`，25 行全 same 是同义反复」，
独立验收把它推翻了，我自己复核后确认推翻成立：

```text
dotnet msbuild src/NextTask.NetCoreTests/NextTask.NetCoreTests.csproj -getProperty:DefineConstants
→ TRACE;DEBUG
```

`NEXTTASK_NETCORE` 只定义在 `src/NextTask.NetCore/NextTask.NetCore.csproj:10`——那是**发布用的 .NET 包**。
`scripts/bench.sh:31` 跑的是 `src/NextTask.NetCoreTests`，它用
`<Compile Include="../NextTask/Assets/Plugins/NextTask/Runtime/**/*.cs" />` 直接编 Runtime 源码且**不带**
该宏，所以 bench 二进制走的是**Unity 分支**：`CanReadNow` → `PlayerLoopHelper.IsMainThread`，每次创建等待
读一次。验收角色把一次 `throw` 注入 `IsMainThread` 后 bench 当场崩在
`Bench.cs:543 → NextTask.NextFrame() → NextTask.Delay.cs:141`，这是硬证据。

于是「25 行全 same」**是真实测量，不是同义反复**：0.3 ns 落在 ~140 ns 的行里是 0.2%，比 10% 门槛低两个
数量级。真正没有覆盖的那一半是**被删掉的那次重复读**——`Bench.cs` 里没有任何一行调用 `NextTask.Delay`
（`grep -n 'Delay(' Bench.cs` 无命中），所以 `DelayPromise.Create` 的去重只有行为判据，没有计时判据。

**Unity 构建里真正的读点**（`实测`，grep）：`NextTask.Delay.cs:254`（`NextFramePromise.Create`）、
`:290`/`:292`（`DelayPromise.Create`，同一答案问了两遍——本次已去重，HEAD 只剩 `:292` 一处）、`:332`（`DelayFramePromise.Create`）、
`NextTask.Cancellation.cs:175`（`WithTimeout`）。

**改法**（两步，都很小）：

1. `PlayerLoopHelper.IsMainThread` 把调用线程的 id 缓存在 `[ThreadStatic] static int cachedThreadId`
   （0 不是合法 managed thread id，正好当「本线程还没解析过」的哨兵）。语义不变：线程 id 终身不变，
   而重新初始化改变的是 `mainThreadId`，比较照旧能看到。
2. `DelayPromise.Create` 把 `NextTaskClock.CanReadNow` 提成一个局部变量，重复的那次读消失。

**探针**（`/tmp/probe-p6`，net8.0、`TieredPGO=false`、5×50M 迭代取最优、两轮；验收角色独立复跑得到
0.30/0.30 ns）：

```text
run 1: uncached 2.96 ns   cached 2.65 ns   saved 0.31 ns
run 2: uncached 2.99 ns   cached 2.65 ns   saved 0.34 ns
```

`.NET Core` 上 `Thread.CurrentThread.ManagedThreadId` 被内联，整个优化值 **0.3 ns/次**。Mono 与 IL2CPP
把它变成 internal call，本仓库测不到那部分——所以这个改动的价值主张是「Unity 构建每次创建延迟少一次
icall」（`推断`），而不是「bench 上快了」。bench 上它就是不可见，这是分辨率问题，不是覆盖问题。

**新的行为判据**（`Tests.cs` 第 22 块）：主线程连续两次 `true`（第二次走缓存）、工作线程两次都 `false`、
之后主线程仍 `true`。变异检查（验收角色独立做的，与我一致）——把 `[ThreadStatic]` 去掉、改成共享
`static` 字段，`verify.sh` 立刻 `FAIL  a worker thread is not the main thread`（`Tests.cs:742`），
证明断言有牙。该变异只触发第一条断言；第三条守的是另一个不变量（工作线程的解析不会覆盖主线程的答案），
不由这个变异覆盖。

**结果**：`verify.sh` 3×+4× `ALL TESTS PASSED`（1443 passes）、`verify.sh il2cpp` 3×+1×
`ALL TESTS PASSED`、`server-tests.sh full` 57 checks。收档，不再列为待办。

### 9.15 分支全账：31 个提交，一个不漏（2026-12-09 16:30，终稿验收后补）

`git log --oneline --reverse 1fdc312..HEAD` 的 31 条，按性质分组；报告正文里凡是按 sha 引用过的都能在这里对回原位。

| 类 | 提交 | 一句话 |
| --- | --- | --- |
| 装置 | `30d022a` | 把 bench 修成测量装置：空转行、9 轮取最小值、load/CPU 列 |
| 装置 | `567cbc7` | `bench vs <ref>`：与任意提交逐行对照 |
| 装置 | `c417c20` | ref 早于 `BENCHROW` 时报出来，而不是怪 25 行 |
| 装置 | `162c5c3` | 打印 `temperature:` 行，让整表倾斜可见 |
| S3 | `4f239a0` `d5020ba` | 十处订阅序言合一 + 两处注释 |
| 桥 | `f178626` `7a94178` | `TaskBridge<T>` 合一 + `TaskBridge<AsyncUnit>` 覆盖 |
| P1 | `c0e1b76` `4f41231` `0a90ea8` | 一把 gate 取代两把 + 两处文档 |
| P2 | `804120b` `819865a` | 续体直接进队列槽位 + 注释/失败路径钉死 |
| P6 | `f01352a` `6df91b8` | `IsMainThread` 每线程缓存 + 行为判据 |
| 测试修复 | `0782136` | 中止帧的 promise 改成消费而不是轮询（P3 挖出的既有脆弱点） |
| 文档 | `0ec8f2a` `95e8aea` `2cfbe7f` `27b0705` `a934f41` `4e31e76` `c5a43a2` `c588517` `9103fd0` `3a811b2` `49cb821` `48ef2c2` `7a91d90` `22c9239` `6ce7b6f` | 逐轮的交付/否决记录、三条 rejected note、报告终稿与两次更正、LESSONS |

### 9.16 仍然开着的（写给下一个会话，不是待办）

这些都不属于本次任务范围，但都是「读到这里的人可能会以为已经解决」的东西：

1. **`NextTask.Delay` 没有 bench 行**：`DelayPromise.Create` 里那次重复读的去重只有行为判据，没有计时判据。
2. **`whenany`/`whenall` 的槽位拷贝成本没被隔离**：`LoopSlot` 从 8 B 变 16 B，安静机器上同一行 +0.2%，即
   在本机分辨率之下；要量化得把队列改成两条等长数组，判为不值（§9.13 结尾）。
3. **`[ThreadStatic]` 缓存在 Mono/IL2CPP 上的收益是推断**：本仓库只能测 .NET Core 的 0.3 ns 与 IL2CPP 的
   行为正确性，测不到那台运行时的 internal call 代价（§9.14）。
4. **`Tests.Lifecycle.cs:131` 的 `pool return race` 偶发没有根因**：基线 `1fdc312` 也撞到过（§9.3/§9.9），
   本轮的处置是「证据 = 失败代码逐字相同 + 基线已见过」，不是「修好了」。
5. **§5.4 的互斥仍在**：要更小就得删公开能力，已被否决；因此「发布面 −18~−25%」永久留在此轮之外。
