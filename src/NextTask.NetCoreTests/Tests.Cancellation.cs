// Phase D behavior: fire-and-forget, external cancellation, timeout, cancellation-as-data,
// and the Unity cancellation bridges. Split out of Tests.cs so each phase-D slice stays readable.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;

static partial class Tests
{
    static async NextTask FaultsAfterOneFrame()
    {
        await NextTask.NextFrame();
        throw new InvalidOperationException("forgotten fault");
    }

    static async NextTask<int> ReturnsAfterFrames(int frames, int value)
    {
        for (int i = 0; i < frames; i++) await NextTask.NextFrame();
        return value;
    }

    static async NextTask NeverCompletes(CancellationToken cancellationToken)
    {
        while (true) await NextTask.Yield(PlayerLoopTiming.Update, cancellationToken);
    }

    // Runs a body with the unobserved-exception handler attached, handing the collected list to the
    // body so assertions see the live list (not the previous run's one).
    static void WithUnobservedHandler(Action<System.Collections.Generic.List<Exception>> body)
    {
        var seen = new System.Collections.Generic.List<Exception>();
        Action<Exception> handler = ex => seen.Add(ex);
        NextTaskScheduler.UnobservedTaskException += handler;
        try
        {
            body(seen);
        }
        finally
        {
            NextTaskScheduler.UnobservedTaskException -= handler;
        }
    }

    static int RunForget()
    {
        // 22. Forget() takes over a still-pending task: it stays pending until the task finishes, then
        // the fault is routed to UnobservedTaskException on the player loop instead of at GC time.
        WithUnobservedHandler(seen =>
        {
            var task = FaultsAfterOneFrame();
            task.Forget();
            Check(task.Status == NextTaskStatus.Pending, "forget does not consume a still-pending task synchronously");
            Check(seen.Count == 0, $"forget reports nothing before the task finishes (got {seen.Count})");

            HostLoop.Pump(8); // 1 frame to fault, 1 more to publish the queued exception
            Check(seen.Count == 1 && seen[0] is InvalidOperationException,
                $"forget publishes the fault on the player loop (got {seen.Count})");
            Check(NextTaskScheduler.PendingUnobservedCount == 0,
                "forget leaves no exception stuck in the publish queue");
        });

        // 23. Forget() on a task that already completed successfully consumes it without reporting.
        WithUnobservedHandler(seen =>
        {
            NextTask.FromResult(42).Forget();
            var src = AutoResetNextTaskCompletionSource<int>.Create();
            var pending = new NextTask<int>(src, src.Version);
            pending.Forget();
            src.TrySetResult(7);
            HostLoop.Pump(2);

            Check(seen.Count == 0, $"forget reports nothing for a successful task (got {seen.Count})");

            // the source was really consumed: a second Forget is a use-after-consume, like double await
            bool threw = false;
            try { pending.Forget(); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "forget after consumption is rejected like a double await");
        });

        // 24. Forget() on an already-canceled task stays quiet: OperationCanceledException is filtered
        // unless NextTaskScheduler.PropagateOperationCanceledException is turned on.
        WithUnobservedHandler(seen =>
        {
            var canceled = NextTask.FromCanceled(new CancellationToken(canceled: true));
            canceled.Forget();
            HostLoop.Pump(2);
            Check(seen.Count == 0, $"forget filters OperationCanceledException by default (got {seen.Count})");
        });

        return failures;
    }
}
