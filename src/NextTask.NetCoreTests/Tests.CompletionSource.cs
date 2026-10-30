// The multi-consumer completion source: the shape a callback-based producer needs. Split out of
// Tests.cs so the contract it owns (and the difference from AutoResetNextTaskCompletionSource) stays
// readable in one place.
#pragma warning disable CS1591

using System;
using System.Threading;
using Next.Tasks;

static partial class Tests
{
    static async NextTask<int> AwaitSourceLater(NextTaskCompletionSource<int> source)
    {
        return await source.Task;
    }

    static async NextTask AwaitThenNotify(NextTask<int> task, Action onDone)
    {
        await task;
        onDone();
    }

    static void RunCompletionSource()
    {
        MarkTrackerBaseline();

        // 1. Idempotent completion: the first setter wins, every later one reports "no".
        {
            var source = new NextTaskCompletionSource<int>();
            Check(source.TrySetResult(1), "completion source: first TrySetResult wins");
            Check(!source.TrySetResult(2), "completion source: second TrySetResult returns false");
            Check(!source.TrySetException(new InvalidOperationException("late")),
                "completion source: TrySetException after result returns false");
            Check(!source.TrySetCanceled(), "completion source: TrySetCanceled after result returns false");
            Check(source.Task.GetAwaiter().GetResult() == 1,
                "completion source: the winning result is what the task delivers");

            var plain = new NextTaskCompletionSource();
            Check(plain.TrySetResult(), "completion source: void TrySetResult wins");
            Check(!plain.TrySetResult(), "completion source: void double TrySetResult returns false");
            Check(plain.Task.Status == NextTaskStatus.Succeeded,
                "completion source: void source reports Succeeded before being awaited");
            plain.Task.GetAwaiter().GetResult();
        }

        // 2. Multiple consumers: this is the whole reason the type exists. Every task handed out before
        //    completion sees the same result, and Status stays readable afterwards.
        {
            var source = new NextTaskCompletionSource<int>();
            var first = source.Task;
            var second = source.Task;
            Check(source.TrySetResult(42), "completion source: multi-consumer completes");
            Check(first.GetAwaiter().GetResult() == 42, "completion source: first consumer gets the value");
            Check(second.GetAwaiter().GetResult() == 42, "completion source: second consumer gets the value");
            Check(source.Status == NextTaskStatus.Succeeded,
                "completion source: status survives both consumers");
            Check(source.Task.GetAwaiter().GetResult() == 42,
                "completion source: a task taken after completion also reads the value");
        }

        // 3. Pending contract: awaiting before completion must not throw, and GetResult on a pending
        //    source must throw the documented message rather than return default.
        {
            var source = new NextTaskCompletionSource<int>();
            Check(source.Status == NextTaskStatus.Pending, "completion source: reports Pending before completion");
            var thrown = false;
            try
            {
                source.Task.GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                thrown = true;
            }
            Check(thrown, "completion source: GetResult on a pending source throws");

            var ran = false;
            AwaitThenNotify(source.Task, () => ran = true).Forget();
            HostLoop.Pump(2);
            Check(!ran, "completion source: awaiting before completion does not resume early");
            source.TrySetResult(7);
            HostLoop.Pump(2);
            Check(ran, "completion source: awaited-after-completion continuation runs");
        }

        // 4. Fault: every consumer gets the same exception, and Status is Faulted (not Canceled).
        {
            var source = new NextTaskCompletionSource<int>();
            var first = source.Task;
            var boom = new ApplicationException("boom");
            Check(source.TrySetException(boom), "completion source: TrySetException wins");
            Check(source.Status == NextTaskStatus.Faulted, "completion source: reports Faulted");

            var firstError = CaptureFailure(() => first.GetAwaiter().GetResult());
            Check(ReferenceEquals(firstError, boom), "completion source: first consumer sees the same exception");
            var secondError = CaptureFailure(() => source.Task.GetAwaiter().GetResult());
            Check(ReferenceEquals(secondError, boom), "completion source: later consumer sees the same exception");
        }

        // 5. OperationCanceledException handed to TrySetException is a cancellation, not a fault — the
        //    same rule NextTask.FromException applies, so a producer cannot express "canceled" two ways.
        {
            var source = new NextTaskCompletionSource<int>();
            using var cts = new CancellationTokenSource();
            Check(source.TrySetException(new OperationCanceledException(cts.Token)),
                "completion source: OCE argument is accepted");
            Check(source.Status == NextTaskStatus.Canceled,
                "completion source: OCE argument completes as Canceled");
            var error = CaptureFailure(() => source.Task.GetAwaiter().GetResult());
            Check(error is OperationCanceledException oce && oce.CancellationToken == cts.Token,
                "completion source: the OCE carries the producer's token");
        }

        // 6. TrySetException(null) is a caller bug, and says so instead of completing Faulted with null.
        {
            var source = new NextTaskCompletionSource();
            var thrown = false;
            try
            {
                source.TrySetException(null);
            }
            catch (ArgumentNullException)
            {
                thrown = true;
            }
            Check(thrown, "completion source: TrySetException(null) throws");
            Check(source.Status == NextTaskStatus.Pending,
                "completion source: a rejected TrySetException leaves the source pending");
        }

        // 7. Cancellation with a token.
        {
            var source = new NextTaskCompletionSource<int>();
            using var cts = new CancellationTokenSource();
            Check(source.TrySetCanceled(cts.Token), "completion source: TrySetCanceled wins");
            var error = CaptureFailure(() => source.Task.GetAwaiter().GetResult());
            Check(error is OperationCanceledException canceled && canceled.CancellationToken == cts.Token,
                "completion source: cancellation carries the token");
            Check(source.Status == NextTaskStatus.Canceled, "completion source: reports Canceled");
        }

        // 8. An abandoned fault is reported, not swallowed. Nothing else can make a "load that never
        //    finished because a callback threw" visible.
        {
            WithUnobservedHandler(seen =>
            {
                CreateAbandonedFault();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                // The report is queued and drained on the player loop, not published from the finalizer
                // thread, so the loop has to run before the handler sees it.
                HostLoop.Pump(2);
                var reported = seen.Exists(ex => ex is ApplicationException && ex.Message == "abandoned");
                Check(reported, "completion source: an abandoned fault is published");
            });
        }

        // 9. A consumed fault is NOT reported: the handler path and the await path are exclusive.
        {
            CreateConsumedFault();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            WithUnobservedHandler(seen =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                HostLoop.Pump(2);
                Check(!seen.Exists(ex => ex.Message == "consumed"),
                    "completion source: a consumed fault is not republished");
            });
        }

