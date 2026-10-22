# Agent Note: 已销毁对象的销毁 token

Status: implemented — 已交付的缺陷修正

## 问题

Unity 的“fake null”让已销毁对象与 `null` 比较为真，而引用仍然非空。`GetCancellationTokenOnDestroy` 用 `if (gameObject == null) throw new ArgumentNullException(...)` 判空，于是：

- 对象销毁后再取 token 会抛 `ArgumentNullException`——把“已销毁”当成“调用方传了 null”；
- 即使绕过抛出，`GameObjectDestroyCanceller.Token` 在 `OnDestroy` 之后也可能给出一个新的、永不取消的源，让销毁后启动的任务永远挂着（泄漏）。

`Component` 重载更糟：它先读 `component.gameObject`，而该属性在已销毁组件上抛 `MissingReferenceException`。

## 决策

把“真 null”和“已销毁”判成两件事：

1. `(object)x == null` 认真 null，仍抛 `ArgumentNullException`（调用方错误）。
2. `x == null`（Unity 语义）认已销毁，返回一个进程级缓存的、已取消的 `CancellationToken`——不新建 CTS，也不抛。
3. `Component` 重载先判组件自身，再判 `component.gameObject`，绝不先读 `gameObject`。

## 曾考虑的替代方案

- **对已销毁对象也抛异常**（原行为）：否决。销毁后启动任务是正常的生命周期时序（例如回调在下一帧读 token），抛异常等于要求调用方自己判 `== null`，而这正是 UniTask 用“返回已取消 token”替用户省掉的判断。
- **每次返回 `new CancellationTokenSource().Token` 并 `Cancel()`**：否决，每次读取一次分配；用一个 `new CancellationToken(canceled: true)` 静态字段足够，行为等价。
- **继续返回未取消 token，让任务自己发现对象没了**：否决。任务没有可靠的发现机制，结果就是泄漏。

## 后果

- 销毁后 `await NextTask.DelayFrame(..., token)` 立即 `Canceled`，不再泄漏；宿主 `Tests.UnityAwaiters.cs` 与 PlayMode `DestroyToken_ReadAfterDestroyIsCanceledNotThrown` 各钉一条。
- 宿主 stub 现在模拟 fake null（`Object.operator ==` + 销毁标志），因为用 `ReferenceEquals` 的 stub 永远测不到这条路径。
- 已知边界：`GameObjectDestroyCanceller` 仍是“每个被取过 token 的 GameObject 挂一个隐藏组件”，未改动。
