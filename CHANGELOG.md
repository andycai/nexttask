# Changelog

## Unreleased

### Fixed

- `GetResult()` on a still-pending `NextTask` / `NextTask<T>` threw `InvalidOperationException`
  and *then* returned the live source to the pool, resetting its version token and letting the
  still-scheduled player-loop item overwrite the next rented instance. Consuming now validates
  completion before the pool is touched; the pending task keeps working and still completes.
- `ENABLE_IL2CPP` builds did not compile (`CS0123`: `Return(short)` assigned to `Action`). The
  deferred return now captures the version token and re-validates it when it actually runs.

### Added

- `NextTask.Forget()` / `NextTask<T>.Forget()`: deliberate fire-and-forget. Consumes the task
  deterministically, drains it from the tracker, and routes faults to
  `NextTaskScheduler.UnobservedTaskException` (previously only discovered at GC time).
- `WithCancellation(CancellationToken)`: races the task against a token without stopping the source.
- `Timeout(TimeSpan|int)`: faults with `TimeoutException` when the task outlives the budget
  (game time, like `Delay`).
- `SuppressCancellationThrow()`: reports cancellation as `(IsCanceled, Result)` / `bool` instead of
  throwing; faults still propagate.
- Unity cancellation bridges: `AsyncOperation`, `ResourceRequest`, `UnityWebRequestAsyncOperation`
  and `IEnumerator` each gained `WithCancellation(ct)`. Canceling a web request aborts it; canceling
  a coroutine disposes it so `finally` blocks run.
- All of the above share one `RacePromise` implementation, so their cancellation semantics cannot
  diverge. An available result always wins; otherwise the one abort condition that API has
  (`WithCancellation` watches a token, `Timeout` watches a budget — never both) takes effect.
- Host regression tests for pending `GetResult()`, completed-but-unawaited `Status`, and the
  `AsNextTask` / `AsAsyncUnitNextTask` fast paths.
- `scripts/verify.sh` — re-runnable host verification, including the `ENABLE_IL2CPP` branch.
- `scripts/unity-tests.sh` — real Unity EditMode + PlayMode suite (EditMode 12, PlayMode 12).
- `scripts/ci.sh` / `scripts/release-check.sh` — the CI command set, runnable locally, plus the
  package/release invariants (version vs CHANGELOG vs tag, meta completeness, install paths).
- `docs/MIGRATION.md` / `docs/RELEASING.md` — UniTask differences and the release procedure.
- `Samples~/BasicUsage` — sample compiled by the host build, so it cannot drift from the API.
- `scripts/bench.sh` — re-runnable allocation/timing benchmarks across sync, async, faulted,
  canceled, and combined scenarios.
- Strongly-typed pooled combiners for 2/3/4-ary `WhenAll`: measured 160/192/224 → **0 B/op**.
- Bounded, configurable object-pool retention (`TaskPool.MaxPoolSize`, default 65536) with
  `PooledCount`, `PoolTypeCount` and `ClearAll()`.
- `TaskTracker`: O(1) register/remove, opt-in stack capture, pending duration, timeout threshold
  and `TimedOutCount`, plus explicit `Clear()`.
- `PlayerLoopHelper.TrackStatistics` / `GetStatistics()`: opt-in per-timing counters.
- `docs/COMPATIBILITY.md`: platform verification matrix and documented semantic boundaries.

### Changed

- Unobserved exceptions are published on the player loop instead of on the finalizer thread.
- Player-loop runner no longer runs user code under a lock, and reentrant pumps are no-ops;
  re-initialization reuses existing runners so queued work survives Editor play-mode re-entry.
- `Initialize()` records the main-thread id (previously only the runtime callback did, so
  `IsMainThread` was permanently false when `Initialize()` was the entry point).
- A destroy token read back after `OnDestroy` stays canceled instead of resurrecting an
  uncanceled source.

## 0.1.0

Initial spike: `NextTask` / `NextTask<T>` / `NextTaskVoid`, method builders, player-loop
injection, Unity awaiters, delay/yield primitives, `WhenAll` / `WhenAny`, destroy cancellation,
unobserved-exception hub, pooled promises, editor task tracker.
