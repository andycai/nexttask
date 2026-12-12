# Changelog

## 0.3.2 — 2026-12-12

### Performance

- Resolved `Delay` promises are parked in a runner-private batch. Each pump reads the clock once and
  checks one token per `(DelayType, CancellationToken)` group; if the earliest deadline is not due and
  no token is cancelled, the batch is skipped without touching a single item. Mixed clocks or more than
  16 groups fall back to the previous per-item scan with unchanged results. 200k one-hour timers drop
  from 3.13 ms to under 1 µs per pump; the parked batch costs 20 B per waiting task and is skipped in
  mixed frames too (measured +7 µs against a 5k-waiter/200-churn workload). `-- delaypump`, `-- mixpump`
  and `-- delaymem` in the host project re-run the numbers.
- `DelayFrame`, `Yield`, `WaitUntil`/`WaitWhile` and the `AsyncOperation`/`IEnumerator` bridge still poll
  once per tick; the parked batch does not cover them.


## 0.3.1 — 2026-12-11

### Added

- `scripts/il2cpp-smoke.sh` accepts `PLAYER_ARCH=arm64|x86_64` and runs that slice of the universal
  Player (x86_64 through Rosetta on Apple silicon). The Player now prints
  `PLAYER SMOKE INFO backend IL2CPP cpu <arch>` and the script requires the requested arch in that
  line, so a silent fallback to the host arch fails the gate. Both slices pass 12/12.

### Fixed

- Pooled promises could be returned to the pool twice. The return claim compared the version token and
  then set a separate claim flag, so a consumer that read the old version could still win the claim
  after the winner's `Reset()` cleared it; the pool then held one instance twice and handed it to two
  tenants. Claim and version now live in one word and are taken with a single compare-and-swap.
  Reproduced before the fix by `Tests.Lifecycle`'s pool-return race (about 1 run in 8, `NEXTTASK_TESTING`
  build, `double pushes: 1`); 10/10 runs green after it.

## 0.3.0 — 2026-12-11

### Added

- `scripts/il2cpp-smoke.sh`: builds a macOS IL2CPP Player (arm64 slice on an arm64 host) and **runs** it. `PlayerSmoke` (compiled in
  only through `extraScriptingDefines = NEXTTASK_PLAYER_SMOKE`) drives twelve checks on the real
  PlayerLoop — frame/time delays, `TimeoutWithoutException` both branches, `ToCoroutine`, `CancelAfterSlim`,
  `Never`, the never-activated destroy token, 200 pooled awaits and `AsTask` mapping — then quits with
  the verdict. This is the first gate that runs on the AOT backend and the untouched PlayerLoop; the
  host suite and the Editor tests are Mono only. The checks cover awaiter behaviour — the Boehm GC and
  the `ENABLE_IL2CPP` deferred return have no assertion of their own (the tracker asserts are compiled
  out in Player builds).

- `GetCancellationTokenOnDestroy()` now also cancels for an object that was **never activated**: Unity
  calls `OnDestroy` only for objects that were awake, so an inactive object's token used to stay live
  forever (a task waiting on it leaked). The canceller records `awakeCalled` and installs an
  `AwakeMonitor` player-loop item when Awake will never run; the monitor cancels on fake-null.
- `CancellationTokenSource.CancelAfterSlim(TimeSpan/int, DelayType = DeltaTime, PlayerLoopTiming = Update)`:
  an engine-clock replacement for `CancelAfter` (which uses `System.Threading.Timer`, ignores
  `timeScale`, and needs threads WebGL does not have). Returns a `CancelAfterSlimHandle` (`struct`,
  disposing it keeps the token alive), built on the pooled `LoopTimer`.
- `TimeoutController`: a reusable engine-clock timeout token — `CreateWithoutTimeout()`, `Reset(...)`,
  `Dispose()`.
- `NextTask.AsTask()` / `NextTask<T>.AsTask()`: bridge to `System.Threading.Tasks.Task` (one
  `TaskCompletionSource` allocation, cancellation maps to `TaskStatus.Canceled`, the source is consumed
  once).
- `WaitWhile` / `WaitWhile<T>`: the mirror of `WaitUntil` (keeps polling while the predicate is true).
- `WaitUntilCanceled(ct)`: completes **successfully** when the token fires — the token is data, not the
  task's own cancellation source.
