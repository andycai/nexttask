// The stop/fault race in ToCoroutine. A coroutine host may dispose the enumerator (StopCoroutine)
// at any point relative to the continuation that delivers a fault; each of those windows is walked
// deterministically through NextTaskCoroutineSeam, so nothing here depends on timing luck.
#pragma warning disable CS1591

#if NEXTTASK_TESTING
using System;
using System.Collections;
using System.Collections.Generic;
using Next.Tasks;

static partial class Tests
{
    // Unity's StopCoroutine disposes the enumerator; the non-generic IEnumerator interface itself
    // has no Dispose, the iterator instance behind it does.
    static void Stop(IEnumerator enumerator) => ((IDisposable)enumerator).Dispose();

    static (NextTaskCompletionSource source, IEnumerator enumerator) PendingCoroutine()
    {
        var source = new NextTaskCompletionSource();
        return (source, source.Task.ToCoroutine());
    }

    static void RunCoroutineStopRace()
    {
        // 1. Baseline: no stop. The fault is rethrown where the coroutine resumes, and only there.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                Check(enumerator is IDisposable,
                    "ToCoroutine: the enumerator can be stopped the way a coroutine host stops it");
                Check(enumerator.MoveNext(), "ToCoroutine: a pending task parks the coroutine");
                source.TrySetException(new InvalidOperationException("baseline"));
                var thrown = false;
                try
                {
                    enumerator.MoveNext();
                }
                catch (InvalidOperationException)
                {
                    thrown = true;
                }

                Check(thrown, "ToCoroutine: a delivered fault is rethrown on resume");
                HostLoop.Pump(2);
                Check(published.Count == 0, "ToCoroutine: a delivered fault is not also published");
                Stop(enumerator);
                HostLoop.Pump(2);
                Check(published.Count == 0, "ToCoroutine: disposing after delivery publishes nothing");
            }
            finally
            {
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }

        // 2. Stop lands between the abandoned read and the claim. The stop's finally sees an empty
        //    slot, so the continuation must take the fault back and publish it.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                enumerator.MoveNext();
                NextTaskCoroutineSeam.BeforeClaim = () => Stop(enumerator);
                source.TrySetException(new InvalidOperationException("before claim"));
                HostLoop.Pump(2);
                Check(published.Count == 1,
                    $"ToCoroutine: a stop before the claim still publishes the fault once (got {published.Count})");
                Check(published.Count == 1 && published[0] is InvalidOperationException,
                    "ToCoroutine: the published fault is the original exception");
                Check(!enumerator.MoveNext(), "ToCoroutine: a disposed enumerator does not resume");
            }
            finally
            {
                NextTaskCoroutineSeam.BeforeClaim = null;
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }

        // 3. Stop lands after the claim but before the re-check. The stop's finally takes the slot, so
        //    the continuation must not publish a second time.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                enumerator.MoveNext();
                NextTaskCoroutineSeam.AfterClaim = () => Stop(enumerator);
                source.TrySetException(new InvalidOperationException("after claim"));
                HostLoop.Pump(2);
                Check(published.Count == 1,
                    $"ToCoroutine: a stop after the claim publishes exactly once (got {published.Count})");
            }
            finally
            {
                NextTaskCoroutineSeam.AfterClaim = null;
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }

        // 4. Stop lands after the delivery decision but before the completion flag: the coroutine's
        //    finally is the only side left, and it must publish.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                enumerator.MoveNext();
                NextTaskCoroutineSeam.BeforeDelivery = () => Stop(enumerator);
                source.TrySetException(new InvalidOperationException("before delivery"));
                HostLoop.Pump(2);
                Check(published.Count == 1,
                    $"ToCoroutine: a stop after the decision publishes exactly once (got {published.Count})");
            }
            finally
            {
                NextTaskCoroutineSeam.BeforeDelivery = null;
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }

        // 5. Stop after the task finished but before the coroutine resumed: nothing will rethrow to
        //    the host, so the stop's finally publishes.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                enumerator.MoveNext();
                source.TrySetException(new InvalidOperationException("stopped late"));
                HostLoop.Pump(2);
                Check(published.Count == 0, "ToCoroutine: a pending delivery publishes nothing yet");
                Stop(enumerator);
                HostLoop.Pump(2);
                Check(published.Count == 1,
                    $"ToCoroutine: a stop before the resume publishes the fault once (got {published.Count})");
                Check(!enumerator.MoveNext(), "ToCoroutine: a stopped coroutine never rethrows");
            }
            finally
            {
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }

        // 6. Cancellation is not a fault: even with the stop landing first, nothing is published.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                enumerator.MoveNext();
                NextTaskCoroutineSeam.BeforeClaim = () => Stop(enumerator);
                source.TrySetCanceled();
                HostLoop.Pump(2);
                Check(published.Count == 0, "ToCoroutine: a stopped canceled task publishes nothing");
            }
            finally
            {
                NextTaskCoroutineSeam.BeforeClaim = null;
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }

        // 7. A throwing hook cannot corrupt the delivery: the seam swallows it, the fault still lands.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                enumerator.MoveNext();
                NextTaskCoroutineSeam.BeforeClaim = () => throw new ApplicationException("hook");
                source.TrySetException(new InvalidOperationException("hook survived"));
                var thrown = false;
                try
                {
                    enumerator.MoveNext();
                }
                catch (InvalidOperationException)
                {
                    thrown = true;
                }

                HostLoop.Pump(2);
                Check(thrown, "ToCoroutine: a throwing seam hook does not change the delivery path");
                Check(published.Count == 0, "ToCoroutine: a throwing hook publishes nothing");
            }
            finally
            {
                NextTaskCoroutineSeam.BeforeClaim = null;
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }

        // 8. Double dispose is harmless and publishes at most the one fault.
        {
            var (source, enumerator) = PendingCoroutine();
            var published = new List<Exception>();
            Action<Exception> handler = published.Add;
            NextTaskScheduler.UnobservedTaskException += handler;
            try
            {
                enumerator.MoveNext();
                source.TrySetException(new InvalidOperationException("double dispose"));
                Stop(enumerator);
                Stop(enumerator);
                HostLoop.Pump(2);
                Check(published.Count == 1,
                    $"ToCoroutine: disposing twice publishes the fault once (got {published.Count})");
            }
            finally
            {
                NextTaskScheduler.UnobservedTaskException -= handler;
            }
        }
    }
}
#endif
