# 候选 4 审计：消费校验与回收尾段

状态：已执行（审计结论：净 0，不做）
基线：`77c1d88`
执行者：agent（2026-12-12）

## 范围

计划候选 4 声称「消费校验（`GetResult` 的 pending 判定）与回收尾段」可在 8 处共享。8 处逐点读完后按「守卫形状 + 回收协议」分类。

| # | 位置 | 类型 | 守卫 | 尾段 |
| --- | --- | --- | --- | --- |
| 1 | `Runtime/NextTask.cs:119` | `AsyncUnitSource`（代理） | `target.GetStatus(innerToken) == Pending` | `Release()`（代理租约，非池） |
| 2 | `Runtime/CompilerServices/AsyncNextTaskMethodBuilder.cs:224` | `AsyncNextTask<TStateMachine>` | `core.GetStatus(token)` | `Return(token)`；`ENABLE_IL2CPP` 下 `DeferredReturn.Schedule` |
| 3 | 同文件 `:327` | `AsyncNextTask<TStateMachine, T>` | 同上 | 同上 |
| 4 | `Runtime/NextTask.CompletionSource.cs:292` | `NextTaskCompletionSource<T>`（非池化，带终结器） | `ReadStatus() == Pending` | `MarkHandled()` + `ThrowIfFailed`（无回收） |
| 5 | `Runtime/NextTask.Combine.Array.cs:255` | `CombinePromiseBase<TSelf, TResult>` | `core.GetStatus(token)` | `Return(token)`（`returnRequested` + `activeCallbacks` 握手） |
| 6 | `Runtime/NextTaskSource.cs:515` | `NextTaskCompletionSourceCore<TResult>` | `completedCount == 0` | 无（核心方法，被 1–5 复用） |
| 7 | 同文件 `:703` | `LoopPromise<TSelf, TResult>` | 私有 `ThrowIfNotCompleted` | `TryReturn(token)`：`TryClaimReturn` 原子认领 + 延迟归还 |
| 8 | 同文件 `:846` | `AutoResetNextTaskCompletionSource<T>` | 内联同形守卫 | `TryReturn`：claim 后 `pooled` 旗标 + 双推诊断 |

## 结论

- **守卫可共享面**：2、3、5、8 是逐字同形的 4 行块（7 已抽成私有方法，1/4 语义不同——代理内层与「只标记已处理」）。抽 `NextTaskCompletionSourceCore<T>.ThrowIfNotCompleted(token)`（含注释 + 特性约 6 行）可把 4 处 × 4 行压成 4 × 1 行：**−16 + 6 ≈ 净 −10 行**。
- **回收尾段不可共享**：三套协议互斥——claim-token（7）、`returnRequested`/`activeCallbacks` 握手（5）、`pooled` 旗标 + 双推诊断（8）；1 是代理租约，4 根本不回收。强行统一要么引入分支参数（每帧热路径多一次判定），要么改变诊断语义。
- 与候选 3 同一判据：净收益 −10 行低于 −20 门槛，且唯一可抽的是一个热路径守卫，收益是行数而非行为。**记 `+0 / −0`，不做。**

## 证据

- 上表逐处读取（`Runtime/*.cs`），行号是 `throw` 所在行，按当前 `77c1d88`。
- 反向检查：`grep -rn "Not yet completed, NextTask only allows await." Runtime/` 命中 8 处，与上表一一对应（6 处独立守卫 + 1 处核心 + 1 处私有方法），没有遗漏的第 9 处。
- 未改代码，因此无门禁重跑；此审计不改任何行为。

## 剩余不确定性

- 若把「守卫下沉进 `NextTaskCompletionSourceCore<T>.GetResult`」而不是新增方法，行数账会不同（−4 × 4，但会给所有核心消费方多一次分支，且 4 号源的 `MarkHandled` 顺序会变），需要另一轮设计与热路径基准才谈得上收益——本轮不评估。