- `WaitUntilValueChanged(target, monitorFunction, …)`: samples on creation, returns the new value,
  accepts an optional `IEqualityComparer<T>`, and cancels when a monitored Unity object is destroyed.
- `Never(ct)`: never completes on its own; `Canceled` when the token fires. A token that can never be
  canceled schedules nothing at all (zero per-frame work).
- `TimeoutWithoutException`: the timeout-as-data counterpart of `Timeout` — a `Succeeded` task carrying
  `(IsTimeout, Result)` (a plain `bool` for the non-generic form).
- `NextTask.ToCoroutine()` / `NextTask<T>.ToCoroutine()`: drive a task from a Unity coroutine
  (`[UnityTest]`, `StartCoroutine`); a fault is rethrown from `MoveNext`. Stopping the coroutine early
  does not cancel the task; a fault that arrives after the stop is published to
  `UnobservedTaskException` instead of being dropped.
- `Forget(Action<Exception>)`: route a fault to a caller handler instead of `UnobservedTaskException`.
  Cancellation is not a fault and does not call the handler; a throwing handler is published to the sink.

- `NextTaskCompletionSource` / `NextTaskCompletionSource<T>`: a completion source the producer holds,
  whose task may be awaited more than once. This is the trade the pooled
  `AutoResetNextTaskCompletionSource<T>` deliberately does not make (single-consume, and a stale
  reference can complete the next tenant), and it is what a callback-based API needs.
- `AttachExternalCancellation(ct)` on `NextTask` / `NextTask<T>`: an alias of `WithCancellation`, both
  forwarding to one implementation, so a codebase that spells it the other way does not have to rename
  call sites.
- `Runtime/link.xml`: protects the two things the linker cannot see — the generic `new TSelf()` used by
  pooled promises, and `WaitForSeconds.m_Seconds`, read through reflection. Note the scope: it
  preserves this assembly wholesale, which is coarser than necessary but keeps the promise types from
  rotting one by one as they are added.

### Changed

- **Token and lease handles widened from `short` to `int`** (`INextTaskSource`'s token parameter is part
  of the public surface, so this is a signature change). A pooled instance is handed to the next tenant,
  so a handle that outlives its task must be rejected; with 16 bits that window was 65 536 reuses of one
  instance, with 32 bits it is 2^31. The combiners already carried a `long` generation counter for the
  same reason; the per-source version and the `AsyncUnitSource` lease now match them.
- **`Timeout` now measures its budget on the realtime clock by default** (`DelayType.Realtime`), not on
  game time. A budget that stops counting while `Time.timeScale == 0` or while the editor is paused is
  not a guard: `Timeout(50ms)` on a paused game used to stay `Pending` forever. Pass
  `Timeout(timeout, DelayType.DeltaTime)` to keep the old game-time behaviour. Note this is the one
  default where this library and UniTask disagree: UniTask defaults to `DeltaTime`.
- `Delay` and `Timeout` accept a `DelayType` (`DeltaTime` / `UnscaledDeltaTime` / `Realtime`) instead of
  the `ignoreTimeScale` bool alone; the bool overloads are kept and map onto it.
- Documentation: `WaitForEndOfFrame` is no longer described as equivalent to Unity's native yield anywhere
  (it is an approximation; the screenshot/order comparison is still unproven), and the mobile
  background/pause semantics of `Delay`/`Timeout` are written down as an explicitly open contract instead
  of being silently undefined.

### Fixed

- The `ENABLE_IL2CPP` deferred return (a workaround for a codegen bug) could throw from inside a
  `finally`, or between returning the runner and publishing an unobserved exception. `AddAction`
  rejects a loop that was never initialized, so a successful await surfaced as
  `InvalidOperationException`, the failure was dropped, and the runner never went back to its pool.
  `DeferredReturn.Schedule` falls back to the immediate return. `scripts/verify.sh` also gained an
  `ENABLE_IL2CPP + NEXTTASK_TASK_TRACKING` pass (a bare `-p:DefineConstants` replaces rather than
  appends, so the IL2CPP pass was running with every pool/tracker assertion compiled out) and an
  `il2cppdefer` probe.
