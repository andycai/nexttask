// Player-loop ownership regressions: `runners != null` is not proof that the injected runners are
// still in the loop. Leaving play mode, or a third party replacing the loop with a default tree,
// detaches every runner the library holds; tasks created afterwards were queued into objects nobody
// pumped and stayed Pending forever, with no error anywhere.
#pragma warning disable CS1591

using System;
using Next.Tasks;
using UnityEngine.LowLevel;

static partial class Tests
{
    static int RunPlayerLoopOwnership()
    {
        // 70. The defect itself, and the fact that the work is not lost: a detached loop accepts the
        //     task, it stays Pending on its own, and it finishes once the loop is pumped again.
        {
            var original = PlayerLoop.GetCurrentPlayerLoop();
            NextTask detached;
            try
            {
                PlayerLoop.SetPlayerLoop(PlayerLoop.CreateDefault());
                detached = NextTask.DelayFrame(1);
                HostLoop.Pump(3);
                Check(detached.Status == NextTaskStatus.Pending,
                    $"loop ownership: a task queued into a detached runner never runs on its own (got {detached.Status})");
                Check(!PlayerLoopHelper.IsInstalled,
                    "loop ownership: the health check reports a loop the library is no longer in");
            }
            finally
            {
                PlayerLoop.SetPlayerLoop(original);
            }

            RunUntilComplete(detached);
            Check(detached.Status == NextTaskStatus.Succeeded,
                $"loop ownership: a task queued while detached runs once the loop is back (got {detached.Status})");
            detached.GetAwaiter().GetResult();
        }

        // 71. A healthy loop is reported healthy and EnsureInstalled does nothing.
        {
            Check(PlayerLoopHelper.IsInstalled, "loop ownership: the current loop is reported installed");
            Check(!PlayerLoopHelper.EnsureInstalled(),
                "loop ownership: EnsureInstalled does not reinstall a healthy loop");
            Check(PlayerLoopHelper.IsInstalled, "loop ownership: the loop stays installed after the no-op");
        }

        // 72. Recovery: after an external reset, EnsureInstalled re-attaches the same runners, so work
        //     queued before the reset survives and later work runs.
        {
            MarkTrackerBaseline();
            var original = PlayerLoop.GetCurrentPlayerLoop();
            NextTask queuedBefore;
            try
            {
                PlayerLoop.SetPlayerLoop(PlayerLoop.CreateDefault());
                queuedBefore = NextTask.DelayFrame(1);
                Check(!PlayerLoopHelper.IsInstalled, "loop ownership: reset precondition - the loop is detached");

                Check(PlayerLoopHelper.EnsureInstalled(),
                    "loop ownership: EnsureInstalled reports that it had to re-attach the runners");
                Check(PlayerLoopHelper.IsInstalled, "loop ownership: the loop is installed after the repair");
                Check(!PlayerLoopHelper.EnsureInstalled(),
                    "loop ownership: a second EnsureInstalled is a no-op");

                HostLoop.Pump(2);
                Check(queuedBefore.Status == NextTaskStatus.Succeeded,
                    $"loop ownership: work queued while detached survives the repair (got {queuedBefore.Status})");
                queuedBefore.GetAwaiter().GetResult();

                var createdAfter = NextTask.DelayFrame(1);
                HostLoop.Pump(2);
                Check(createdAfter.Status == NextTaskStatus.Succeeded,
                    $"loop ownership: tasks created after the repair run (got {createdAfter.Status})");
                createdAfter.GetAwaiter().GetResult();
            }
            finally
            {
                PlayerLoop.SetPlayerLoop(original);
                PlayerLoopHelper.EnsureInstalled();
            }
            CheckTrackerDrained("loop ownership: the repair leaves no tracker residue");
        }

        // 73. Timings are checked one by one: a partial third-party injection that keeps Update but
        //     drops PostLateUpdate is still a broken loop, and the diagnostic must name the missing one.
        {
            var original = PlayerLoop.GetCurrentPlayerLoop();
            var stripped = StripRunner(original, typeof(NextTaskLoopRunners.NextTaskLoopRunnerPostLateUpdate));
            try
            {
                PlayerLoop.SetPlayerLoop(stripped);
                Check(!PlayerLoopHelper.IsInstalled,
                    "loop ownership: one missing runner is enough to call the loop detached");
                Check(!PlayerLoopHelper.IsTimingInstalled(PlayerLoopTiming.PostLateUpdate),
                    "loop ownership: the removed timing is reported as missing");

                Check(PlayerLoopHelper.EnsureInstalled(), "loop ownership: a partial loop is repaired");
                Check(PlayerLoopHelper.IsTimingInstalled(PlayerLoopTiming.PostLateUpdate),
                    "loop ownership: the repaired timing is installed again");
                Check(PlayerLoopHelper.IsTimingInstalled(PlayerLoopTiming.Update),
                    "loop ownership: the untouched timings survive the repair");
            }
            finally
            {
                PlayerLoop.SetPlayerLoop(original);
                PlayerLoopHelper.EnsureInstalled();
            }
        }

        return failures;
    }

    /// <summary>Remove one runner system from a copy of the loop, keeping every other entry.</summary>
    static PlayerLoopSystem StripRunner(PlayerLoopSystem loop, Type runnerType)
    {
        var headers = loop.subSystemList;
        for (var i = 0; i < headers.Length; i++)
        {
            if (headers[i].subSystemList == null) continue;
            var kept = 0;
            var subs = new PlayerLoopSystem[headers[i].subSystemList.Length];
            foreach (var sub in headers[i].subSystemList)
            {
                if (sub.type == runnerType) continue;
                subs[kept++] = sub;
            }
            Array.Resize(ref subs, kept);
            headers[i].subSystemList = subs;
        }
        loop.subSystemList = headers;
        return loop;
    }
}
