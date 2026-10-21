# 阶段 D 设计草图

来源：`.mozi/artifacts/nexttask-upgrade-spec.md` 阶段 D。spec 明确「API 签名与语义须在 A～C 结果上另行设计」，
故本文是设计决定与理由的记录，不是 spec 的复述。

## 调用方视角（先用法）

```csharp
// D1 Forget：立刻接管，异常确定性上报，不进 Tracker 泄漏
LoadLevelAsync().Forget();
NextTask<T> t = ...; t.Forget();          // 丢弃结果，异常进 UnobservedTaskException

// D2 WithCancellation：外层 token 与源赛跑，源本身继续跑
await NextTask.Delay(5000).WithCancellation(cts.Token);

// D3 Timeout：游戏时间预算，超时 → TimeoutException
await NextTask.Delay(5000).Timeout(TimeSpan.FromSeconds(1));

// D4 SuppressCancellationThrow：取消变成数据
var (canceled, value) = await LoadAsync(ct).SuppressCancellationThrow();
if (await SaveAsync(ct).SuppressCancellationThrow()) return;   // 非泛型 → bool

// D5 Unity 取消桥接
await UnityWebRequest.Get(url).SendWebRequest().WithCancellation(ct);  // 取消时 Abort()
await Resources.LoadAsync<T>(path).WithCancellation(ct);
await SomeCoroutine().WithCancellation(ct);                            // 取消时停止并 Dispose
```

## 统一的取消与异常语义

1. **取消表现为 `OperationCanceledException`，携带触发的 token**；复用现有 `core.TrySetCanceled(ct)`。
2. **取消在 player loop 上轮询，不同步短路**（现有不变量）。新 API 也在下一 tick 才观察到取消。
3. **首个完成者获胜；败者通过 D1 的「消费并上报」路径放弃，绝不在 Tracker 里滞留**。
   这是 D1 先于 D2/D3 实现的原因：`Forget` 是放弃原语的唯一实现。
4. **异常原样传递**（`ExceptionDispatchInfo`，不包装、不改类型）。
5. **时间类 API 用游戏时间**（`Time.deltaTime`，`ignoreTimeScale` 时用 `unscaledDeltaTime`），与 `Delay` 一致。
6. **同一 tick 内取消与完成同时可见时**：
   - 已有可交付结果 → **结果优先**（task 赛跑、`AsyncOperation` 已完成）。
   - 无可交付结果、或需要阻止用户代码继续执行 → **取消优先**（`IEnumerator`：无法预知下一次
     `MoveNext` 是否返回 false，且取消后不应再执行用户代码）。
     这是唯一一处取消优先，理由明确，不是随手选择。

## 类型与模块

```text
Runtime/
  NextTask.Cancellation.cs   ← 新增：Forget / WithCancellation / Timeout / SuppressCancellationThrow
                                内部：ForgetState（池化）、InnerRacePromise<TSelf,TResult>（共享赛跑逻辑）
  NextTaskSource.cs          ← 新增 NextTaskScheduler.ConsumeAsFireAndForget(source, token)
  UnityAwaiters.cs           ← 新增 AsyncOperation/ResourceRequest/UnityWebRequestAsyncOperation
                                /IEnumerator 的 WithCancellation；EnumeratorPromise 支持 token
  NextTask.Delay.cs          ← 不改（LoopPromise 在 NextTaskSource.cs）
```

`InnerRacePromise` 同时服务 D2 与 D3：两个特性都只是「源 + 一个放弃条件」，共用一条 `MoveNextCore`
就保证了语义真的统一，而不是嘴上统一。

## 刻意的取舍（不做的部分）

| 项目 | 决定 | 理由 |
| --- | --- | --- |
| `Preserve()` | 不做 | 不在阶段 D 清单内；当前池化 + token 守卫下没有对应缺陷驱动 |
| `Timeout` 接受 token | 不做 | 组合即可：`t.Timeout(x).WithCancellation(ct)`，避免为对齐 UniTask 造参数 |
| 非泛型 `SuppressCancellationThrow` 返回 `bool` | 偏离 UniTask 的 `(bool, AsyncUnit)` 元组 | `AsyncUnit` 对调用方无信息；`true == 已取消` 更小且够用 |
| `WithCancellation` 无法停止源 | 不隐藏 | 源本身不接受 token 时无法停止；明确文档化，只保证不泄漏、异常上报 |
| `AsyncOperation` 桥接用轮询而非 `completed` 事件 | 轮询 | 已有取消就必须每帧检查，订阅事件会变成双路径两套语义；代价是每帧一个 loop item |
| 正常完成的 `IEnumerator` 不 Dispose | 维持现状 | 那是阶段 D 之外的行为变更；本次只让**取消**路径 Dispose（`finally`/`try` 得以执行） |

## 验证方式

- 宿主：`src/NextTask.NetCoreTests/Tests.cs` 逐条断言（Tracker 归 0、token 传递、异常不包装、
  超时用游戏时间、取消后源被放弃）。
- Unity：EditMode/PlayMode 补 `IEnumerator` 取消与 `AsyncOperation` 取消（真实 Unity 对象）。
- 回归：`./scripts/verify.sh il2cpp`、`./scripts/unity-tests.sh`、`./scripts/bench.sh`。