- **Returning a pooled source is now one atomic claim.** The guard was `if (token != core.Version)
  return false;` followed by `Reset()` and the pool push. Two consumers racing on the same completed
  task could both pass that check before either reset, so each one reset and each one pushed: the pool
  held the instance twice and its next two `Create()` calls handed one object to two tenants, which then
  overwrote each other's state. `NextTaskCompletionSourceCore.TryClaimReturn` folds the token check and
  the ownership claim into one compare-exchange, and `Reset()` hands the claim to the next tenant.
  A racing second consumer may still observe the value (the contract is single-consumer); it can no
  longer corrupt the pool. The deterministic two-thread replay lives behind the `NEXTTASK_TESTING`
  seam, because the window is a few instructions wide and a stress loop only finds it by luck.

- `UnityWebRequest` awaiters fault with `UnityWebRequestException` for every error class, matching
  UniTask's awaiter behavior: `result` is `ConnectionError`, `ProtocolError` or `DataProcessingError`.
  The check used to read `isNetworkError` alone, which covers connection failures only, so an HTTP
  4xx/5xx came back to the caller as a successful request with `error` set. The exception retains the
  request and basic response diagnostics; a `Success` request keeps returning the original request.

- Time-based waits compared nothing: they summed `Time.deltaTime` per tick. Unity clamps that delta to
  `Time.maximumDeltaTime` (0.333s), so a 5s stall advanced a 2s `Timeout` by 0.333s and the wait finished
  late by however long the stall lasted — and a paused game never spent the budget at all. `Delay` and
  `Timeout` now store an absolute deadline on the clock the caller chose.
- A promise whose driver threw (anything escaping `MoveNextCore`) left the runner with no choice but to
  drop the item, so its task stayed `Pending` with one `Debug.LogException` line as the only trace.
  `LoopPromise.MoveNext` now owns the terminal state and faults the core on escape, so "an await never
  hangs" is a property of the base type rather than per-subclass discipline. Items outside that contract
  are counted (`PlayerLoopHelper.LoopItemFailureCount`) and named (`LastLoopItemFailureItem`).
- `NextTaskScheduler` published each unobserved exception through one multicast `Invoke`, which stops at
  the first subscriber that throws — one broken subscriber silenced every subscriber after it and the
  drain kept failing on the same handler. Subscribers are now invoked one at a time and a throwing one is
  counted (`UnobservedHandlerFailureCount`).
- Every `WhenAll`/`WhenAny` entry point dereferenced a null array/enumerable, so a caller mistake
  surfaced as a `NullReferenceException` from library internals. They now throw `ArgumentNullException`.
- `PooledDelegate<T>` never registered its pool, so the delegates it retained were invisible to
  `TaskPool.PooledCount` and survived `ClearAll`.
- `TaskTrackerWindow` hard-set `TaskTracker.Enabled = false` on close, silently disabling tracking that a
  project had enabled itself; it now restores the value it found.
- A runner teardown (`PlayerLoopRunner.Clear`, e.g. play-mode exit) dropped items without calling
  `MoveNext`, so a coroutine whose pool return was deferred never returned to its pool: with domain
  reload disabled the pool shrank per session and the tracker kept the entry. Dropped items that
  implement `IPlayerLoopItemDropped` are now notified outside the locks; dropping an entry also clears
  the Update-entry count, so the real play-mode order (each timing's `Run()` then `Clear()`, Update
  before FixedUpdate) is covered too: a coroutine parked on a fixed wait is dropped by Update.Clear and
  completed by its node afterwards, and that completion pools it. A dropped task that never completes
  stays abandoned, which is the pre-existing Clear contract.
- Under `NEXTTASK_TASK_TRACKING`, drift in the coroutine's Update-entry accounting now throws instead of
  silently leaving the instance out of the pool forever, and the runner rethrows a loop-item failure in
  that build so the run fails instead of only logging.
- A partial teardown that drops a fixed-step node no longer strands the coroutine: the node returns to
  its pool and the wait degrades to the Update watchdog (the product teardown order is unchanged).
- Tests: the epoch guard now has a case aimed at its real target (a stale fixed-step node firing against
  a *new* tenant parked on its own fixed wait; removing the epoch compare turns it red); teardown cases
  cover the real Run-then-Clear order and a dropped fixed node; the PlayMode waits have a real-time
  budget (5 s plus a frame cap) so a never-settling regression fails instead of hanging while a 50 ms
  game-time wait on a fast batchmode loop still passes; a new test asserts with `Time.inFixedTimeStep`
  that code after awaiting a fixed-end coroutine continues in the fixed phase.
