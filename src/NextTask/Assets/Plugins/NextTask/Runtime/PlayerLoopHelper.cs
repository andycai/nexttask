#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
#if !NEXTTASK_NETCORE
using UnityEngine;
using UnityEngine.LowLevel;
using PlayerLoopType = UnityEngine.PlayerLoop;
#endif

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace Next.Tasks
{
    public enum PlayerLoopTiming
    {
        Update = 0,
        FixedUpdate = 1,
        PostLateUpdate = 2,
        LastPostLateUpdate = 3
    }

    public interface IPlayerLoopItem
    {
        bool MoveNext();
    }

    /// <summary>
    /// Optional hook for an item removed by a teardown (a runner Clear) instead of by MoveNext. A
    /// promise whose pool return was deferred needs it, otherwise the instance leaves the pool.
    /// </summary>
    internal interface IPlayerLoopItemDropped
    {
        void OnLoopDropped();
    }

    /// <summary>
    /// An item that can prove, after it has been polled, that polling it again before `notBefore` is a
    /// no-op: a time-based wait whose deadline is still ahead. The runner keeps such items in a batch it
    /// does not visit and re-checks only the batch's earliest deadline and cancellation token, so N
    /// parked waits cost one clock read a frame instead of N. Items that cannot answer, or that use
    /// different clocks or tokens, are scanned eagerly exactly as before.
    /// </summary>
    internal interface IDeferredPollItem
    {
        bool TryGetDeferral(out double notBefore, out DelayType clock);
        CancellationToken DeferralToken { get; }
    }

    public static class NextTaskLoopRunners
    {
        public struct NextTaskLoopRunnerUpdate { };
        public struct NextTaskLoopRunnerYieldUpdate { };
        public struct NextTaskLoopRunnerFixedUpdate { };
        public struct NextTaskLoopRunnerYieldFixedUpdate { };
        public struct NextTaskLoopRunnerPostLateUpdate { };
        public struct NextTaskLoopRunnerYieldPostLateUpdate { };
        public struct NextTaskLoopRunnerLastPostLateUpdate { };
        public struct NextTaskLoopRunnerLastYieldPostLateUpdate { };
    }

    // Main-thread work queue for a single PlayerLoopTiming. User code (MoveNext) never executes
    // while a lock is held: the pending array is swapped with a runner-owned array first, so a
    // continuation that enqueues more work cannot block on, or re-enter, the loop it is running in.
    // One queue slot: either a pooled loop item (a promise, an awaiter's signal node) or a bare
    // continuation Action. Continuations used to be wrapped in a pooled ContinuationAction, which
    // charged two pool round-trips per await to wrap a call that costs 1.5ns — measured at 27-32ns,
    // i.e. the whole per-item cost of a dispatched continuation. The wrapper is gone: the slot holds
    // the Action itself, the same single queue and the same frame order as before.
    internal struct LoopSlot
    {
        public IPlayerLoopItem Item;
        public Action Continuation;

        public string Describe() => Item != null
            ? Item.GetType().FullName + " (" + Item.GetType().Name + ")"
            : "continuation";
    }

    internal sealed class PlayerLoopRunner
    {
        const int InitialSize = 16;

        readonly PlayerLoopTiming timing;

        // One gate owns every structure below: the pending array, the deferred queue and the
        // run-in-progress flag. It is never held while user code runs — RunCore swaps the arrays and
        // lets go before the first MoveNext — so a hold is a field swap plus, occasionally, an
        // Array.Resize. The previous form took two monitor acquisitions per AddAction and two per
        // frame to protect the same three fields; one gate does the same work with half the entries.
        readonly object gate = new object();

        int pendingCount;
        bool running;
        LoopSlot[] pendingItems = new LoopSlot[InitialSize];
        LoopSlot[] runItems = new LoopSlot[InitialSize];

        // Waits the runner has proved cannot complete yet. They are not in pendingItems on purpose:
        // the frame scan is O(items), so visiting them every frame is exactly the cost this batch
        // removes. When every item shares one clock and one token, the run skips the batch after a
        // single clock read and a single token check; any mix falls back to scanning it (no regression).
        LoopSlot[] deferredItems = new LoopSlot[InitialSize];
        int deferredCount;
        // One entry per distinct (clock, token) pair in the batch, so a frame checks the batch in
        // O(distinct pairs) -- normally one, two when a game mixes CancellationToken.None with a
        // shared token. Past the cap the batch is scanned normally: bounding the group count bounds
        // the per-frame cost, which is the whole point of the batch.
        const int MaxDeferredGroups = 16;
        DeferredGroup[] deferredGroups = new DeferredGroup[1];
        int deferredGroupCount;

        struct DeferredGroup
        {
            public CancellationToken Token;
            public DelayType Clock;
            public double NotBefore;
        }
        readonly System.Collections.Generic.Queue<LoopSlot> waitQueue =
            new System.Collections.Generic.Queue<LoopSlot>(InitialSize);

        public PlayerLoopRunner(PlayerLoopTiming timing)
        {
            this.timing = timing;
        }

        /// <summary>Items queued for the next run of this timing (excludes items being run now).</summary>
        public int PendingCount
        {
            get
            {
                lock (gate) return pendingCount;
            }
        }

        // Opt-in counters. Off by default so the hot path pays only one bool check.
        internal long TotalRuns;
        internal long TotalItemsRun;
        internal int PeakItemsInRun;
        internal long TotalAdded;

        /// <summary>
        /// One timing's counters read as a unit. The block written at the end of a run is guarded by
        /// the gate; TotalAdded is written with Interlocked from the producer's thread, so it is read with
        /// Interlocked.Read. Reading the fields one by one let a 32-bit/IL2CPP reader tear a long or pair a
        /// counter with a value from a different run, and the resulting snapshot could disagree with itself.
        /// </summary>
        internal PlayerLoopHelper.TimingStatistics GetStatistics()
        {
            lock (gate)
            {
                return new PlayerLoopHelper.TimingStatistics(timing, pendingCount,
                    Interlocked.Read(ref TotalAdded), TotalRuns, TotalItemsRun, PeakItemsInRun);
            }
        }

        public void AddAction(IPlayerLoopItem item) => Add(new LoopSlot { Item = item });

        public void AddContinuation(Action continuation) => Add(new LoopSlot { Continuation = continuation });

        void Add(in LoopSlot slot)
        {
            if (PlayerLoopHelper.TrackStatistics) Interlocked.Increment(ref TotalAdded);

            lock (gate)
            {
                if (running)
                {
                    // Deferred until the current run finishes: appending under the runner's own
                    // iteration would either be missed or force the run to hold the gate over user code.
                    waitQueue.Enqueue(slot);
                }
                else
                {
                    Append(ref pendingItems, ref pendingCount, slot);
                }
            }
        }

        // A dropped continuation has no state to return: it must run, or the task waiting on it is
        // stranded in Pending. That is what the pooled wrapper's OnLoopDropped did before the slot form.
        static void Drop(in LoopSlot slot)
        {
            if (slot.Continuation != null) slot.Continuation();
            else (slot.Item as IPlayerLoopItemDropped)?.OnLoopDropped();
        }

        /// <summary>
        /// Drop queued items: a pooled one is notified through <see cref="IPlayerLoopItemDropped"/>, a
        /// queued continuation is invoked so the task behind it is not stranded. Both run user code
        /// on the calling (teardown) thread, outside the gate.
        /// Product teardown calls Run() then Clear() for every timing (Update before FixedUpdate); a
        /// partial clear of only FixedUpdate degrades a parked fixed wait to the Update watchdog.
        /// </summary>
        public int Clear()
        {
            LoopSlot[] droppedItems;
            lock (gate)
            {
                var droppedCount = pendingCount + waitQueue.Count + deferredCount;
                if (droppedCount == 0) return 0;

                droppedItems = new LoopSlot[droppedCount];
                Array.Copy(pendingItems, droppedItems, pendingCount);
                waitQueue.CopyTo(droppedItems, pendingCount);
                var at = pendingCount + waitQueue.Count;
                for (var i = 0; i < deferredCount; i++) droppedItems[at + i] = deferredItems[i];
                Array.Clear(pendingItems, 0, pendingItems.Length);
                pendingCount = 0;
                waitQueue.Clear();
                // The batch is owned by the runner alone, so a teardown that missed it would strand
                // every pooled promise it holds: the loop would never poll them again.
                Array.Clear(deferredItems, 0, deferredCount);
                deferredCount = 0;
                deferredGroupCount = 0;
            }

            // Notify outside the gate: a dropped item may reset and push itself back to its pool, and a
            // dropped continuation is user code.
            for (var i = 0; i < droppedItems.Length; i++)
            {
                Drop(droppedItems[i]);
            }
            return droppedItems.Length;
        }

        // delegate entrypoint (installed as the player loop updateDelegate).
        public void Run() => RunCore();

        [System.Diagnostics.DebuggerHidden]
        void RunCore()
        {
            int count;
            bool scanDeferred;
            int deferredHeld;
            lock (gate)
            {
                if (running) return; // reentrant pump: the outer run already owns the queue
                running = true;

                // Take ownership of the pending items in the same critical section that sets `running`:
                // a late producer either lands in pendingItems before this swap, or sees `running` and
                // defers to waitQueue. Nothing can slip between the flag and the swap.
                //
                // Consequence for cross-thread producers: with the two-lock form a producer that
                // arrived after `running` was set but before the swap was forced into waitQueue and
                // therefore ran one frame later. That window no longer exists, so such an add is
                // now folded into THIS frame. Same-thread behaviour is unchanged (adds made before
                // Run() run in this frame, adds made from inside a MoveNext run next frame), and the
                // runner documents no per-add frame guarantee either way.
                var swap = runItems;
                runItems = pendingItems;
                pendingItems = swap;
                count = pendingCount;
                pendingCount = 0;

                // The deferred batch is skipped whole or scanned whole. Skipping needs one clock read
                // and one token check here instead of one poll per item later; the batch answer is
                // "every item shares one clock and one live token, and the earliest deadline is still
                // ahead", so a mixed batch simply falls back to the eager scan (what the runner did
                // before the batch existed) and pays nothing extra beyond the bookkeeping.
                deferredHeld = deferredCount;
                scanDeferred = deferredHeld != 0 && !CanSkipDeferred();
            }

            var survivors = 0;
            var keptDeferred = scanDeferred ? 0 : deferredHeld;
            var deferredAt = 0; // how far the batch scan got; what is left is still owned by this run
            var failedAt = count; // index of the item that aborted the run; count means "none"
            try
            {
                if (scanDeferred)
                {
                    // The batch is rebuilt from what the scan proves still deferred; the old grouping
                    // is discarded with the old batch.
                    deferredGroupCount = 0;
                    // The batch is older than everything in runItems, so it is polled first: that keeps
                    // the frame order of a wait that came due while it was parked.
                    for (deferredAt = 0; deferredAt < deferredHeld; deferredAt++)
                    {
                        var slot = deferredItems[deferredAt];
                        deferredItems[deferredAt] = default;
                        if (slot.Item == null) continue;
                        try
                        {
                            if (slot.Item.MoveNext() && !TryDeferItem(slot, ref keptDeferred))
                                AppendSlot(ref runItems, ref survivors, slot);
                        }
                        catch (Exception ex)
                        {
                            PlayerLoopHelper.NoteItemFailure(slot.Describe(), ex);
#if NEXTTASK_TASK_TRACKING
                            throw;
#endif
                        }
                    }
                    deferredCount = 0; // TryDeferItem refilled it up to keptDeferred
                }

                for (int i = 0; i < count; i++)
                {
                    var slot = runItems[i];
                    runItems[i] = default;
                    if (slot.Item == null && slot.Continuation == null) continue;

                    try
                    {
                        if (slot.Continuation != null) slot.Continuation();
                        else if (slot.Item.MoveNext() && !TryDeferItem(slot, ref keptDeferred))
                            AppendSlot(ref runItems, ref survivors, slot);
                    }
                    catch (Exception ex)
                    {
                        PlayerLoopHelper.NoteItemFailure(slot.Describe(), ex);
#if NEXTTASK_TASK_TRACKING
                        // Test build: a loop item that throws has stranded its task. Fail the run loudly
                        // instead of leaving a task pending with only a log line.
                        failedAt = i;
                        throw;
#endif
                    }
                }
            }
            catch
            {
                // The tracking build rethrows to fail the test run. Everything this run still owned has to
                // be accounted for first, because a run that simply stops leaves more than the throwing
                // item behind:
                //   * `running` must be released, or every later AddAction queues behind a pump that never
                //     runs again, turning one loud failure into a silently dead loop;
                //   * the items that already ran and asked for another tick are re-queued like a normal run
                //     does, so a live task is not dropped by someone else's exception;
                //   * the items after the throw are dropped through Drop() — OnLoopDropped for a pooled
                //     promise, a direct invoke for a continuation; the same entry point a teardown uses —
                //     so nothing is stranded in runItems;
                //   * anything enqueued while the run was in flight leaves waitQueue, or it waits for a
                //     second successful run that may never come;
                //   * the deferred batch is dropped as a whole. Leaving it behind would hand a batch to a
                //     run that already failed, and its pooled promises would never be polled again.
                LoopSlot[] dropped;
                lock (gate)
                {
                    running = false;
                    for (int s = 0; s < survivors; s++)
                    {
                        Append(ref pendingItems, ref pendingCount, runItems[s]);
                        runItems[s] = default;
                    }
                    while (waitQueue.Count != 0)
                    {
                        Append(ref pendingItems, ref pendingCount, waitQueue.Dequeue());
                    }

                    // Live entries are the unread tail of the batch plus whatever TryDeferItem had
                    // already re-added at the front.
                    var deferredLive = 0;
                    for (int i = 0; i < deferredHeld; i++)
                    {
                        if (deferredItems[i].Item != null || deferredItems[i].Continuation != null) deferredLive++;
                    }

                    var droppedCount = (count - failedAt - 1) + deferredLive;
                    dropped = droppedCount > 0 ? new LoopSlot[droppedCount] : Array.Empty<LoopSlot>();
                    var at = 0;
                    if (count - failedAt - 1 > 0)
                    {
                        Array.Copy(runItems, failedAt + 1, dropped, 0, count - failedAt - 1);
                        Array.Clear(runItems, failedAt + 1, count - failedAt - 1);
                        at = count - failedAt - 1;
                    }
                    for (int i = 0; i < deferredHeld; i++)
                    {
                        if (deferredItems[i].Item == null && deferredItems[i].Continuation == null) continue;
                        dropped[at++] = deferredItems[i];
                    }
                    Array.Clear(deferredItems, 0, deferredHeld);
                    deferredCount = 0;
                    deferredGroupCount = 0;
                }

                // Outside the gate: a dropped item may reset and push itself back to its pool, and a
                // dropped continuation is user code.
                for (var d = 0; d < dropped.Length; d++)
                {
                    Drop(dropped[d]);
                }
                throw;
            }

            lock (gate)
            {
                running = false;
                for (int i = 0; i < survivors; i++)
                {
                    Append(ref pendingItems, ref pendingCount, runItems[i]);
                    runItems[i] = default;
                }
                while (waitQueue.Count != 0)
                {
                    Append(ref pendingItems, ref pendingCount, waitQueue.Dequeue());
                }
                // `keptDeferred` starts at the untouched batch size when it was skipped, so this is
                // also the no-op write for the skip path.
                deferredCount = keptDeferred;
                if (PlayerLoopHelper.TrackStatistics)
                {
                    TotalRuns++;
                    TotalItemsRun += count;
                    if (count > PeakItemsInRun) PeakItemsInRun = count;
                }
            }
        }

        /// <summary>
        /// The whole batch can skip a frame only when every member answers the same way: one clock, one
        /// live token, earliest deadline still ahead. A canceled token or a reached deadline flushes the
        /// batch through the normal scan, which reinstates each item's own deadline test.
        /// </summary>
        bool CanSkipDeferred()
        {
            // Reading a clock is only legal on the pumping thread; when it is not, there is nothing
            // to skip by and the eager scan is the fallback.
            if (!NextTaskClock.CanReadNow) return false;
            for (var g = 0; g < deferredGroupCount; g++)
            {
                ref var group = ref deferredGroups[g];
                if (group.Token.IsCancellationRequested) return false;
                if (NextTaskClock.Now(group.Clock) >= group.NotBefore) return false;
            }
            return true;
        }

        /// <summary>
        /// Keep a just-polled item out of this frame's survivor queue while it provably cannot complete.
        /// Returns false when the item cannot prove that, when its deadline is already due on its own
        /// clock, or when the batch has room but the item would make it non-uniform — the caller then
        /// treats the slot as an ordinary survivor and it is queued exactly as before.
        /// </summary>
        bool TryDeferItem(in LoopSlot slot, ref int kept)
        {
            if (!(slot.Item is IDeferredPollItem deferrable)) return false;
            if (!deferrable.TryGetDeferral(out var notBefore, out var clock)) return false;
            // A due item must run this frame, not wait for the next batch check.
            if (NextTaskClock.Now(clock) >= notBefore) return false;

            var token = deferrable.DeferralToken;
            var group = -1;
            for (var g = 0; g < deferredGroupCount; g++)
            {
                if (deferredGroups[g].Clock == clock && deferredGroups[g].Token.Equals(token))
                {
                    group = g;
                    break;
                }
            }
            if (group < 0)
            {
                // An untrackable pair would keep the batch from being skipped anyway; hand the slot
                // back as an ordinary survivor instead of paying for it again every frame.
                if (deferredGroupCount == MaxDeferredGroups) return false;
                if (deferredGroupCount == deferredGroups.Length)
                {
                    Array.Resize(ref deferredGroups, deferredGroupCount * 2);
                }
                group = deferredGroupCount++;
                deferredGroups[group].Token = token;
                deferredGroups[group].Clock = clock;
                deferredGroups[group].NotBefore = notBefore;
            }
            else if (notBefore < deferredGroups[group].NotBefore)
            {
                deferredGroups[group].NotBefore = notBefore;
            }

            if (deferredItems.Length == kept)
            {
                Array.Resize(ref deferredItems, checked(kept == 0 ? InitialSize : kept * 2));
            }
            deferredItems[kept++] = slot;
            return true;
        }

        void AppendSlot(ref LoopSlot[] array, ref int count, in LoopSlot slot)
        {
            if (array.Length == count)
            {
                Array.Resize(ref array, checked(count == 0 ? InitialSize : count * 2));
            }
            array[count++] = slot;
        }

        static void Append(ref LoopSlot[] array, ref int count, in LoopSlot slot)
        {
            if (array.Length == count)
            {
                Array.Resize(ref array, checked(count == 0 ? InitialSize : count * 2));
            }
            array[count++] = slot;
        }
    }

    public static partial class PlayerLoopHelper
    {
        public static int MainThreadId => Volatile.Read(ref mainThreadId);

        // 0 is not a valid managed thread id, so it doubles as "not resolved on this thread yet".
        [ThreadStatic] static int cachedThreadId;

        /// <summary>
        /// True on the thread that initialized the loop (or that became the world thread in a manual
        /// build). The calling thread's id is cached per thread because the property behind it,
        /// <c>Thread.CurrentThread.ManagedThreadId</c>, is an internal call on Mono and IL2CPP, and this
        /// is read on every delay a game creates (the Delay path read it twice before the read was
        /// hoisted). Caching changes nothing about when the answer changes: a thread's id is fixed for
        /// its lifetime, and a re-initialization that moves <c>mainThreadId</c> is still seen by the
        /// comparison below.
        /// </summary>
        public static bool IsMainThread
        {
            get
            {
                var mine = cachedThreadId;
                if (mine == 0) cachedThreadId = mine = Thread.CurrentThread.ManagedThreadId;
                return mine == Volatile.Read(ref mainThreadId);
            }
        }

        /// <summary>
        /// Collect per-timing run counters. Off by default: when disabled the hot path pays only a
        /// predictable bool check, and no counters are touched.
        /// </summary>
        public static bool TrackStatistics { get; set; }

        /// <summary>Counters for one timing. Zero-valued unless <see cref="TrackStatistics"/> is on.</summary>
        public readonly struct TimingStatistics
        {
            public readonly PlayerLoopTiming Timing;
            public readonly int PendingCount;
            public readonly long TotalAdded;
            public readonly long TotalRuns;
            public readonly long TotalItemsRun;
            public readonly int PeakItemsInRun;

            public TimingStatistics(PlayerLoopTiming timing, int pendingCount, long totalAdded,
                long totalRuns, long totalItemsRun, int peakItemsInRun)
            {
                Timing = timing;
                PendingCount = pendingCount;
                TotalAdded = totalAdded;
                TotalRuns = totalRuns;
                TotalItemsRun = totalItemsRun;
                PeakItemsInRun = peakItemsInRun;
            }
        }

        /// <summary>Snapshot of the statistics for every injected timing.</summary>
        public static TimingStatistics[] GetStatistics()
        {
            var snapshot = Volatile.Read(ref runners);
            if (snapshot == null) return Array.Empty<TimingStatistics>();

            var result = new TimingStatistics[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                var runner = snapshot[i];
                result[i] = runner == null ? default : runner.GetStatistics();
            }
            return result;
        }

        static int mainThreadId;
        static PlayerLoopRunner[] runners;

        static long loopItemFailures;
        static string lastLoopItemFailureItem;

        /// <summary>
        /// Loop items that threw and were dropped. Non-zero means at least one task was abandoned by
        /// its driver: the runner cannot carry an item that throws, so its promise only completes if
        /// the promise itself owns the terminal state (see <c>LoopPromise.MoveNext</c>). A counter is
        /// the difference between "an await that never returns" and a diagnosable incident.
        /// </summary>
        public static long LoopItemFailureCount => Interlocked.Read(ref loopItemFailures);

        /// <summary>
        /// Name of the most recent dropped item (a type name for a loop item, the literal
        /// "continuation" for a queued continuation), or null.
        /// </summary>
        public static string LastLoopItemFailureItem => Volatile.Read(ref lastLoopItemFailureItem);

        internal static void NoteItemFailure(string name, Exception exception)
        {
            Interlocked.Increment(ref loopItemFailures);
            Volatile.Write(ref lastLoopItemFailureItem, name);
            try
            {
                NextTaskLog.Error(
                    new InvalidOperationException("NextTask: a loop item threw and was dropped: " + name, exception));
            }
            catch
            {
                // A failing logger must not take the pump down with it.
            }
        }

#if !NEXTTASK_NETCORE
        static PlayerLoopSystem[] InsertRunner(PlayerLoopSystem loopSystem, bool injectOnFirst,
            Type loopRunnerType, PlayerLoopRunner runner)
        {
            var runnerLoop = new PlayerLoopSystem
            {
                type = loopRunnerType,
                updateDelegate = runner.Run
            };

            // Remove items from previous initializations.
            var source = RemoveRunner(loopSystem, loopRunnerType);
            var dest = new PlayerLoopSystem[source.Length + 1];

            Array.Copy(source, 0, dest, injectOnFirst ? 1 : 0, source.Length);
            if (injectOnFirst)
            {
                dest[0] = runnerLoop;
            }
            else
            {
                dest[dest.Length - 1] = runnerLoop;
            }

            return dest;
        }

        static PlayerLoopSystem[] RemoveRunner(PlayerLoopSystem loopSystem, Type loopRunnerType)
        {
            var subs = loopSystem.subSystemList;
            if (subs == null) return Array.Empty<PlayerLoopSystem>();
            return subs.Where(ls => ls.type != loopRunnerType).ToArray();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        static void Init()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;

            // `runners != null` is not proof the loop is still ours: leaving play mode, and any third
            // party calling SetPlayerLoop, installs a default tree while our runner instances survive.
            // Every task queued afterwards then sits in objects nobody pumps, with no error anywhere.
            // EnsureInstalled only acts when a runner is actually missing, so a healthy loop is one scan.
            // It returns false (rather than throwing) for loops it cannot inject into; the try/catch is
            // the last line of defence so a runtime-init callback never takes the game down.
            try
            {
                EnsureInstalled();
            }
            catch (Exception ex)
            {
                NextTaskLog.Error(ex);
            }
        }
#endif // !NEXTTASK_NETCORE

#if UNITY_EDITOR
        static bool editorHooksInstalled;

        // Install-once: this used to subscribe inside InsertRunner (once per timing, per Initialize)
        // with a lambda that captured a single runner, so handlers piled up and cross-fired.
        static void EnsureEditorHooks()
        {
            if (editorHooksInstalled) return;
            editorHooksInstalled = true;
            EditorApplication.update += ForceEditorPlayerLoopUpdate;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.EnteredEditMode && state != PlayModeStateChange.ExitingEditMode) return;

            // Tracker entries belong to the play session that is ending: a pooled source is reused by the
            // next session under a new entry, so the old one is never removed and the window would list the
            // last session's leftovers forever. Cleared before the per-timing drain below so a task that is
            // dropped there does not remove an entry that is already gone.
            TaskTracker.Clear();

            var snapshot = Volatile.Read(ref runners);
            if (snapshot == null) return;

            // Run what is still queued, then drop the rest: these tasks belong to the editor session
            // that is ending and must not leak into the next one.
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (snapshot[i] == null) continue;
                snapshot[i].Run();
                snapshot[i].Clear();
            }
        }

        [InitializeOnLoadMethod]
        static void InitOnEditor()
        {
            EnsureEditorHooks();
            Init();
        }

        static void ForceEditorPlayerLoopUpdate()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                return;
            }

            var snapshot = Volatile.Read(ref runners);
            if (snapshot != null)
            {
                for (int i = 0; i < snapshot.Length; i++)
                {
                    snapshot[i]?.Run();
                }
            }
        }
