// The AttachExternalCancellation alias. That is the whole subject: the name exists so a codebase
// migrating from UniTask does not have to rename every call site, and it must be the *same* behaviour
// as WithCancellation, not a second implementation that can drift.
//
// An earlier attempt in this file also added fast paths (skip the race for a non-cancelable token, a
// finished source, a pre-canceled token). Three existing tests forbade exactly that, for reasons they
// spell out: result-first ordering, the wrapper owning the abandonment, and one-consumer-per-race.
// Those assertions live in Tests.Cancellation.cs; this file only proves the alias.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;

static partial class Tests
{
    static async NextTask<int> ReturnsAfterOneFrameWithCancellation(CancellationToken cancellationToken)
    {
        await NextTask.NextFrame(cancellationToken);
        return 5;
    }

    static void RunCancellationAlias()
    {
        MarkTrackerBaseline();

        // 1. The generic alias delivers the value like the original name.
        {
            var typed = ReturnsAfterOneFrameWithCancellation(default).AttachExternalCancellation(default);
            HostLoop.Pump(2);
            Check(typed.Status == NextTaskStatus.Succeeded,
                $"AttachExternalCancellation delivers (got {typed.Status})");
            Check(typed.GetAwaiter().GetResult() == 5, "AttachExternalCancellation keeps the value");
        }

        // 2. The non-generic alias cancels on the same rule as WithCancellation: on the tick after the
        //    token fires, carrying the caller's token.
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.DelayFrame(5).AttachExternalCancellation(cts.Token);
            cts.Cancel();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Canceled,
                $"AttachExternalCancellation cancels (got {task.Status})");

            var tokenSeen = default(CancellationToken);
            var threw = false;
            try { task.GetAwaiter().GetResult(); }
            catch (OperationCanceledException oce) { threw = true; tokenSeen = oce.CancellationToken; }
            Check(threw, "the canceled alias throws OperationCanceledException");
            Check(tokenSeen == cts.Token, "the canceled alias carries the caller's token");
            HostLoop.Pump(6);
        }

        // 3. A pre-canceled token does not short-circuit the alias either — the ordering rule is a
        //    property of the shared implementation, so the alias cannot have a different one.
        {
            var task = NextTask.DelayFrame(5).AttachExternalCancellation(new CancellationToken(canceled: true));
            Check(task.Status == NextTaskStatus.Pending,
                $"a pre-canceled token does not short-circuit the alias (got {task.Status})");
            HostLoop.Pump(2);
            Check(task.Status == NextTaskStatus.Canceled, "the alias cancels on the next tick");
            // Consume the wrapper: a canceled task nobody awaits stays tracked on purpose (that is the
            // diagnostic), but this scenario must not leave one behind for the drain assertion below.
            CaptureFailure(() => task.GetAwaiter().GetResult());
            HostLoop.Pump(6);
        }

        // 4. The alias takes over the abandoned source exactly like WithCancellation: a fault that lands
        //    after the wrapper gave up is reported, not leaked.
        {
            WithUnobservedHandler(seen =>
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();

                var source = AutoResetNextTaskCompletionSource<int>.Create();
                var inner = new NextTask<int>(source, source.Version);
                var wrapper = inner.AttachExternalCancellation(cts.Token);
                HostLoop.Pump(2);
                Check(wrapper.Status == NextTaskStatus.Canceled, "the alias wrapper is canceled");

                source.TrySetException(new InvalidOperationException("abandoned after pre-cancel"));
                HostLoop.Pump(4);
                Check(seen.Count == 1,
                    $"the alias abandons its source instead of leaking it (faults seen: {seen.Count})");
                // The wrapper itself is canceled and nobody is left to await it; consume it so this
                // scenario's own drain assertion measures abandonment, not the un-awaited wrapper.
                CaptureFailure(() => wrapper.GetAwaiter().GetResult());
                HostLoop.Pump(2);
            });
        }

        CheckTrackerDrained("cancellation alias scenarios drained");
    }
}
