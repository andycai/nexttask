# Agent Note: Task→NextTask 桥只留一个泛型实现

Status: implemented — 已交付，`Task` 与 `Task<T>` 共用 `TaskBridge<TResult>`

## 问题

`NextTask.Threading.cs` 里 `TaskBridge`（非泛型，`Task` + `AutoResetNextTaskCompletionSource<AsyncUnit>`）与
`TaskBridge<T>` 逐字重复 47 行：两个 `static` 池字段、`nextNode`/`NextNode`、构造里缓存的 `run`/`complete`
两个 `Action`、`Rent`、`Subscribe`、`Run`、`Complete` 全部相同，唯一差异是成功路径读什么：
`s.TrySetResult(AsyncUnit.Default)` 对 `s.TrySetResult(t.Result)`。

## 决策

一个内部泛型类 `TaskBridge<TResult>`，字段类型降到 `Task`（结果类型已在源上），成功路径：

```csharp
else if (t is Task<TResult> typed) s.TrySetResult(typed.Result);
else
{
    Debug.Assert(typeof(TResult) == typeof(AsyncUnit));
    s.TrySetResult(default);
}
```

空桥就是 `TaskBridge<AsyncUnit>`。净减 71 行（16 增 / 87 删），两个类原本都是 `internal`，公开面零移动。

不可达性是结构性的，不是约定的：`AsNextTask(this Task)` 只把 `Task` 交给 `TaskBridge<AsyncUnit>` 并配
`AutoResetNextTaskCompletionSource<AsyncUnit>`；泛型重载 `AsNextTask<T>(this Task<T>)` 只把 `Task<T>` 交给
`TaskBridge<T>`。失配分支只在 `TResult == AsyncUnit` 时可达，而 `AsyncUnit.Default` 就是 `default`
（`NextTaskSource.cs:62-65`），因此"没读到"与"读到单位值"同值。

## 曾考虑的替代方案

- **保留两个类，只在注释里说明它们必须同步**：否决。本来就是靠人肉同步才长成 47 行重复的，下一步新增一个
  `ValueTask` 桥就会变成三份。
- **`TaskBridge<TTask, TResult> where TTask : Task` 加一个缓存的 `Func<TTask, TResult>` 读值委托**：否决。
  每次完成多一次委托间接调用，且要在 `Rent` 时区分两种实例化才能选对读法——把"哪个形状"重新变成运行时状态。
- **抽象基类 + 两个 sealed 子类重写 `Read(TTask)`**：否决。代码确实能共享，但类型数回到两个，池、`ITaskPoolNode`
  与注册全要各写一遍，等于换个地方重复。
- **让完成路径直接读 `t.Result` 而不做类型判定**：不可编译（非泛型 `Task` 没有 `Result`）。
- **回退臂抛 `InvalidOperationException`**（复审建议）：否决。那条路径今天只能由「未来新增的内部错配调用」抵达，
  给它写生产分支等于把不可达路径当正常路径；`Debug.Assert` 在 release 构建里不存在，代价为零，错配同样会在
  Debug/测试里立刻炸出来。

## 后果

- 完成路径多一次类型判定（`isinst`），代价远小于一次 `Task` 续体；没有新增分配，`run`/`complete` 仍在构造函数里缓存。
- 独立验收 B 对 `f178626` 判 5/5 PASS；审查 C 判无 P0/P1，两条 P2 已落地（回退臂换成断言式两臂、补上此前零覆盖的
  「无结果桥」用例，`7a94178`）。B 留下的不确定性照原样记录：IL2CPP 段落只在宿主编译验证、AOT 下的泛型类型检查
  未在真机实测。
- 池的粒度不变：每个 `TResult` 一个 `static TaskPool<TaskBridge<TResult>>`，`TaskPool.ClearAll()` 照旧覆盖。
  注意 `T == AsyncUnit` 时泛型与非泛型两条重载会落到**同一个**闭合类型（同一池），这正是想要的。
- 执行者：`./scripts/verify.sh il2cpp`（exit 0 / 2363 PASS / 5×`ALL TESTS PASSED` / 0 FAIL，与 `1fdc312` 基线同值）；
  宿主侧 `AsNextTask` 相关用例覆盖取消、故障、主线程续体与无 player loop 的失败路径。
- 与[组合器订阅序言只留一份](2026-12-08-combiner-subscription-prologue.md)是同一轮精简的两片：那片拿走 61 行，
  这片拿走 71 行，都是先测出重复、再逐片验证等价性。
