# Agent Note: 返回认领与版本号合成一个字

Status: implemented

## 问题

`NextTaskCompletionSourceCore<TResult>.TryClaimReturn` 要同时回答两件事：调用者的 token 还是不是当前版本、
是否已经有人认领了这次归还。两件事原来存在两个字段里（`version` + `returnClaim`），先读版本再 CAS 认领：

```text
if (token != version) return false;
return Interlocked.CompareExchange(ref returnClaim, 1, 0) == 0;
```

两次读之间，赢家可以完成 `Reset()`（版本 +1，归还位清 0）。输家带着旧 token 通过 CAS——它看到的是被清 0 的
归还位，于是也 `Reset()` 并再 `pool.TryPush` 一次：池里同一个实例出现两份，之后两个租户互相覆盖状态。

复现：`Tests.Lifecycle` 的 pool-return race（`NEXTTASK_TESTING` 构建，600 轮双线程消费）在修复前约 1/8 次
报 `double pushes: 1`；独立验收在同一基线上 2/10 次判红。

## 决策

把版本号放在高位、归还位放在 bit 0，合成一个 `int claimAndVersion`：

- `TryClaimReturn`：读一次字 → 比较 `observed >> 1 == token` 且 bit0 为 0 → CAS 成 `observed | 1`。
  「token 仍有效」与「认领成功」是同一个比较交换，中途没有可被 `Reset()` 插进来的窗口。
- `Reset`：一次 `Volatile.Write` 写入 `(Version + 1) << 1`，版本前进与归还位清零同时生效，旧 token
  永远赢不了新字上的 CAS。
- `ReleaseReturnClaim`：CAS 清 bit0，不动版本。

代价：版本从 32 位降到 31 位（`Version => claimAndVersion >> 1`），`Tests.TokenWidth` 改成断言
「一个 int 字段 + 没有 `returnClaim` 字段」而不是「存在 version 字段」。

## 否决的备选

**认领后再校验一次版本，不匹配就释放**（`claim → if (token != version) { release; return false; }`）：
保住 32 位版本，改动更小。否决理由——它把一次判定拆成「认领」和「校验」两步，中间仍有一个必须证明安全的
状态（已认领但待校验），多一条释放路径要与后续 `Reset()` 竞争；而这个竞争的正确性只能靠推理，不能靠编译期
消除。合成一个字让这种状态根本不存在。

## 后果

- 池的租借断言（同一对象不得被租给两个租户）从约 1/8 的偶发红变成 10/10 绿；`double pushes` 计数在
  `NEXTTASK_TESTING` 下有断言，普通构建里仍然是零。
- `Tests.TokenWidth` 与 `Tests.Lifecycle` 的注释都指向这个布局；改回两个字段会让前者立刻变红。
