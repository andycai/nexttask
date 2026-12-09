# 续体直接进队列槽位，不再包一层池化包装

- 状态：implemented
- 日期：2026-12-09
- 相关：[2026-12-09-player-loop-single-gate.md](./2026-12-09-player-loop-single-gate.md)

## 问题

`PlayerLoopHelper.AddContinuation` 把每次 `await` 的续体包装进池化的 `ContinuationAction`，
再从 `TaskPool` 租一个、跑完还一个。探针（一次性，两轮）显示这个包装的往返成本是
**27~32 ns / 次**，而真正调用委托只要 **1.5 ns**——也就是说 `runner` 那一行（每次派发）
几乎全是包装成本，`yield`（163 ns）里约五分之一也是。

## 决策

队列元素从 `IPlayerLoopItem` 引用换成 `LoopSlot` 结构（二选一：一个 `IPlayerLoopItem`，或一个裸 `Action`）。
续体以 `Action` 直接入槽，跳过池往返和接口分发；promise 类条目照旧以接口对象入槽。

守住的三条：
1. **仍是一条队列、一把 gate**（这是 [P1 的结论](./2026-12-09-player-loop-single-gate.md)），
   没有为续体开第二条快车道——那会让续体与 promise 条目的帧内顺序分家。
2. 被丢弃的续体仍然执行：`Drop(in LoopSlot)` 直接调用 `Action`，对应原来
   `ContinuationAction.OnLoopDropped` → `MoveNext` 的语义。
3. 抛出异常的条目仍计入 `LoopItemFailureCount`；续体的名字是 `"continuation"`。

## 放弃了什么

- `ContinuationAction` 类及其池注册（`TaskPool.RegisterPool`）整个删除。少一个池、少一类条目。
- 失败诊断失去「包装类型全名」这一层，续体统一显示为 `"continuation"`。收益是没人再为一行日志维护一个池。
- **队列内存翻倍**：`LoopSlot` 是两个引用（64 位下 16 B），旧元素是一个引用；`pool overflow` 那种
  20 万条排队的场景下队列存储从约 1.6 MB 变成约 3 MB。换来的是一次 `TaskPool` 往返的消失。

## 后果

`verify.sh` 3×、`verify.sh il2cpp` 3×、`server-tests.sh full`（57 checks）全绿；新增断言钉住「抛异常的续体
计一次失败、命名为 `continuation`、不阻断 runner」。

`bench vs` 父提交：`runner` −49.2%（33.1→16.8 ns）、`pool overflow` −49.0% 且分配 21.51→0.00 B/op、
`yield` −35.8%、`nextframe` −25.9%、`delayframe(1)` −18.7%，25 行无回归。
`whenany`/`whenall` 有 10 行落在 +5~+10%（低于 10% 门槛），在负载机器上未定——见报告 §9.11 的缺口。
