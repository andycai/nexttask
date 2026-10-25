// Losing-branch diagnostics: a WhenAny winner settles the aggregate, and the branches that are still
// running are consumed by the combiner so they return to their pool. Until now that consumption
// swallowed their outcome unconditionally, so a losing branch could fault forever without a trace.
// The policy decides what happens; the default keeps the documented silence (no counters, no queue,
// no allocation - apart from the status read that keeps a stale handle quiet).
#pragma warning disable CS1591

using System;
using Next.Tasks;
using UnityEngine;

static partial class Tests
{
    static int RunLoserDiagnostics()
    {
        var previousPolicy = NextTaskScheduler.LoserFaultPolicy;
        try
        {
            // 74. Default (Ignore): the loser's fault is dropped, exactly as documented, and nothing
            //     pays for the check — the counters stay untouched.
            {
                NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Ignore;
                NextTaskScheduler.ResetLoserCounters();
                WithUnobservedHandler(observed =>
                {
                    var (combined, loserTask) = LoserPair(out var loser);
                    Check(combined.Status == NextTaskStatus.Succeeded, "loser diagnostics: the winner settles the aggregate");
                    loser.TrySetException(new ApplicationException("loser boom"));
                    HostLoop.Pump(2);
                    Check(observed.Count == 0, $"loser diagnostics: Ignore publishes nothing (got {observed.Count})");
                    Check(NextTaskScheduler.LoserFaultCount == 0,
                        $"loser diagnostics: Ignore does not count (got {NextTaskScheduler.LoserFaultCount})");
                    // The combiner consumed the losing branch, so the pooled source is gone and its
                    // task rejects further reads — that is the drain this path exists for.
                    var consumed = false;
                    try { _ = loserTask.Status; }
                    catch (InvalidOperationException) { consumed = true; }
                    Check(consumed, "loser diagnostics: the combiner consumed the losing branch");
                    Consume(combined);
                });
            }

            // 75. Count: the fault is counted (with its type) but never published.
            {
                NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Count;
                NextTaskScheduler.ResetLoserCounters();
                WithUnobservedHandler(observed =>
                {
                    var (combined, _) = LoserPair(out var loser);
                    loser.TrySetException(new ApplicationException("counted boom"));
                    HostLoop.Pump(2);
                    Check(NextTaskScheduler.LoserFaultCount == 1,
                        $"loser diagnostics: Count counts the fault (got {NextTaskScheduler.LoserFaultCount})");
                    Check(NextTaskScheduler.LastLoserFaultType == typeof(ApplicationException),
                        $"loser diagnostics: the fault type is recorded (got {NextTaskScheduler.LastLoserFaultType?.Name ?? "none"})");
                    Check(observed.Count == 0, $"loser diagnostics: Count does not publish (got {observed.Count})");
                    Consume(combined);
                });
            }

            // 76. Publish: the fault reaches the unobserved-exception hub on the player loop, with the
            //     original exception. The aggregate's own result stays the winner's.
            {
                NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Publish;
                NextTaskScheduler.ResetLoserCounters();
                WithUnobservedHandler(observed =>
                {
                    var (combined, _) = LoserPair(out var loser);
                    loser.TrySetException(new ApplicationException("published boom"));
                    // Publishing is deferred to the player loop: assert the "not inline" half explicitly,
                    // otherwise a future implementation could invoke the handler synchronously and the
                    // rest of this block would still pass.
                    Check(observed.Count == 0,
                        $"loser diagnostics: nothing is published inside the completing call (got {observed.Count})");
                    HostLoop.Pump(2); // the hub drains on the player loop, not inline
                    Check(NextTaskScheduler.LoserFaultCount == 1,
                        $"loser diagnostics: Publish counts the fault (got {NextTaskScheduler.LoserFaultCount})");
                    Check(observed.Count == 1 && observed[0] is ApplicationException,
                        $"loser diagnostics: Publish routes the fault to the hub (got {observed.Count})");
                    var value = Consume(combined);
                    Check(value.win == 0 && value.r1 == 1,
                        $"loser diagnostics: the winner still wins (got index {value.win}, value {value.r1})");
                });
            }

            // 77. A canceled loser is a different thing from a faulted one: it is counted as a
            //     cancellation, never published as a fault (the documented OCE rule).
            {
                NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Publish;
                NextTaskScheduler.ResetLoserCounters();
                WithUnobservedHandler(observed =>
                {
                    var (combined, _) = LoserPair(out var loser);
                    loser.TrySetCanceled();
                    HostLoop.Pump(2);
                    Check(NextTaskScheduler.LoserCancellationCount == 1,
                        $"loser diagnostics: a canceled loser is counted (got {NextTaskScheduler.LoserCancellationCount})");
                    Check(NextTaskScheduler.LoserFaultCount == 0,
                        $"loser diagnostics: a cancellation is not a fault (got {NextTaskScheduler.LoserFaultCount})");
                    Check(observed.Count == 0, $"loser diagnostics: a canceled loser is not published (got {observed.Count})");
                    Consume(combined);
                });
            }

            // 77b. WhenAll's siblings take the same path: two children faulting means the aggregate keeps
            //      the first exception and the other lands in the loser channel (the CHANGELOG names this
            //      case, so it needs an executor of its own).
            {
                NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Publish;
                NextTaskScheduler.ResetLoserCounters();
                WithUnobservedHandler(observed =>
                {
                    var first = AutoResetNextTaskCompletionSource<int>.Create();
                    var second = AutoResetNextTaskCompletionSource<int>.Create();
                    var combined = NextTask.WhenAll(
                        new NextTask<int>(first, first.Version),
                        new NextTask<int>(second, second.Version));

                    first.TrySetException(new ApplicationException("first boom"));
                    HostLoop.Pump(1);
                    second.TrySetException(new ApplicationException("second boom"));
                    HostLoop.Pump(2);

                    Exception aggregate = null;
                    try { combined.GetAwaiter().GetResult(); }
                    catch (Exception ex) { aggregate = ex; }
                    Check(aggregate is ApplicationException && aggregate.Message == "first boom",
                        $"whenall losers: the aggregate keeps its first exception (got {aggregate?.Message ?? "none"})");
                    Check(NextTaskScheduler.LoserFaultCount == 1,
                        $"whenall losers: the remaining fault is counted once (got {NextTaskScheduler.LoserFaultCount})");
                    Check(observed.Count == 1 && observed[0] is ApplicationException,
                        $"whenall losers: the remaining fault is published once (got {observed.Count})");
                });
            }

            // 78. An OCE is a cancellation even when it arrives through TrySetException (the core
            //     classifies it that way, as the rest of the library does): it lands in the cancellation
            //     bucket and is never published. Loser cancellations are never published, so the policy
            //     cannot turn "callers gave up" into stream noise.
            {
                NextTaskScheduler.LoserFaultPolicy = LoserFaultPolicy.Publish;
                NextTaskScheduler.ResetLoserCounters();
                WithUnobservedHandler(observed =>
                {
                    var (combined, _) = LoserPair(out var loser);
                    loser.TrySetException(new OperationCanceledException("faulted as OCE"));
                    HostLoop.Pump(2);
                    Check(NextTaskScheduler.LoserCancellationCount == 1,
                        $"loser diagnostics: an OCE lands in the cancellation bucket (got {NextTaskScheduler.LoserCancellationCount})");
                    Check(NextTaskScheduler.LoserFaultCount == 0,
                        $"loser diagnostics: an OCE is not counted as a fault (got {NextTaskScheduler.LoserFaultCount})");
                    Check(observed.Count == 0,
                        $"loser diagnostics: an OCE loser is never published (got {observed.Count})");
                    Consume(combined);
                });
            }
        }
        finally
        {
            NextTaskScheduler.LoserFaultPolicy = previousPolicy;
            NextTaskScheduler.ResetLoserCounters();
        }

        return failures;
    }

    /// <summary>A settled WhenAny (winner already done) plus the still-running branch behind it.</summary>
    static (NextTask<(int win, int r1, int r2)> combined, NextTask<int> loser) LoserPair(
        out AutoResetNextTaskCompletionSource<int> source)
    {
        source = AutoResetNextTaskCompletionSource<int>.Create();
        var loser = new NextTask<int>(source, source.Version);
        var combined = NextTask.WhenAny(NextTask.FromResult(1), loser);
        // The 2-ary shape reports (winner index, first, second); consume only after the loser is settled.
        return (combined, loser);
    }

    static (int win, int r1, int r2) Consume(NextTask<(int win, int r1, int r2)> combined)
        => combined.GetAwaiter().GetResult();
}
