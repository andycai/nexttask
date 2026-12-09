# 取消路径不做「不抛异常」的优化

- 状态：rejected
- 日期：2026-12-09
- 相关：[2026-12-09-lazy-exception-capture.md](./2026-12-09-lazy-exception-capture.md)、[2026-12-09-player-loop-single-gate.md](../implemented/architecture/2026-12-09-player-loop-single-gate.md)

## 提出的方案

`cancel` 微基准行（23~29 µs/op）在性能清单（报告 §4 的 P4）里被列为「取消改注册」候选：
挂起的 promise 不再每 tick 轮询 token，改成 `CancellationToken.Register` 置脏位。
理由是怀疑「每 tick 查 token」是真实成本。

## 为什么不做

探针（一次性，`.worktrees/probe-p4p2`，两轮）显示这一行的成本**不在库里**：

| 探针 | 轮 A | 轮 B |
| --- | --- | --- |
| 裸 `throw/catch` `OperationCanceledException` | 25363.7 ns | 25157.4 ns |
| `cancel` 行本体 | 28864.7 ns | 24056.0 ns |
| 行相对地板的份额 | +12.1% | −4.6% |

两轮符号相反、跨度大于被解释量，说明这一行在噪声里就等于「一次 `throw` 的地板价」。
库里能动的部分（`FromCanceled` + 一次 `ExceptionDispatchInfo.Throw`）在 24 µs 里不到 1 µs，
而取消**必须**以 `OperationCanceledException` 交付——不抛就等于改 API 契约。

唯一余下的杠杆是把 `ExceptionDispatchInfo.Throw()` 换成 `throw <stored>`：实测 22.7 对 23.8 µs，
只值 4.7% 的行价、约 0.3% 的 bench 总分，代价是**重置异常栈**——排查取消来源的人会失去抛出点。
这和 [P5 的否决](../rejected/architecture/2026-12-09-lazy-exception-capture.md) 是同一笔交易，同样不接受。

## 留下什么

- 「取消改注册」这个改动本身是**对的**（每 tick 轮询 token 在大规模挂起时确实是浪费），但它改善的是
  CPU 占用而不是这一行的延迟，且当前没有任何测量显示轮询是热点。要重开需先给出「8000 个挂起 promise 时
  每帧轮询占用多少」的实测数字。
- `cancel` 行从此读作标尺行（一次 throw + 一次 `EDI.Throw` 的合价），与 `exception` 行同类。