- The pooled combiners could be handed to a second tenant while a completion callback was still on the
  stack: the awaiting continuation runs synchronously, may consume the result and create another
  combination, which rented the same instance. The old callback then ran `Bump` on the new tenant —
  leaving it permanently pending (`WhenAny`) or delivering a partial result (`WhenAll`). Return to the
  pool is now deferred until the last callback leaves, and a callback that starts during finalization
  only consumes its child.
- Fixed-arity `WhenAll` (2/3/4-ary) predated the generation guard: a child that was still running when
  the aggregate faulted kept a callback into the pooled promise, and after reuse it could settle or
  consume the next tenant's child. The fixed-arity shapes now share `CombinePromiseBase` with the array
  shapes (pooled subscription node + monotonic generation), so the duplicate engine is gone.
- `WhenAll` fault paths abandoned the remaining children: the fixed-arity shapes returned early on
  `failed`, and the array shapes broke out of the subscribe loop once settled. Those children were never
  consumed — `TaskTracker` never drained, their pooled instances were never returned, and a later fault
  surfaced as an unobserved exception. Every subscribed child is now consumed exactly once, and the
  subscribe loops keep going after a synchronous fault.
- `AutoResetNextTaskCompletionSource` had no producer lease: a stale reference (an event handler that was
  never unsubscribed) could complete the instance while it sat in the pool, so the next `Create()`
  handed out a task that was already `Succeeded` with a stranger's value. `TrySet*` now validate the
  rental's version, and `CreateUnpooled()` is available for producers that outlive the task.
- `AsyncUnitSource` used the inner source's token as its own: after re-rental, a stale wrapper task could
  consume the new inner task when the tokens collided. The wrapper now carries its own lease, validates
  it on every entry point, and is returned to its pool on fault/cancel as well as success.
- `await IEnumerator` cleared its driver stack *after* publishing an exception. Since publishing runs the
  awaiting continuation inline, a new coroutine could rent the same promise in between, and the old
  cleanup then wiped its stack (permanent pending). The stack is cleared before the exception is
  published.
- A throwing `Dispose` during coroutine cancellation propagated out of the loop item before
  `TrySetCanceled`, leaving the task pending forever. Every level is now disposed even if an inner one
  throws, cancellation remains the terminal state, and the cleanup error goes to
  `NextTaskScheduler.UnobservedTaskException`.
- `AsyncUnitSource` lease was a process-wide counter (it could repeat after 65k wrapper rentals); it is now
  per instance, so a repeat needs 2^31 reuses of the same wrapper. A released wrapper also rejects token 0.
  (`NextTaskCompletionSourceCore.version` still starts at 0, so a core's first rental does carry token 0;
  tokens are only compared within one source, so the two conventions coexist.)
- `CombineSubscribe`'s fast path no longer swallows exceptions thrown by user continuations while an
  already-finished child is consumed; only the subscription itself is treated as a subscribe failure.
- A losing `WhenAny` branch (or a sibling of a settled `WhenAll`) that faulted had its exception
  swallowed by the combiner that consumed it: the child returned to its pool, and the failure left no
  trace anywhere. `NextTaskScheduler.LoserFaultPolicy` now selects `Ignore` (default, unchanged and
  zero-cost), `Count` (counters plus the last fault type) or `Publish` (route to
  `UnobservedTaskException`). Cancellations are counted separately and are never published, including
  an `OperationCanceledException` passed to `TrySetException`. `Ignore` keeps the loser path free of
  counting/queueing/allocation, but adds one `GetStatus` per loser consumption so that a stale handle
  stays silent.
- `scripts/bench.sh` now carries explicit zero-allocation budgets for `yield` and `whenall` 2/3/4-ary; they
  were reported as 0 B/op but a regression could not turn the benchmark red.
- `EnsureInstalled()` reports an unrepairable loop (one without the standard headers) instead of
  throwing, and validates every header before creating any runner; `Initialize` now publishes the
  runner array only after `SetPlayerLoop` succeeds, so a loop the engine rejects cannot leave the
  library claiming a loop it does not have (which made `AddAction` accept work into a queue nobody
  pumps). A successful repair also retries the unobserved-exception drain, including recovery from a
  drain latch left stuck by `PlayerLoopRunner.Clear`.
