// Deferral: a time-based wait whose deadline is still in the future costs nothing per frame.
// Without it the pump visits every parked waiter every frame to be told "not yet" -- 200k waits
// cost ~3 ms a frame in that loop. The runner sets such a batch aside and checks only its
// earliest deadline and its cancellation token until one of them can have become true.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;

static partial class Tests
{
    static int RunDeferral()
    {
        // D1. 50k waits sharing one token are not revisited while their deadline is far away, and a
        //     cancellation still reaches all of them on the next pump.
        {
            var wasTracking = PlayerLoopHelper.TrackStatistics;
            PlayerLoopHelper.TrackStatistics = true;
            try
            {
                using var cts = new CancellationTokenSource();
                var waits = new NextTask[50_000];
                for (var i = 0; i < waits.Length; i++)
                    waits[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime,
                        PlayerLoopTiming.Update, cts.Token);

                HostLoop.Pump(1); // the first tick polls every item once
                var before = PlayerLoopHelper.GetStatistics()[(int)PlayerLoopTiming.Update].TotalItemsRun;
                HostLoop.Pump(4);
                var delta = PlayerLoopHelper.GetStatistics()[(int)PlayerLoopTiming.Update].TotalItemsRun - before;
                Check(delta < 400,
                    $"deferral: 50k far-deadline waits are not revisited every pump (ran {delta} items over 4 pumps)");

                cts.Cancel();
                HostLoop.Pump(2);
                var pending = 0;
                foreach (var w in waits) if (w.Status == NextTaskStatus.Pending) pending++;
                Check(pending == 0, $"deferral: cancellation reaches every deferred wait (still {pending} pending)");
            }
            finally
            {
                PlayerLoopHelper.TrackStatistics = wasTracking;
            }
        }

        // D2. Deferring does not move the completion tick: 50 ms at 16 ms a frame completes on the
        //     fourth pump, exactly as an eagerly polled wait does.
        {
            using var cts = new CancellationTokenSource();
            var waits = new NextTask[500];
            for (var i = 0; i < waits.Length; i++)
                waits[i] = NextTask.Delay(TimeSpan.FromMilliseconds(50), DelayType.Realtime,
                    PlayerLoopTiming.Update, cts.Token);

            HostLoop.Pump(3);
            var early = 0;
            foreach (var w in waits) if (w.Status != NextTaskStatus.Pending) early++;
            Check(early == 0, $"deferral: a 50 ms wait is still pending after 48 ms (completed {early})");

            HostLoop.Pump(1);
            var late = 0;
            foreach (var w in waits) if (w.Status != NextTaskStatus.Pending) late++;
            Check(late == waits.Length, $"deferral: a 50 ms wait completes on the 64 ms frame (completed {late}/{waits.Length})");
        }

        // D3. Deferring one batch must not starve the rest of the queue: frame waits queued after
        //     the deferred batch still complete while it sits in the batch.
        {
            using var cts = new CancellationTokenSource();
            var slow = new NextTask[1_000];
            for (var i = 0; i < slow.Length; i++)
                slow[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime,
                    PlayerLoopTiming.Update, cts.Token);
            var frames = new NextTask[200];
            for (var i = 0; i < frames.Length; i++) frames[i] = NextTask.DelayFrame(1);

            HostLoop.Pump(2);
            var frameDone = 0;
            foreach (var f in frames) if (f.Status == NextTaskStatus.Succeeded) frameDone++;
            Check(frameDone == frames.Length, $"deferral: frame waits still run beside a deferred batch (got {frameDone}/{frames.Length})");

            cts.Cancel();
            HostLoop.Pump(2);
        }

        // D4. Two token groups degrade to the eager scan but stay correct: canceling one group
        //     completes only that group's waits.
        {
            using var a = new CancellationTokenSource();
            using var b = new CancellationTokenSource();
            var groupA = new NextTask[500];
            var groupB = new NextTask[500];
            for (var i = 0; i < 500; i++)
            {
                groupA[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime, PlayerLoopTiming.Update, a.Token);
                groupB[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime, PlayerLoopTiming.Update, b.Token);
            }

            HostLoop.Pump(2);
            a.Cancel();
            HostLoop.Pump(2);
            var pendingA = 0;
            foreach (var t in groupA) if (t.Status == NextTaskStatus.Pending) pendingA++;
            var pendingB = 0;
            foreach (var t in groupB) if (t.Status == NextTaskStatus.Pending) pendingB++;
            Check(pendingA == 0, $"deferral: group A wakes on its own token (still {pendingA} pending)");
            Check(pendingB == 500, $"deferral: group B is untouched by A's cancellation (pending {pendingB})");

            b.Cancel();
            HostLoop.Pump(2);
            pendingB = 0;
            foreach (var t in groupB) if (t.Status == NextTaskStatus.Pending) pendingB++;
            Check(pendingB == 0, $"deferral: group B wakes on its own token (still {pendingB} pending)");
        }

        // D5. Teardown drops the deferred batch too: Clear() is the only owner left of those items,
        //     and a loop left holding them would leak every pooled promise.
        {
            using var cts = new CancellationTokenSource();
            var waits = new NextTask[200];
            for (var i = 0; i < waits.Length; i++)
                waits[i] = NextTask.Delay(TimeSpan.FromHours(1), DelayType.Realtime,
                    PlayerLoopTiming.Update, cts.Token);

            HostLoop.Pump(2);
            var dropped = PlayerLoopHelper.ClearTiming(PlayerLoopTiming.Update);
            Check(dropped >= waits.Length, $"deferral: teardown drops the deferred batch (dropped {dropped})");

            var pending = 0;
            foreach (var w in waits) if (w.Status == NextTaskStatus.Pending) pending++;
            Check(pending == waits.Length, $"deferral: dropped waits stay pending (pending {pending})");
            HostLoop.Pump(2);
        }

        return failures;
    }
}
