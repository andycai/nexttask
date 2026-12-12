# 组合器候选 3 审计与池注册样板合并

状态：已执行（候选 3 审计结论：无可共享的剩余部分；替代切片已落地）
基线：`7b2d147`
执行者：agent（2026-12-12）

## 候选 3 审计（先测后排）

候选 3 要求「组合器的结果写入和数组遍历中可证明相同的部分」。审计结果是不存在这样的部分：

- 订阅前导、已完成子代的快速路径、代际/租约守卫、失败传播、回收都已在 `CombinePromiseBase<TSelf, TResult>`
  （`Runtime/NextTask.Combine.Array.cs`）里共享；`Create` 只剩「Rent + 按类型订阅」。
- 剩下的差异是类型层面的：typed 与 void 数组的元素类型不同（`IList<NextTask<T>>` vs `IList<NextTask>`），
  2/3/4 元需要把值写进不同形状的元组。统一它们只能靠 `object` 装箱或每子代一个委托——正是这张基类
  存在的理由（文件头注释记录了 304→40 B/op、480→0 的测量）。
- 结论：净收益 0，不做；账本记 `+0 / −0`。强行合并会以分配回归换取行数。

## 用测量选替代切片

对 `Runtime/**/*.cs` 做 6 行窗口的文本克隆扫描（归一化空白、跳过 <120 字符窗口），重复度最高的窗口是
池注册前导：`static int poolRegistered` + CAS + `TaskPool.RegisterPool(() => pool.Size, () => pool.Clear())`。
13 处池化注册前导各自复制一份（15 个池化类型中另 2 个走静态构造）：`NextTaskSource` 2 处、`NextTask.Threading` 2 处、`NextTask`/`Combine`/`Combine.Array`/
`Cancellation` 1 处、`UnityAwaiters` 2 处、`CompilerServices/AsyncNextTaskMethodBuilder` 3 处（三个泛型 runner）。

## 实现

`Runtime/NextTaskSource.cs` 新增 `PoolRegistration.EnsureOnce(ref int registered, Func<int> size, Func<int> clear)`；
13 处改为一行调用。访问器仍闭包各自的静态字段——把 `TaskPool<T>` 按值传进去会让 `Clear()`/`Size`
作用在副本上，`ClearAll()` 会静默清不到任何东西（这正是测试断言要覆盖的路径）。

## 证据

- 基线 `7b2d147` 与本切片同一命令：`./scripts/verify.sh` ALL TESTS PASSED（含 `TaskPool` 零上限、
  并发归还、`ClearAll` 丢弃保留实例三条断言，直接覆盖注册路径）——**实测**。
- `./scripts/server-tests.sh` 全 PASS；`./scripts/verify.sh il2cpp` PASS；`./scripts/bench.sh`
  `verified=True`、零分配预算未破——**实测**。
- Unity EditMode 13/13、PlayMode 32/32（`./scripts/unity-tests.sh`，exit 0）——**实测**；
  `./scripts/il2cpp-smoke.sh` 12 checks PASS，exit 0。
- 结构 diff（`git diff --stat 7b2d147..9dc3772 -- src/`）：8 文件 +37 / −60（净 −23 行）；`PoolRegistration.EnsureOnce` 13 处调用点、
  `Interlocked.CompareExchange(ref poolRegistered` 残留 0 处——**实测**（`grep -rn` 覆盖 `Runtime/` 全目录，
  含 `CompilerServices/`）。
- 反向检查由独立验收发现并促成补齐：首提交只覆盖 `Runtime/*.cs` 顶层 10 处，`CompilerServices/`
  三个泛型 runner 仍各留一份同样的 CAS 样板；补提交把它清零。
