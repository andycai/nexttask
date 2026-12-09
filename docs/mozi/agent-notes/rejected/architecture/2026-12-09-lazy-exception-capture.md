# Agent Note: 异常不在重抛时才捕获（P5 否决）

Status: rejected

## 提案

`ExceptionHolder` 现在在设置结果时就 `ExceptionDispatchInfo.Capture(exception)`（两处：
`NextTask.CompletionSource.cs` 的 `SetException`、`NextTaskSource.cs` 的 `TrySetException` 非取消分支）。
提案把它改成 holder 只存 `Exception`，在 `GetResult` 重抛的那一刻再 `Capture`，理由是「faulted 路径每帧都在跑，
`Capture` 却只在有人消费时才有意义」。

## 实测

在 `.worktrees/probe-exc`（HEAD `0a90ea8`）用一次性探针（net8 Release，每格 10k 次、5 次取中位数、跑两轮）
拆开 `exception: 10k faulted awaits` 那一行的 23.8 µs：

| 探针 | 每操作 |
| --- | --- |
| `throw new InvalidOperationException(); catch {}`，普通方法 | 21.96 / 21.99 µs |
| 同上，复用同一个异常实例 | 22.82 / 23.01 µs |
| `throw+catch` 在 `async NextTaskVoid` 里 | 22.86 / 23.49 µs |
| `NextTask.FromException(e)` 不 await | 0.245 / 0.140 µs |
| `await` faulted promise 并消费 | 24.32 / 23.97 µs |
| `catch` 后 `await FromException(e)`（抛两次） | 46.16 / 46.39 µs |
| bench 行本体 | 23.84 / 23.78 µs |

- 这一行约 **22 µs 是平台抛异常的成本**（复用实例并不更快 → 贵在分发/栈回溯，不在分配）。
- 库的份额约 **1 µs（≈4%）**，其中 `FromException` + `Capture` 只占 0.14~0.25 µs。
- 「抛两次」的探针正好 2×，说明每一跳同价，没有一次性开销可摊薄。

## 否决理由

1. 收益上限是 1 µs 的一小部分，远小于 bench 的 10% 阈值，改完连「变快」都测不出来。
2. 代价是**语义**：延后 `Capture` 会让调用方看到偏重抛点的栈，而不是首次抛出点——对排查异常的人是负收益。
3. 多消费者各取一次 EDI 的现有语义要重新论证（`ExceptionHolder.calledGet` 与 finalizer 里的
   `PublishUnobservedTaskException` 都建立在「set 时已经捕获」之上）。

## 什么条件下重新考虑

- 若 `exception` 行的**平台地板价**降到 1 µs 量级（换运行时、或异常分发被优化），库的 1 µs 份额才有意义。
- 若将来出现「大量 faulted 但无人消费」的真实场景，且测量证明 `Capture` 在那是主导项——那时应该测的是
  不 await 的路径（本探针已给到 0.14~0.25 µs，说明它本来就不贵）。

## 关联

- 该行的注释现在写在 `src/NextTask.NetCoreTests/Bench.cs`（`exception: 10k faulted awaits` 上方），
  说明它是标尺行而非库开销。
- 与 [线程本地池缓存被否决](2026-12-09-thread-local-pool-cache.md) 同类：先测，再决定要不要改；
  两次都测出了「比想象小一个量级」的收益上限。
