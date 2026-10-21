# 兼容性与验证矩阵

本文件记录 NextTask 在各平台上的**实际验证状态**。原则：未验证的平台不写成已支持；条件编译通过不算真机验证。

## 平台支持矩阵

| 平台 | 编译 | 运行 | 验证方式 | 状态 |
| --- | --- | --- | --- | --- |
| .NET 8（宿主） | ✅ | ✅ | `dotnet run -c Release --project src/NextTask.NetCoreTests`（stub UnityEngine） | **已实测** |
| Unity Editor 2022.3 | ✅ | ✅ | `./scripts/unity-tests.sh` → EditMode 13 / PlayMode 12 | **已实测** |
| Unity Mono（Player） | ✅ | ⬜ | 依赖打包运行，未在真机验证 | 待验证 |
| IL2CPP | ✅ 条件编译 | ⬜ | `ENABLE_IL2CPP` 分支编译 + 宿主运行时行为 | **仅条件编译**，非真机 |
| IL2CPP ARM64 | ⬜ | ⬜ | 需真机 | 待验证 |
| HybridCLR 热更 | ⬜ | ⬜ | 需热更工程 | 待验证 |

「仅条件编译」的含义：`ENABLE_IL2CPP` 宏开启时，`AsyncNextTaskMethodBuilder` 的延迟归还路径
能编译，并且在宿主运行时的行为与默认分支一致。这**不能**证明 IL2CPP 后端下同样成立——
IL2CPP 的 AOT 约束、泛型实例化与 GC 行为都未被覆盖。

## 已知语义边界

### `WaitForEndOfFrame` 与 Unity 的等价性

`NextTask.WaitForEndOfFrame()` 映射到 `PlayerLoopTiming.LastPostLateUpdate`，即在
`PostLateUpdate` 末尾注入的回调里恢复。UniTask 使用同一个时机近似 Unity 协程的
`WaitForEndOfFrame`。

- `实测`：PlayMode 测试 `WaitForEndOfFrame_ResumesAfterUpdate` 证明它会在 Update 之后恢复。
- `猜测`：它与 Unity 原生 `WaitForEndOfFrame`（真正在渲染/呈现之后）在截屏时序上**可能不等价**。
- 证实或推翻方式：在目标 Unity 版本下用 PlayMode 做截屏前后对比，或对比两者的回调帧序号。
- 在该验证完成之前，不承诺与原生 `WaitForEndOfFrame` 等价。

### `Delay` 的时间基准

`NextTask.Delay(...)` 累加 `Time.deltaTime`（或 `ignoreTimeScale` 时的 `Time.unscaledDeltaTime`），
即**游戏时间**，不是墙钟时间。`-batchmode` 下循环跑得比实时快，因此用
`realtimeSinceStartup` 断言会测到帧节奏而不是延时契约；测试改用 `Time.unscaledTime`。

### 固定元数组合器的分配语义

只有实测过的路径可以称为零分配（见 `scripts/bench.sh`）：

| 路径 | 分配 | 状态 |
| --- | --- | --- |
| `await NextTask.Yield()` | 0 B/op | 实测 |
| `WhenAll` 2/3/4 元 | 0 B/op | 实测 |
| `NextFrame` / `DelayFrame` | 0 B/op | 实测 |
| `WhenAny` 固定元数 | 96 B/op（2 元） | 实测，未优化 |
| `WhenAll`/`WhenAny` 数组与 `IEnumerable` | 有分配（`object[]` 冷路径） | 实测，刻意保留 |

不得把 `Yield` 的零分配结论推广到全部 API。

### 取消组合 API 的时序

`WithCancellation` / `Timeout` 都基于同一个赛跑实现（`RacePromise`），语义相同：

- **同一 tick 内源已完成、token 又刚好取消 → 交付结果**（不丢数据）。
- **源仍在跑 → 取消/超时生效**，源被交给 fire-and-forget 路径消费；它**不会被停止**（不接收 token 的源无法停止）。
- 时间预算用**游戏时间**（`Time.deltaTime`），与 `Delay` 同一条时钟。
- 只有 `IEnumerator` 是取消优先：无法预知下一次 `MoveNext` 是否会结束协程，且取消后不应再执行用户代码。
- `AsyncOperation` 家族同样是"结果优先"，且**已完成的 web request 不会被 `Abort()`**——同一 tick 内
  操作完成与 token 触发同时发生时，交付结果。

`实测`：宿主 130 项断言；Unity EditMode 13 项（含"被放弃的源必须从 tracker 排空"）+ PlayMode 12 项（含真实 `Resources.LoadAsync` 与真实迭代器 `finally`）。

### 取消时序

- 取消任务**不会**在创建时同步短路；promise 在每次 player loop tick 轮询 token，
  已取消的 token 在下一 tick 抛 `OperationCanceledException`。
- 销毁取消：`GetCancellationTokenOnDestroy()` 返回的 token 在 `OnDestroy` 后**保持取消状态**；
  在销毁后再次读取 token 仍为已取消，不会重建一个未取消的 source。

### 未观察异常

`ExceptionHolder` 的 finalizer 在 finalizer 线程上入队，实际的 `UnobservedTaskException`
发布被延迟到 player loop 上执行——finalizer 线程不应调用 Unity API 或用户处理器。

## 如何复跑全部验证

```bash
./scripts/verify.sh            # 宿主行为测试
./scripts/verify.sh il2cpp     # 追加 ENABLE_IL2CPP 条件编译分支
./scripts/bench.sh             # 分配与耗时基准
./scripts/unity-tests.sh       # 真实 Unity EditMode + PlayMode（需编辑器与 license）
```
