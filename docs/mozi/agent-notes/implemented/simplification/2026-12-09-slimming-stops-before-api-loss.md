# 瘦身停在公开 API 之前

## 决定

本仓库的体积瘦身只在**零公开 API 损失**的范围内继续。以删除公开能力（协程桥、Unity 对象 awaiter、
多消费者 `NextTaskCompletionSource`、`TaskTracker` 诊断、服务端构建、2/3/4 元组合器）换取行数的方向
到此为止，`docs` 里的候选菜单保留为记录，不转为待办。

同时记下一个容易被读错的构建事实：`NEXTTASK_NETCORE` 只定义在发布用的
`src/NextTask.NetCore/NextTask.NetCore.csproj:10`，`src/NextTask.NetCoreTests`（bench 与单测的宿主）直接
编译 Runtime 源码且不带该宏，所以 bench 走的是 **Unity 分支**，`NextTaskClock.CanReadNow` 真的会被调用。
`bench.sh` 上看到的那 0.3 ns「不可见」是分辨率问题，不是覆盖问题；未被计时覆盖的只有 `NextTask.Delay`
这条根本没有 bench 行的路径。

## 为什么

用户 2026-12-09 对本仓库报告的 §5.3 菜单给出的裁决是「不做，不能删功能」。菜单本身合计约 2 170 行 runtime
加 2 257 行测试（约 27.5%），代价是公开 API 少一半、README 与 CHANGELOG 明写的能力消失——这不是本次改造
的授权范围。授权的是「简化和加速」，两者在公开面不变时并不冲突，一旦冲突以不删功能为准。

把上面那条构建事实写下来，是为了下次有人看到「这一片 bench 没动静」时不必重新推断一遍：要判断某个
`#if` 分支值不值得测，先问 `DefineConstants` 属于哪个 csproj，而不是先看宏名。第一版记录把这条弄反了，
是独立验收角色用一次注入崩溃纠正的（报告 §9.14 保留了更正过程）。

## 放弃了什么

- 再瘦 27.5% 的可能（见报告 §5.3 的逐项菜单）。
- §5.4「更小且更快」的双目标因此长期互斥：达到更小需要删公开能力，而被否决了。
- 对 `IsMainThread` 的性能结论：`[ThreadStatic]` 缓存与 `DelayPromise.Create` 里那次重复读的删除已交付，
  但它在 .NET Core 上实测只值 0.3 ns/次，Unity 侧的 internal call 代价本仓库测不到——所以它的价值主张是
  「Unity 构建每次创建延迟少一次 icall」，属推断，不是实测的前后对照。

## 相关

- 报告：`.mozi/reports/2026-12-08-perf-and-slim.md` §5.3（否决记录）、§5.4、§9.14（P6 实测与覆盖盲区）。
- 实现：`src/NextTask/Assets/Plugins/NextTask/Runtime/PlayerLoopHelper.cs`（`IsMainThread` 的
  `[ThreadStatic] cachedThreadId`）、`NextTask.Delay.cs`（`DelayPromise.Create` 里的单次 `canReadNow`）。
- 判据：`src/NextTask.NetCoreTests/Tests.cs` 第 22 块（主线程两次 true、工作线程两次 false、之后主线程仍 true）。
