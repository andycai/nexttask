# Changelog

## Unreleased

### Fixed

- `WhenAll<T>(IEnumerable<NextTask<T>>)` over an empty sequence returned a task that stayed pending
  forever; it now completes with an empty array, matching the `params` overload.
- `await` on an `IEnumerator` ignored everything the coroutine yielded: a nested coroutine
  (`yield return OtherCoroutine()`) had its own frames collapsed into one, and `WaitForSeconds(1)`
  was indistinguishable from `yield return null`. The bridge now drives a nested-enumerator stack,
  polls `CustomYieldInstruction.keepWaiting` once per tick, and reads `WaitForSeconds.m_Seconds`.
  Frame counts were measured against Unity 2022.3 rather than assumed; the table and the single
  known deviation (a child that finishes on its first step) are in `docs/COMPATIBILITY.md`.
- A yield instruction whose duration cannot be resolved (stripped `m_Seconds`) now faults with
  `NotSupportedException` instead of silently waiting one frame.
- Cancelling a coroutine awaits now unwinds the whole nested stack innermost-first, so every level's
  `finally` block runs; previously only the outer enumerator was disposed.
- `GetCancellationTokenOnDestroy()` threw `ArgumentNullException` when read from a destroyed object,
  because Unity's fake null makes a dead object compare equal to null. It now returns an
  already-canceled token, so a task started after a destroy is canceled instead of leaking; a real
  null reference still throws. The `Component` overload no longer touches `gameObject` on a dead
  component (which throws `MissingReferenceException` in Unity).
- `GetResult()` on a still-pending `NextTask` / `NextTask<T>` threw `InvalidOperationException`
  and *then* returned the live source to the pool, resetting its version token and letting the
  still-scheduled player-loop item overwrite the next rented instance. Consuming now validates
  completion before the pool is touched; the pending task keeps working and still completes.
- `ENABLE_IL2CPP` builds did not compile (`CS0123`: `Return(short)` assigned to `Action`). The
  deferred return now captures the version token and re-validates it when it actually runs.

### Added

- `TaskTracker.Enabled` (default `false`): tracking is now opt-in, switched on by the Tracker window
  while it is open and by tests that assert on it. In a player build the call sites stay compiled out.
- `TaskTracker.DescribePending()`: names the pending entries (`Type#id`) so a leak report identifies
  itself instead of only raising a count.
- `scripts/verify.sh` runs a second host pass with `NEXTTASK_TASK_TRACKING` defined, where the
  "tracker is empty" assertions actually measure something.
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
- Coroutine-bridge semantics tests on both sides: the host suite pins exact tick counts, and the
  PlayMode suite compares our frame counts against Unity's own coroutine running the same body
  (`EnumeratorSemanticsTests`, 6 cases), plus a real `Destroy` + fake-null token case.
- `scripts/verify.sh` — re-runnable host verification, including the `ENABLE_IL2CPP` branch.
- `scripts/unity-tests.sh` — real Unity EditMode + PlayMode suite (EditMode 13, PlayMode 12).
- `scripts/ci.sh` / `scripts/release-check.sh` — the CI command set, runnable locally, plus the
  package/release invariants (version vs CHANGELOG vs tag, meta completeness, install paths).
- `docs/MIGRATION.md` / `docs/RELEASING.md` — UniTask differences and the release procedure.
- `Samples~/BasicUsage` — sample compiled by the host build, so it cannot drift from the API.
- `scripts/bench.sh` — re-runnable allocation/timing benchmarks across sync, async, faulted,
  canceled, and combined scenarios.
- Strongly-typed pooled combiners for 2/3/4-ary `WhenAll`: measured 160/192/224 → **0 B/op**.
- Pooled combiners for every remaining cold path. `WhenAll`/`WhenAny` over arrays and the fixed-arity
  `WhenAny` now share one engine: a pooled subscription node per child (no closure, no boxed
  `(this, awaiter, index)` tuple), typed results straight into the caller's array, and no second async
  unwrap. Measured: typed array 304 → **40 B/op** (that 40 is the `int[3]` the caller asked for), void
  array 264 → **0**, three pending children 480 → **0**, `WhenAny` array 168 → **0**, `WhenAny`
  2/3/4-ary 96 → **0**. `AsAsyncUnitNextTask()`'s wrapper is pooled too: 0 B/op.
- `scripts/bench.sh` now asserts allocation budgets per scenario and exits non-zero when one is
  exceeded, so a zero-allocation claim cannot silently regress into a bigger number in a table.
- Bounded, configurable object-pool retention (`TaskPool.MaxPoolSize`, default 65536) with
  `PooledCount`, `PoolTypeCount` and `ClearAll()`.
- `TaskTracker`: O(1) register/remove, opt-in stack capture, pending duration, timeout threshold
  and `TimedOutCount`, plus explicit `Clear()`.
- `PlayerLoopHelper.TrackStatistics` / `GetStatistics()`: opt-in per-timing counters.
- `docs/COMPATIBILITY.md`: platform verification matrix and documented semantic boundaries.

### Changed

- Two bugs found by the new combiner tests, both of which the old engine hid behind its extra
  allocation:
  - `ResetState` cleared the result array that had just been handed to the caller, so `WhenAll<T>`
    over an array delivered zeros. The pooled instance now just drops the reference.
  - The stale-subscription guard compared a field with itself and never fired. Pooled combiners now
    carry a monotonic generation that is never issued as `0`; using `core.Version` for this was wrong
    because a fresh instance starts at `0` and returning to the pool resets it to `0`, so a node
    belonging to a pooled instance matched the *next* tenant and wrote its result into the already
    reset core — the new tenant then observed the previous tenant's value.
- The tracker's "empty" assertions were unfalsifiable: `TrackActiveTask` is `[Conditional("UNITY_EDITOR")]`,
  so in the host build every one of them was compiled away and passed without measuring anything. They now
  run in a dedicated pass, are compared against a per-scenario baseline, and a positive control proves the
  tracker registers at all. Verified by temporarily breaking `RemoveTracking`: 4 assertions go red.
- Tracking no longer pins what it watches: entries are keyed by `ConditionalWeakTable` (weak keys) instead
  of a strong-keyed dictionary. The strong keys kept every tracked-but-unconsumed task alive, which is why
  enabling tracking broke the finalizer-based unobserved-exception test.
- Unity EditMode / PlayMode fixtures enable tracking in `[SetUp]` and restore it in `[TearDown]`.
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
