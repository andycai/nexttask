# Agent Note: player loop 的队列状态由一把 monitor 保护，不是两把

Status: implemented

## 问题

`PlayerLoopRunner` 的队列状态（`pendingItems`/`pendingCount`/`waitQueue`/`running`）由两把锁分守：
`runningAndQueueLock` 守「队列 + running 标志」，`arrayLock` 守「pending 数组本身的交换」。
一次 `AddAction` 要先后拿两把，一次 `RunCore` 的序言要拿两次、收尾要再拿一次。

代价是可测的：`pump-only: 100k empty frames` 每帧固定 **137.8 ns**，其中没有任何用户代码，
全部是 monitor 进入/退出与字段读写的固定成本。这在一帧里只有一次时无所谓，在 `yield`
（`yield: 100k awaits` = 212.8 ns/op）、`nextframe`、`delayframe(1)`、`whenany/whenall` 这类
「每帧要过 runner 很多次」的路径上是主导项。

## 决策

两把锁合并成**一个** `readonly object gate`，并把「置 `running = true`」与「交换 `pendingItems`/`runItems`」
放进**同一个**临界区。

- 临界区仍然只包字段操作：`AddAction`、`Clear`、`RunCore` 的序言、正常收尾的重排队、异常路径的重排队/丢弃，
  共 6 处；`MoveNext`、`OnLoopDropped` 等用户代码一律在锁外执行（拿锁 → 取字段/换数组 → 放锁 → 再跑用户代码）。
- 代价：`pump-only` 137.8 → **81.1 ns（−41%）**，`delayframe(1)` −30%、`whenany/whenall 3 pending` −27%、
  `yield` −23%、`nextframe` −19%、`runner` −11%、`pool overflow` −12%；17 行不变，无一行变慢，分配零增长
  （`./scripts/bench.sh vs 567cbc7`，两次跑数字一致）。
- 顺带关掉一个窗口：旧实现里「置 running」与「交换数组」之间，生产者可以插进 `pendingItems`，
  于是同一帧的语义依赖两把锁的获取次序。现在这个窗口不存在。

## 曾考虑的替代方案

- **换成 `SpinLock`（锁数量不变，只换类型）**：实测是灾难。`pump-only` 137.6 → **561.4 ns（+308%）**，
  `nextframe` +217%、`delayframe` +251%、`whenany/whenall 3 pending` 各 +210%。
  本运行时的 thin lock 在无争用时远比 `SpinLock.Enter` 便宜，`SpinLock` 只在真的自旋时才划算。
  这条已写进 `docs/mozi/local/LESSONS.md`：短临界区先减**数量**，再谈换**类型**。
- **单生产者环形队列 + `Interlocked` 取位（零锁）**：留待有真实争用证据时再谈。当前所有测量都是单世界线程，
  无争用，收益来源只剩「少一次 monitor」，而这已经被合并锁吃掉了大部分；再为零争用引入一套无锁结构，
  换来的是可见性推理成本，不划算。
- **把 `pendingItems` 换成 `ConcurrentQueue`**：每次 `AddAction` 一次入队分配 + 一次跨线程同步原语，
  比 monitor 贵，且在单线程下纯亏。

## 后果

- **跨线程追加的时序有可见变化**：旧实现里，在「running 已置但数组未交换」这个窗口到达的生产者会被塞进
  `waitQueue`，因而**晚一帧**才跑；该窗口现在不存在，这种 add 会并入**本帧**。同线程行为不变
  （`Run()` 之前的 add 本帧跑，`MoveNext` 内的 add 下一帧跑），runner 也没有对「单次 add 落在哪一帧」作过承诺。
  代码里在交换处写了这条注释。
- `PendingCount` / `GetStatistics` 也在 gate 内读，读到的是一致快照；`GetStatistics` 仍会拿 gate 一次，
  但它不在热路径上（每帧一次的统计聚合），没有为它做无锁投影。
- `Append` 的 `Array.Resize` 仍在锁内：只发生在溢出扩容时，且 resize 本身不执行用户代码。
- 这把锁是**进程级世界线程**的锁，与 `mainThreadId` 静态化同源：一个进程一个世界线程的约束没有变
  （见 [服务端形态是编译期接缝](2026-11-01-manual-build-server-seams.md)）。
- 证据链：`./scripts/verify.sh`（3× `ALL TESTS PASSED`）、`./scripts/verify.sh il2cpp`
  （2375 PASS / 5× `ALL TESTS PASSED` / 0 FAIL）、`./scripts/server-tests.sh full`（57 checks）、
  `./scripts/bench.sh vs 567cbc7`（25 行无回归）。独立验收（B）与并发审查（C）在候选 SHA 上复核通过，
  C 唯一的 P3 就是上面那条注释，已补。
