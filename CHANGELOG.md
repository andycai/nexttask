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

- Host regression tests for pending `GetResult()`, completed-but-unawaited `Status`, and the
  `AsNextTask` / `AsAsyncUnitNextTask` fast paths.
- `scripts/verify.sh` — re-runnable host verification, including the `ENABLE_IL2CPP` branch.

## 0.1.0

Initial spike: `NextTask` / `NextTask<T>` / `NextTaskVoid`, method builders, player-loop
injection, Unity awaiters, delay/yield primitives, `WhenAll` / `WhenAny`, destroy cancellation,
unobserved-exception hub, pooled promises, editor task tracker.
