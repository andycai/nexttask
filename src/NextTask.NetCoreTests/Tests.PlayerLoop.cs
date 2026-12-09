// Player-loop ownership regressions: `runners != null` is not proof that the injected runners are
// still in the loop. Leaving play mode, or a third party replacing the loop with a default tree,
// detaches every runner the library holds; tasks created afterwards were queued into objects nobody
// pumped and stayed Pending forever, with no error anywhere.
#pragma warning disable CS1591

using System;
using System.Threading;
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

        // 72b. A loop that cannot carry our runners at all (custom/trimmed tree without the standard
        //      headers) must be reported, not thrown at: EnsureInstalled is called from Init(), so an
        //      exception here lands in a runtime-init callback. It also must not create runners on the
        //      way out, otherwise AddAction silently accepts work nobody will pump — the very failure
        //      this API repairs.
        {
            var original = PlayerLoop.GetCurrentPlayerLoop();
            try
            {
                var custom = PlayerLoop.CreateDefault();
                custom.subSystemList = new[] { custom.subSystemList[0] }; // keep Initialization only
                PlayerLoop.SetPlayerLoop(custom);

                EnsureInstalledThrew = false;
                bool repaired;
                try { repaired = PlayerLoopHelper.EnsureInstalled(); }
                catch (Exception) { EnsureInstalledThrew = true; repaired = true; }

                Check(!EnsureInstalledThrew,
                    "loop ownership: an unrepairable loop is reported, not thrown at");
                Check(!repaired, "loop ownership: an unrepairable loop reports false");
                Check(PlayerLoopHelper.LastUnrepairableHeader == typeof(UnityEngine.PlayerLoop.Update),
                    $"loop ownership: the missing header is named (got {PlayerLoopHelper.LastUnrepairableHeader?.Name ?? "none"})");
                Check(!PlayerLoopHelper.IsInstalled,
                    "loop ownership: a failed repair does not claim to be installed");

                // The decisive assertion: the healthy loop is still recognized afterwards. If the failed
                // attempt had created runners early, the library would consider itself installed while
                // the loop carried nothing.
                PlayerLoop.SetPlayerLoop(original);
                Check(PlayerLoopHelper.IsInstalled,
                    "loop ownership: restoring the healthy loop is recognized after an unrepairable attempt");
                Check(!PlayerLoopHelper.EnsureInstalled(),
                    "loop ownership: the restored loop needs no repair");
                var after = NextTask.DelayFrame(1);
                HostLoop.Pump(2);
                Check(after.Status == NextTaskStatus.Succeeded,
                    $"loop ownership: tasks run again after the recovered repair (got {after.Status})");
                after.GetAwaiter().GetResult();
            }
            finally
            {
                PlayerLoop.SetPlayerLoop(original);
                PlayerLoopHelper.EnsureInstalled();
            }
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

    static bool EnsureInstalledThrew;

    /// <summary>
    /// A statistics snapshot has to be one instant's numbers.
    ///
    /// Every counter of a timing is now read under the lock its writer holds (TotalAdded with
    /// Interlocked.Read, since it is written from the producer's thread), so the fields of one snapshot
    /// cannot come from two different runs. This keeps exactly one item queued for Update, so every run
    /// carries one item and TotalRuns and TotalItemsRun move together: a snapshot that mixes two runs
    /// cannot keep both deltas equal. The sampler runs on its own thread, so it really can observe a run
    /// in progress.
    ///
    /// Not falsifiable on a 64-bit host by design: there a long read is atomic, and the old read side
    /// happened to touch PendingCount — the same lock the update holds — before the counters, so the only
    /// window left was a few instructions wide. The tearing it removes is a 32-bit/IL2CPP failure.
    /// </summary>
    static int RunStatisticsSnapshot()
    {
        var wasTracking = PlayerLoopHelper.TrackStatistics;
        PlayerLoopHelper.TrackStatistics = true;
        try
        {
            // Warm up: the counters and any leftover queue items belong to earlier scenarios.
            HostLoop.Pump(5);

            var stop = 0;
            Action requeue = null;
            requeue = () =>
            {
                if (Volatile.Read(ref stop) == 0)
                {
                    PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, requeue);
                }
            };
            PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, requeue);
            HostLoop.Pump(1);

            const int frames = 3000;
            var before = PlayerLoopHelper.GetStatistics()[(int)PlayerLoopTiming.Update];

            var samples = 0;
            var mismatched = 0;
            var impossible = 0;
            var firstBad = string.Empty;
            using (var samplerReady = new ManualResetEventSlim())
            {
                var sampler = new Thread(() =>
                {
                    samplerReady.Set();
                    while (Volatile.Read(ref stop) == 0)
                    {
                        var update = PlayerLoopHelper.GetStatistics()[(int)PlayerLoopTiming.Update];
                        var runsDelta = update.TotalRuns - before.TotalRuns;
                        var itemsDelta = update.TotalItemsRun - before.TotalItemsRun;
                        if (runsDelta != itemsDelta)
                        {
                            mismatched++;
                            if (firstBad.Length == 0) firstBad = $"runs+{runsDelta} itemsRun+{itemsDelta}";
                        }
                        // The peak of a single run can never exceed the sum over all runs.
                        if (update.PeakItemsInRun > update.TotalItemsRun) impossible++;
                        samples++;
                    }
                });

                try
                {
                    // Wait for the sampler to be running before pumping: thread start can otherwise land
                    // after the whole pump loop, and the scenario would sample nothing.
                    sampler.Start();
                    samplerReady.Wait();

                    // Sample while the loop is running. Kept as a guard rather than a reproduction: on a
                    // 64-bit host the old read side cannot be caught out, because it read PendingCount
                    // first and that read takes the same lock the update holds. The tearing the fix removes
                    // shows up on 32-bit/IL2CPP, where a long read is two words.
                    for (var i = 0; i < frames; i++) HostLoop.Pump(1);
                }
                finally
                {
                    Volatile.Write(ref stop, 1);
                    sampler.Join();
                    HostLoop.Pump(2);
                }
            }

            var after = PlayerLoopHelper.GetStatistics()[(int)PlayerLoopTiming.Update];
            Check(samples >= 100, $"statistics snapshot: the sampler ran ({samples} samples)");
            Check(mismatched == 0,
                $"statistics snapshot: both totals move together ({mismatched}/{samples} samples disagreed"
                + (firstBad.Length == 0 ? ")" : $", first: {firstBad})"));
            Check(impossible == 0,
                $"statistics snapshot: no sample was internally impossible ({impossible}/{samples})");
            Check(after.TotalRuns - before.TotalRuns >= frames,
                $"statistics snapshot: the sampling observed the loop (TotalRuns +{after.TotalRuns - before.TotalRuns} over {frames} pumps)");
            Check(after.TotalItemsRun > before.TotalItemsRun && after.PeakItemsInRun > 0,
                $"statistics snapshot: the counters advanced (itemsRun +{after.TotalItemsRun - before.TotalItemsRun}, peak {after.PeakItemsInRun})");
        }
        finally
        {
            PlayerLoopHelper.TrackStatistics = wasTracking;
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

    /// <summary>
    /// Fresh-process probe for the state a failed repair may leave behind. It has to run in its own
    /// process: in the shared suite `runners` is already populated by the time any test runs, so a
    /// regression that creates runners before validating the loop is invisible there. Here `runners`
    /// starts null, which is exactly the startup situation.
    ///
    /// The contract: a loop this library cannot inject into must leave NO runner state, so creating a
    /// task afterwards still fails loudly instead of queueing into objects nobody pumps.
    /// </summary>
    internal static int RunLoopRepairProbe()
    {
        var failures = 0;
        void Expect(bool condition, string what)
        {
            Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  looprepair: {what}");
            if (!condition) failures++;
        }

        // 1. A loop with no standard header at all (trimmed/custom tree).
        var defaultLoop = PlayerLoop.CreateDefault();
        var headerless = defaultLoop;
        headerless.subSystemList = new[] { defaultLoop.subSystemList[0] };
        PlayerLoop.SetPlayerLoop(headerless);

        var threw = false;
        var repaired = false;
        try { repaired = PlayerLoopHelper.EnsureInstalled(); }
        catch (Exception ex) { threw = true; Console.WriteLine($"       unexpected throw: {ex.GetType().Name}"); }

        Expect(!threw, "an unrepairable loop does not throw");
        Expect(!repaired, "an unrepairable loop reports false");
        Expect(PlayerLoopHelper.LastUnrepairableHeader == typeof(UnityEngine.PlayerLoop.Update),
            "the missing header is named");
        Expect(!PlayerLoopHelper.IsInstalled, "a failed repair does not claim to be installed");
        Expect(ThrowsNotInitialized(), "no runner state was left behind (task creation still fails loudly)");

        // 2. The nastier shape: the first header exists and the second one does not. This is what makes
        //    "create runners while inserting" dangerous — Update succeeds, FixedUpdate aborts.
        var partial = defaultLoop;
        var kept = new System.Collections.Generic.List<PlayerLoopSystem>();
        foreach (var header in defaultLoop.subSystemList)
        {
            if (header.type == typeof(UnityEngine.PlayerLoop.Update) ||
                header.type == typeof(UnityEngine.PlayerLoop.Initialization))
            {
                kept.Add(header);
            }
        }
        partial.subSystemList = kept.ToArray();
        PlayerLoop.SetPlayerLoop(partial);

        threw = false;
        repaired = false;
        try { repaired = PlayerLoopHelper.EnsureInstalled(); }
        catch (Exception ex) { threw = true; Console.WriteLine($"       unexpected throw: {ex.GetType().Name}"); }

        Expect(!threw, "a partially standard loop does not throw");
        Expect(!repaired, "a partially standard loop reports false");
        Expect(PlayerLoopHelper.LastUnrepairableHeader == typeof(UnityEngine.PlayerLoop.FixedUpdate),
            "the missing FixedUpdate header is named");
        Expect(ThrowsNotInitialized(), "the partial loop left no runner state behind");

        // 2b. Initialize is public API, so its own atomicity is tested directly - not via the
        //     EnsureInstalled pre-check. A caller passing a loop without the standard headers must get
        //     an exception AND no runner state: if the runners were created first, AddAction would
        //     accept work into objects the rejected loop never pumps.
        var direct = defaultLoop;
        direct.subSystemList = new[] { defaultLoop.subSystemList[0] };
        var initializeThrew = false;
        try { PlayerLoopHelper.Initialize(ref direct); }
        catch (Exception ex)
        {
            initializeThrew = ex is InvalidOperationException;
            Console.WriteLine($"       Initialize rejected the loop: {ex.GetType().Name}");
        }
        Expect(initializeThrew, "Initialize rejects a loop without the standard headers");
        Expect(ThrowsNotInitialized(), "a rejected Initialize left no runner state behind");

        // 2c. The remaining atomicity hole: every header is present, but Unity itself rejects the loop
        //     (SetPlayerLoop throws). Runner instances must not become visible before that call
        //     succeeds, otherwise AddAction accepts work into a runner the engine never pumps.
        var rejected = defaultLoop;
        UnityEngine.LowLevel.PlayerLoop.setPlayerLoopHook = _ => throw new ArgumentException("engine rejected the loop");
        var setThrew = false;
        try
        {
            try { PlayerLoopHelper.Initialize(ref rejected); }
            catch (Exception ex) { setThrew = ex is ArgumentException; Console.WriteLine($"       Initialize surfaced: {ex.GetType().Name}"); }
        }
        finally
        {
            UnityEngine.LowLevel.PlayerLoop.setPlayerLoopHook = null;
        }
        Expect(setThrew, "a rejected SetPlayerLoop is surfaced to the caller");
        Expect(ThrowsNotInitialized(), "a rejected SetPlayerLoop left no runner state behind");

        // 2d. An exception published while there is no loop to drain on must be flushed by the repair.
        //     This only reproduces in a fresh process: once `runners` exists, AddContinuation succeeds
        //     even on a detached loop, so the item waits in a runner that the repair later re-attaches.
        var delivered = new System.Collections.Generic.List<Exception>();
        Action<Exception> handler = ex => delivered.Add(ex);
        NextTaskScheduler.UnobservedTaskException += handler;
        try
        {
            NextTaskScheduler.PublishUnobservedForTest(new ApplicationException("queued before any loop"));
            HostLoop.Pump(2);
            Expect(delivered.Count == 0, "a publish made before initialization is not delivered yet");

            PlayerLoop.SetPlayerLoop(defaultLoop);
            Expect(PlayerLoopHelper.EnsureInstalled(), "the repair runs after the stranded publish");
            HostLoop.Pump(2);
            Expect(delivered.Count == 1,
                $"the repair flushes the stranded exception (got {delivered.Count})");
        }
        finally
        {
            NextTaskScheduler.UnobservedTaskException -= handler;
        }

        // 3. Recovery still works from the same process once a usable loop is back.
        PlayerLoop.SetPlayerLoop(defaultLoop);
        Expect(PlayerLoopHelper.EnsureInstalled(), "a usable loop is repaired after the failed attempts");
        Expect(PlayerLoopHelper.IsInstalled, "the repaired loop is reported installed");
        Expect(PlayerLoopHelper.LastUnrepairableHeader == null, "the failure marker is cleared by a repair");
        var task = NextTask.DelayFrame(1);
        HostLoop.Pump(2);
        Expect(task.Status == NextTaskStatus.Succeeded, "tasks run after the repair");
        if (task.Status == NextTaskStatus.Succeeded) task.GetAwaiter().GetResult();

        return failures;
    }

    // 4. A promise whose driver throws must not be dropped by the runner: a dropped item is an
    //    await that never returns, and nothing in the API surfaces it. The base class owns the
    //    terminal state so a subclass cannot leave a task pending by forgetting a try/catch.
    static void RunLoopContracts()
    {
        {
            var source = ThrowingPromise.Create(PlayerLoopTiming.Update, out var token);
            var task = new NextTask(source, token);
            Check(task.Status == NextTaskStatus.Pending, "loop contracts: the promise has not moved yet");

            HostLoop.Pump(1);
            Check(task.Status == NextTaskStatus.Faulted,
                $"loop contracts: a throwing driver faults the task instead of stranding it (got {task.Status})");

            Exception caught = null;
            try { task.GetAwaiter().GetResult(); } catch (Exception ex) { caught = ex; }
            Check(caught is ApplicationException,
                $"loop contracts: the thrown exception reaches the awaiter (got {caught?.GetType().Name})");
        }

        // 5. The runner names the offending item and keeps serving the queue.
#if NEXTTASK_TASK_TRACKING
        Skip("loop contracts: runner isolates a throwing item — tracking builds deliberately rethrow");
#else
        {
            HostLoop.Pump(1); // settle
            var before = PlayerLoopHelper.LoopItemFailureCount;

            PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, new ThrowingLoopItem());
            var neighbour = NextTask.NextFrame();
            HostLoop.Pump(2);

            Check(PlayerLoopHelper.LoopItemFailureCount == before + 1,
                $"loop contracts: the failure is counted once (got {PlayerLoopHelper.LoopItemFailureCount - before})");
            Check(PlayerLoopHelper.LastLoopItemFailureItem != null &&
                  PlayerLoopHelper.LastLoopItemFailureItem.Contains(nameof(ThrowingLoopItem)),
                $"loop contracts: the dropped item is named (got {PlayerLoopHelper.LastLoopItemFailureItem ?? "none"})");
            Check(neighbour.Status == NextTaskStatus.Succeeded,
                $"loop contracts: a throwing item does not stop the runner (got {neighbour.Status})");
            RunUntilComplete(neighbour);
        }

        // 6. A continuation is no longer wrapped, so its failure must still be counted and named.
        {
            HostLoop.Pump(1); // settle
            var before = PlayerLoopHelper.LoopItemFailureCount;

            PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update,
                () => throw new InvalidOperationException("continuation boom"));
            var neighbour = NextTask.NextFrame();
            HostLoop.Pump(2);

            Check(PlayerLoopHelper.LoopItemFailureCount == before + 1,
                $"loop contracts: a throwing continuation is counted once (got {PlayerLoopHelper.LoopItemFailureCount - before})");
            Check(PlayerLoopHelper.LastLoopItemFailureItem == "continuation",
                $"loop contracts: a throwing continuation is named (got {PlayerLoopHelper.LastLoopItemFailureItem ?? "none"})");
            Check(neighbour.Status == NextTaskStatus.Succeeded,
                $"loop contracts: a throwing continuation does not stop the runner (got {neighbour.Status})");
            RunUntilComplete(neighbour);
        }