#endif

#if !NEXTTASK_NETCORE
        static int FindLoopSystemIndex(PlayerLoopSystem[] playerLoopList, Type systemType)
        {
            for (int i = 0; i < playerLoopList.Length; i++)
            {
                if (playerLoopList[i].type == systemType)
                {
                    return i;
                }
            }
            return -1;
        }

        static int RequireLoopSystemIndex(PlayerLoopSystem[] playerLoopList, Type systemType)
        {
            var index = FindLoopSystemIndex(playerLoopList, systemType);
            if (index < 0)
            {
                throw new InvalidOperationException("Target PlayerLoopSystem does not found. Type:" + systemType.FullName);
            }
            return index;
        }

        static void InsertLoop(PlayerLoopSystem[] copyList, int index, bool injectOnFirst,
            Type loopRunnerType, PlayerLoopTiming playerLoopTiming, PlayerLoopRunner[] target)
        {
            // Reuse the existing runner when re-initializing: replacing it would silently drop
            // everything already queued for that timing (domain-reload-disabled play mode re-entry).
            // The array is a local until SetPlayerLoop has succeeded, so a rejected loop leaves the
            // published state untouched (see Initialize).
            var runner = target[(int)playerLoopTiming] ??
                         (target[(int)playerLoopTiming] = new PlayerLoopRunner(playerLoopTiming));
            copyList[index].subSystemList = InsertRunner(copyList[index], injectOnFirst, loopRunnerType, runner);
        }

        /// <summary>
        /// The header systems this library injects into. Missing any of them means the current loop
        /// cannot carry our runners (a custom or trimmed loop); repairing is impossible, not just failed.
        /// </summary>
        static readonly Type[] RequiredHeaders =
        {
            typeof(PlayerLoopType.Update),
            typeof(PlayerLoopType.FixedUpdate),
            typeof(PlayerLoopType.PostLateUpdate),
        };

        /// <summary>Indexes of the required headers, or -1 in <paramref name="missing"/> when one is absent.</summary>
        static bool TryResolveHeaderIndexes(PlayerLoopSystem loop, out int[] indexes, out Type missing)
        {
            indexes = new int[RequiredHeaders.Length];
            missing = null;
            var subs = loop.subSystemList;
            if (subs == null)
            {
                missing = RequiredHeaders[0];
                return false;
            }
            for (int i = 0; i < RequiredHeaders.Length; i++)
            {
                var index = FindLoopSystemIndex(subs, RequiredHeaders[i]);
                if (index < 0)
                {
                    missing = RequiredHeaders[i];
                    return false;
                }
                indexes[i] = index;
            }
            return true;
        }

        public static void Initialize(ref PlayerLoopSystem playerLoop)
        {
            // Initialize is public API (and the only entry point when the runtime callback never
            // fires, e.g. host tests), so the main thread must be recorded here too.
            if (Volatile.Read(ref mainThreadId) == 0)
            {
                Interlocked.CompareExchange(ref mainThreadId, Thread.CurrentThread.ManagedThreadId, 0);
            }

            // Resolve every header BEFORE touching `runners`. Inserting used to create a runner per
            // timing and then throw on the next missing header, leaving `runners` half-populated while
            // the loop was never installed: AddAction then accepted tasks into detached objects — the
            // exact silent-pending failure this API exists to repair.
            if (playerLoop.subSystemList == null)
            {
                throw new InvalidOperationException(
                    "NextTask cannot inject its runners: the supplied player loop has no subsystems.");
            }

            var copyList = playerLoop.subSystemList.ToArray();
            var updateIndex = RequireLoopSystemIndex(copyList, typeof(PlayerLoopType.Update));
            var fixedIndex = RequireLoopSystemIndex(copyList, typeof(PlayerLoopType.FixedUpdate));
            var postLateIndex = RequireLoopSystemIndex(copyList, typeof(PlayerLoopType.PostLateUpdate));

            // Build the new runner array as a LOCAL. `SetPlayerLoop` can reject a loop (it throws on a
            // malformed tree), and publishing runner instances before that call would leave `runners`
            // non-null while no loop pumps them: AddAction would then accept work into a detached queue
            // and the task would hang with no error — the failure this whole area exists to prevent.
            // Seeding from the current array keeps every queued item in its runner across re-injection.
            var target = Volatile.Read(ref runners) ?? new PlayerLoopRunner[4];

            // Update (runner first: runs before user Update scripts)
            InsertLoop(copyList, updateIndex, true,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerUpdate), PlayerLoopTiming.Update, target);

            // FixedUpdate (at end: matches coroutine's WaitForFixedUpdate position)
            InsertLoop(copyList, fixedIndex, false,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerFixedUpdate), PlayerLoopTiming.FixedUpdate, target);

            // PostLateUpdate
            InsertLoop(copyList, postLateIndex, false,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerPostLateUpdate), PlayerLoopTiming.PostLateUpdate, target);

            // LastPostLateUpdate (IL2CPP return-workaround continuation + WaitForEndOfFrame approximation)
            InsertLoop(copyList, postLateIndex, false,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerLastPostLateUpdate), PlayerLoopTiming.LastPostLateUpdate, target);

            playerLoop.subSystemList = copyList;
            PlayerLoop.SetPlayerLoop(playerLoop);

            // Only now is the library's state allowed to claim it owns a loop. `target` is either the
            // same array (normal re-injection) or a fresh one that became visible at this instant.
            Volatile.Write(ref runners, target);
        }

        static readonly Type[] RunnerTypes =
        {
            typeof(NextTaskLoopRunners.NextTaskLoopRunnerUpdate),
            typeof(NextTaskLoopRunners.NextTaskLoopRunnerFixedUpdate),
            typeof(NextTaskLoopRunners.NextTaskLoopRunnerPostLateUpdate),
            typeof(NextTaskLoopRunners.NextTaskLoopRunnerLastPostLateUpdate),
        };

        /// <summary>
        /// True when every runner this library injects is still present in the current player loop.
        /// Our own scan does not allocate, but it reads the loop once via
        /// <c>PlayerLoop.GetCurrentPlayerLoop()</c>, whose cost is the engine's (it marshals the native
        /// tree) — call it for diagnostics and after loop rebuilds, not every frame.
        /// Main-thread only, like the Unity API it reads.
        /// </summary>
        public static bool IsInstalled
        {
            get
            {
                if (Volatile.Read(ref runners) == null) return false;
                var loop = PlayerLoop.GetCurrentPlayerLoop();
                for (int i = 0; i < RunnerTypes.Length; i++)
                {
                    if (!ContainsRunner(loop, RunnerTypes[i])) return false;
                }
                return true;
            }
        }

        /// <summary>
        /// True when the runner for <paramref name="timing"/> is present in the current loop. Reads the
        /// loop once. Main-thread only.
        /// </summary>
        public static bool IsTimingInstalled(PlayerLoopTiming timing)
        {
            var index = (int)timing;
            if (index < 0 || index >= RunnerTypes.Length) return false;
            return ContainsRunner(PlayerLoop.GetCurrentPlayerLoop(), RunnerTypes[index]);
        }

        /// <summary>
        /// Re-attach the runners if the current loop no longer contains them, keeping the runner
        /// instances (and therefore everything already queued) intact. Returns true when it had to
        /// act, false when the loop was already healthy <b>or cannot carry our runners at all</b> (a
        /// custom/trimmed loop without the standard headers): in that case nothing is modified, so a
        /// failed repair cannot leave the library half-initialized. Idempotent. Main-thread only.
        /// </summary>
        public static bool EnsureInstalled()
        {
            if (IsInstalled)
            {
                // Healthy: clear a stale diagnostic from an earlier failed attempt, so "is there a
                // blocker?" is answerable from LastUnrepairableHeader alone.
                lastUnrepairableHeader = null;
                return false;
            }

            var loop = PlayerLoop.GetCurrentPlayerLoop();
            if (!TryResolveHeaderIndexes(loop, out _, out var missing))
            {
                // Repairing is impossible, not merely unsuccessful. Do not touch runners: creating them
                // here would make AddAction accept work into a runner no loop will ever pump.
                lastUnrepairableHeader = missing;
                return false;
            }
            lastUnrepairableHeader = null;

            Initialize(ref loop);

            // A repair means the loop is usable again; exceptions published while it was detached were
            // kept in the scheduler queue with a failed drain schedule, so retry that now instead of
            // waiting for the next unrelated publish.
            NextTaskScheduler.RetryPendingUnobserved();
            return true;
        }

        static Type lastUnrepairableHeader;

        /// <summary>
        /// The header type that prevented the last <see cref="EnsureInstalled"/> repair, or null when
        /// the last call found a healthy or repairable loop. Diagnostic only.
        /// Main-thread only (it is written by <see cref="EnsureInstalled"/>).
        /// </summary>
        public static Type LastUnrepairableHeader => lastUnrepairableHeader;

        static bool ContainsRunner(PlayerLoopSystem system, Type runnerType)
        {
            var subs = system.subSystemList;
            if (subs == null) return false;
            for (int i = 0; i < subs.Length; i++)
            {
                if (subs[i].type == runnerType) return true;
                // Runners are injected inside a header (and LastPostLateUpdate inside PostLateUpdate),
                // so a shallow scan would report a healthy loop that pumps nothing.
                if (ContainsRunner(subs[i], runnerType)) return true;
            }
            return false;
        }