- A dedicated fresh-process probe (`dotnet run … -- looprepair`, wired into `scripts/verify.sh`) covers
  the half-initialized states: they are invisible in the shared suite, where `runners` is already
  populated before any test runs.
- Replacing the player loop (`SetPlayerLoop`, exiting play mode, an ECS framework) detached every
  injected runner while `runners` stayed non-null, and `Init()` treated that static array as proof of
  health. Tasks created afterwards were queued into objects nobody pumped and stayed pending forever
  with no error. `PlayerLoopHelper.IsInstalled` / `IsTimingInstalled(timing)` now report the actual
  registration state, and `EnsureInstalled()` re-attaches the same runner instances (so queued work
  survives) and is a no-op on a healthy loop. Automatic healing is intentionally not included: the
  window between an external reset and the explicit call is documented.
- `await IEnumerator` threw `NotSupportedException` for `yield return someAsyncOperation`, so a migrated
  coroutine containing `Resources.LoadAsync` / `LoadSceneAsync` / `SendWebRequest` failed on the first
  frame. `AsyncOperation` (and its `ResourceRequest` / `UnityWebRequestAsyncOperation` subclasses) is now
  polled once per tick and resumes on the tick after `isDone`, exactly once; cancellation still unwinds
  the coroutine but never aborts the operation, which belongs to the caller. The host stub inherited
  `AsyncOperation` from `Object` instead of `YieldInstruction`, which is why the gap only reproduced in a
  real editor.
- `PlayerLoopHelper.AddAction` before initialization threw a bare `NullReferenceException`; it now throws
  an actionable `InvalidOperationException` (`./scripts/verify.sh` runs the separate-process probe).
- `CombineNode` leaked its pooled node when `OnCompleted` threw (stale token / double await).
- `WhenAll<T>(IEnumerable<NextTask<T>>)` over an empty sequence returned a task that stayed pending
  forever; it now completes with an empty array, matching the `params` overload.
- A coroutine completed by the fixed-step node was pooled while its Update-runner registration was still
  outstanding: the next rental got a second entry (two steps in one frame), and a stale canceled entry
  could write Canceled into the reset core so the next task was born canceled. The return now waits for
  the runner to release the promise (`LoopPromise.DeferReturn` / `BeforeMoveNext`).
- `await IEnumerator` with `yield return new WaitForFixedUpdate()` was parked on the Update runner, so it
  resumed at frame rate (60/s at 60 fps) instead of the fixed rate (50/s) and skipped steps when one
  frame contained several fixed updates. A pooled fixed-step node now resumes the coroutine in the
  FixedUpdate phase once per fixed step, while the promise itself stays on the Update runner as a
  cancellation watchdog: a paused game (no fixed steps) still cancels and disposes on the next frame.
  Host phase/watchdog assertions plus a PlayMode cadence comparison against Unity's own coroutine pin it.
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


- Thread dispatch, explicit and testable: `NextTask.SwitchToMainThread` (an awaitable that unconditionally
  posts the continuation, so it cannot resume inline on a worker thread; at least one player-loop tick),
  `NextTask.SwitchToThreadPool`, `NextTask.RunOnThreadPool(Action/Func, ct)`, and
  `Task.AsNextTask(continueOnMainThread = true)` (a BCL Task bridge that posts its completion to the main
  thread by default; `false` stays on the completing thread). Faults and cancellation map unchanged. Host
  and PlayMode tests pin both hops; the hops are not part of the zero-allocation budget.
- `AutoResetNextTaskCompletionSource<T>.CreateUnpooled()`: a source that is never re-rented, for
  callback bridges whose producer handle can outlive the task.
- `Tests.Lifecycle.cs`: regressions for stale producers, cross-tenant combiners, fault-path drain,
  reentrant continuations and cleanup failures (host, all three verification passes).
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
  (realtime, unlike `Delay`).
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
  (`EnumeratorSemanticsTests`, 7 cases), plus a real `Destroy` + fake-null token case.
- `scripts/verify.sh` — re-runnable host verification, including the `ENABLE_IL2CPP` branch.
- `scripts/unity-tests.sh` — real Unity EditMode + PlayMode suite (EditMode 13, PlayMode 20).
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

- `scripts/unity-tests.sh` defaults `RESULTS_DIR` to a unique per-run temp directory, so concurrent runs
  cannot read each other's XML; set `RESULTS_DIR` explicitly when a fixed location is wanted.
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
