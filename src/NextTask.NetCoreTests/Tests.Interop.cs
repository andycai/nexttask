// Interop helpers: Never() and ToCoroutine(). Everything here runs on the single-threaded
// HostLoop, so a coroutine is driven by calling MoveNext() and pumping one frame between yields.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;

static partial class Tests
{
    static int RunInterop()
    {
        // 36. Never() stays pending while the token is live and is canceled when it fires.
        {
            using var cts = new CancellationTokenSource();
            var task = NextTask.Never(cts.Token);
            HostLoop.Pump(5);
            Check(task.Status == NextTaskStatus.Pending, $"Never keeps waiting while the token is live (got {task.Status})");

            cts.Cancel();
            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Canceled, $"Never is canceled by its token (got {task.Status})");
            ConsumeCancelled(task);
        }

        // 37. Never() with an already-canceled token completes immediately.
        {
            var canceled = NextTask.Never(new CancellationToken(canceled: true));
            Check(canceled.Status == NextTaskStatus.Canceled, "Never with a canceled token is Canceled at once");
            ConsumeCancelled(canceled);
        }

        // 38. ToCoroutine() on a completed task finishes on the first MoveNext and consumes the task.
        {
            var coroutine = NextTask.FromResult(5).ToCoroutine();
            Check(!coroutine.MoveNext(), "ToCoroutine finishes immediately for a completed task");
        }

        // 39. ToCoroutine() yields until the task completes.
        {
            var task = NextTask.DelayFrame(2);
            var iterator = task.ToCoroutine();
            var yields = 0;
            while (iterator.MoveNext())
            {
                yields++;
                HostLoop.Pump(1);
            }
            // The loop ends only when the coroutine sees the completion, and consuming a pooled source
            // makes a later task.Status read invalid (use-after-consume), so the yield count is the proof.
            Check(yields > 0, "ToCoroutine yields while the task is pending, then finishes after completion");
        }

        // 40. A fault is rethrown from MoveNext so the coroutine host sees it.
        {
            var coroutine = NextTask.FromException<int>(new ApplicationException("coroutine boom")).ToCoroutine();
            Exception caught = null;
            try { coroutine.MoveNext(); }
            catch (Exception ex) { caught = ex; }
            Check(caught is ApplicationException && caught.Message == "coroutine boom",
                $"ToCoroutine rethrows the fault (got {caught?.GetType().Name})");
        }

        // 41. A fault that arrives after the first yield is rethrown from a later MoveNext.
        {
            var iterator = FaultsAfterOneFrame().ToCoroutine();
            Exception caught = null;
            try
            {
                while (iterator.MoveNext()) HostLoop.Pump(1);
            }
            catch (Exception ex) { caught = ex; }
            Check(caught is InvalidOperationException,
                $"ToCoroutine rethrows a later fault (got {caught?.GetType().Name})");
        }

        return failures;
    }
}