#else
        /// <summary>
        /// Manual build: installed means <see cref="InitializeManual"/> has published the runners.
        /// There is no external tree to scan, so "the loop was replaced by someone else" cannot happen.
        /// </summary>
        public static bool IsInstalled => Volatile.Read(ref runners) != null;

        /// <summary>Manual build: the timing has a runner, which is true for all four after init.</summary>
        public static bool IsTimingInstalled(PlayerLoopTiming timing)
        {
            var index = (int)timing;
            if (index < 0 || index >= 4) return false;
            var snapshot = Volatile.Read(ref runners);
            return snapshot != null && snapshot[index] != null;
        }

        /// <summary>
        /// Manual build: installs the runners if they are missing. Idempotent; returns true when it acted.
        /// Kept for symmetry with the Unity build so startup code can call one entry point.
        /// </summary>
        public static bool EnsureInstalled()
        {
            if (Volatile.Read(ref runners) != null) return false;
            InitializeManual();
            return true;
        }

        /// <summary>
        /// Manual build: nothing is injected, so no header can ever be missing. Always null.
        /// </summary>
        public static Type LastUnrepairableHeader => null;
#endif

        public static void AddAction(PlayerLoopTiming timing, IPlayerLoopItem action)
            => RunnerFor(timing).AddAction(action);

        static PlayerLoopRunner RunnerFor(PlayerLoopTiming timing)
        {
            if ((int)timing < 0 || (int)timing >= 4) throw new ArgumentOutOfRangeException(nameof(timing));
            var snapshot = Volatile.Read(ref runners);
            if (snapshot == null)
            {
                ThrowNotInitialized();
            }
            var runner = snapshot[(int)timing];
            if (runner == null)
            {
                ThrowInvalidLoopTiming(timing);
            }
            return runner;
        }

        /// <summary>Test hook: model a runner teardown (play-mode exit) without touching the engine loop.</summary>
        internal static int ClearTiming(PlayerLoopTiming timing)
        {
            var snapshot = Volatile.Read(ref runners);
            if (snapshot == null) return 0;
            var runner = snapshot[(int)timing];
            return runner == null ? 0 : runner.Clear();
        }

        static void ThrowNotInitialized()
        {
#if NEXTTASK_NETCORE
            throw new InvalidOperationException(
                "NextTask is not initialized. A manual build has no player loop to install itself into: " +
                "call PlayerLoopHelper.InitializeManual() once at startup and PlayerLoopHelper.Pump() " +
                "from the world thread before creating tasks.");
#else
            throw new InvalidOperationException(
                "NextTask player loop is not initialized. Unity initializes it automatically after assemblies " +
                "load; in a host or a custom player loop call PlayerLoopHelper.Initialize(ref playerLoop) " +
                "before creating tasks.");
#endif
        }

        public static void AddContinuation(PlayerLoopTiming timing, Action continuation)
            => RunnerFor(timing).AddContinuation(continuation);

        static void ThrowInvalidLoopTiming(PlayerLoopTiming playerLoopTiming)
        {
            throw new InvalidOperationException("Target playerLoopTiming is not injected. Please check PlayerLoopHelper.Initialize. PlayerLoopTiming:" + playerLoopTiming);
        }
    }
}