        // 10. Concurrent producer/consumer on a pool thread: registration and completion must not lose
        //     a continuation, and the result must never be read as the previous status.
        {
            for (var round = 0; round < 200; round++)
            {
                var source = new NextTaskCompletionSource<int>();
                var resumed = 0;
                var handle = System.Threading.Tasks.Task.Run(() =>
                {
                    AwaitThenNotify(source.Task, () => Interlocked.Increment(ref resumed)).Forget();
                    source.TrySetResult(round);
                });
                handle.GetAwaiter().GetResult();
                HostLoop.Pump(2);
                if (resumed != 1)
                {
                    Check(false, $"completion source: off-thread completion resumed {resumed} times (round {round})");
                    return;
                }
            }
            Check(true, "completion source: off-thread completion resumes exactly one continuation");
        }

        // 10b. A polling consumer on another thread must never observe a terminal status before the
        //      payload it describes. This is the regression guard for the ordering defect the review
        //      found: publishing the status first let a reader see Succeeded and still read default(T),
        //      or Faulted and read a null error (a NullReferenceException masking the real cause).
        //
        //      The sentinel is chosen so a torn read is visible: the producer writes values that are
        //      never 0 and never null, so any 0 or null a reader sees came from the gap.
        {
            const int Rounds = 20000;
            var tornValue = 0;
            var tornException = 0;
            var completedRounds = 0;

            for (var round = 1; round <= Rounds; round++)
            {
                var source = new NextTaskCompletionSource<string>();
                var faultRound = (round & 1) == 0;
                var producer = System.Threading.Tasks.Task.Run(() =>
                {
                    if (faultRound) source.TrySetException(new ApplicationException("boom-" + round));
                    else source.TrySetResult("value-" + round);
                });

                // Spin while the producer runs. Every observation of a terminal status must carry its
                // payload; a Pending / Claimed reading is fine (the producer has not published yet).
                while (!producer.IsCompleted)
                {
                    var status = source.Status;
                    if (status == NextTaskStatus.Succeeded)
                    {
                        var read = source.GetResult(0);
                        if (read == null || !read.StartsWith("value-", StringComparison.Ordinal)) tornValue++;
                    }
                    else if (status == NextTaskStatus.Faulted)
                    {
                        try { source.GetResult(0); }
                        catch (NullReferenceException) { tornException++; }
                        catch (ApplicationException) { /* the real exception: payload was there */ }
                    }
                }

                producer.GetAwaiter().GetResult();
                completedRounds++;
            }

            Check(tornValue == 0,
                $"completion source: a published result is never read as default ({tornValue} torn reads in {completedRounds} rounds)");
            Check(tornException == 0,
                $"completion source: a published fault always carries its exception ({tornException} null errors in {completedRounds} rounds)");
        }

        // 11. The pooled source and this one are not interchangeable, and the difference is asserted so a
        //     future "unify them" refactor has to break a test on purpose.
        {
            var pooled = AutoResetNextTaskCompletionSource<int>.Create();
            var pooledTask = new NextTask<int>(pooled, pooled.Version);
            pooled.TrySetResult(3);
            Check(pooledTask.GetAwaiter().GetResult() == 3, "completion source: pooled source still single-consume");
            Check(CaptureFailure(() => pooledTask.GetAwaiter().GetResult()) != null,
                "completion source: awaiting the pooled source twice throws");
        }

        CheckTrackerDrained("completion source scenarios drained");
    }

    static void CreateAbandonedFault()
    {
        var abandoned = new NextTaskCompletionSource<int>();
        abandoned.TrySetException(new ApplicationException("abandoned"));
    }

    // Same shape, but somebody awaits it: the failure is observed, so it must never reach the
    // unobserved channel a second time.
    static void CreateConsumedFault()
    {
        var consumed = new NextTaskCompletionSource<int>();
        consumed.TrySetException(new ApplicationException("consumed"));
        CaptureFailure(() => consumed.Task.GetAwaiter().GetResult());
    }

    static Exception CaptureFailure(Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex)
        {
            return ex;
        }
        return null;
    }
}