#endif
    }

    /// <summary>A promise that violates the "never leave the task pending" contract on purpose.</summary>
    sealed class ThrowingPromise : LoopPromise<ThrowingPromise, AsyncUnit>
    {
        public ThrowingPromise() { }

        public static INextTaskSource Create(PlayerLoopTiming timing, out int token)
        {
            var result = Rent();
            PlayerLoopHelper.AddAction(timing, result);
            token = result.core.Version;
            return result;
        }

        protected override bool MoveNextCore() => throw new ApplicationException("driver boom");

        protected override void ResetState() => cancellationToken = default;
    }

    /// <summary>A loop item outside the promise contract that throws every tick.</summary>
    sealed class ThrowingLoopItem : IPlayerLoopItem
    {
        public bool MoveNext() => throw new ApplicationException("item boom");
    }

    /// <summary>A loop item that records how it left the runner, and can throw or ask for another tick.</summary>
    sealed class CountingLoopItem : IPlayerLoopItem, IPlayerLoopItemDropped
    {
        public int Moved;
        public int Dropped;
        public int KeepFor;
        public bool Fail;
        /// <summary>Runs right before the failure, i.e. while the run is still in flight.</summary>
        public Action BeforeFail;

        public bool MoveNext()
        {
            Moved++;
            if (Fail)
            {
                BeforeFail?.Invoke();
                throw new ApplicationException("item boom");
            }
            return Moved <= KeepFor;
        }

        public void OnLoopDropped() => Dropped++;
    }

    /// <summary>
    /// A run that aborts must still account for everything it owned.
    ///
    /// The runner only rethrows in the tracking build (that is how a stranded task fails the test run), so
    /// this scenario lives there. The abort used to release `running` and nothing else: the items after the
    /// throw stayed in runItems (their pooled wrappers never returned), the items that had asked for another
    /// tick died with the run, and work enqueued while the run was in flight stayed in waitQueue.
    /// </summary>
    static int RunLoopAbortCleanup()
    {
#if NEXTTASK_TASK_TRACKING
        var survivor = new CountingLoopItem { KeepFor = 1 };
        var unrun = new CountingLoopItem();
        var thrower = new CountingLoopItem { Fail = true };
        var ranBehindTheThrow = false;

        PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, survivor);
        PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, thrower);
        PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, unrun);
        // A queued continuation must survive a teardown of the run that owns it.
        // A continuation now rides in its queue slot, not in a pooled wrapper: queueing must not rent.
        var pooledBefore = TaskPool.PooledCount;
        PlayerLoopHelper.AddContinuation(PlayerLoopTiming.Update, () => ranBehindTheThrow = true);

        var threw = false;
        try { HostLoop.Pump(1); }
        catch (Exception ex) { threw = ex is ApplicationException; }

        Check(threw, "loop abort: the tracking build surfaced the throwing item");
        Check(survivor.Moved == 1 && thrower.Moved == 1,
            $"loop abort: the items before the throw ran (survivor {survivor.Moved}, thrower {thrower.Moved})");
        Check(unrun.Moved == 0 && unrun.Dropped == 1,
            $"loop abort: the item after the throw was dropped through OnLoopDropped (moved {unrun.Moved}, dropped {unrun.Dropped})");
        Check(ranBehindTheThrow, "loop abort: a dropped continuation still runs instead of being stranded");

        var pooledAfter = TaskPool.PooledCount;
        Check(pooledAfter == pooledBefore,
            $"loop abort: a continuation rents nothing from the pool (pool {pooledBefore} -> {pooledAfter})");

        // The survivor asked for another tick before the throw; it must come back on the next pump.
        HostLoop.Pump(1);
        Check(survivor.Moved == 2,
            $"loop abort: the survivor was re-queued instead of dying with the run (moved {survivor.Moved})");

        // Work enqueued while the failed run is in flight lands in waitQueue, which only a successful run
        // drains by itself. It must be visible on the next pump, not two pumps later.
        var enqueuedDuringTheRun = false;
        PlayerLoopHelper.AddAction(PlayerLoopTiming.Update, new CountingLoopItem
        {
            Fail = true,
            BeforeFail = () => PlayerLoopHelper.AddContinuation(
                PlayerLoopTiming.Update, () => enqueuedDuringTheRun = true)
        });
        try { HostLoop.Pump(1); } catch (ApplicationException) { }
        HostLoop.Pump(1);

        Check(enqueuedDuringTheRun, "loop abort: work enqueued during the failed run is not stranded in waitQueue");

        // The loop itself is still usable: the failure did not leave it permanently "running".
        var after = NextTask.NextFrame();
        HostLoop.Pump(2);
        Check(after.Status == NextTaskStatus.Succeeded,
            $"loop abort: the runner still serves work after the abort (got {after.Status})");
        // Consume it, don't just poll it: an unconsumed promise keeps its tracker entry until the
        // instance is collected, so polling the status left this scenario's verdict up to GC timing.
        RunUntilComplete(after).GetAwaiter().GetResult();

        CheckTrackerDrained("loop abort: nothing stayed tracked");
#else
        Skip("loop abort: the runner only rethrows in the NEXTTASK_TASK_TRACKING build");
#endif
        return failures;
    }

    /// <summary>Creating a task must still fail loudly when the library has no usable loop.</summary>
    static bool ThrowsNotInitialized()
    {
        try
        {
            NextTask.Delay(1);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message.Contains("not initialized");
        }
        catch
        {
            return false;
        }
    }
}
