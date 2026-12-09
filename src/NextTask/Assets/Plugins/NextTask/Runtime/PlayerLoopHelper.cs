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

    // Pooled wrapper letting plain continuations ride the same runner as promises.
    internal sealed class ContinuationAction : IPlayerLoopItem, IPlayerLoopItemDropped, ITaskPoolNode<ContinuationAction>
    {
        static TaskPool<ContinuationAction> pool;

        ContinuationAction nextNode;
        public ref ContinuationAction NextNode => ref nextNode;

        Action continuation;

        ContinuationAction() { }

        static int poolRegistered;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ContinuationAction Create(Action continuation)
        {
            if (System.Threading.Interlocked.CompareExchange(ref poolRegistered, 1, 0) == 0)
            {
                TaskPool.RegisterPool(() => pool.Size, () => pool.Clear());
            }
            if (!pool.TryPop(out var item))
            {
                item = new ContinuationAction();
            }
            item.continuation = continuation;
            return item;
        }

        public bool MoveNext()
        {
            var call = continuation;
            continuation = null;
            if (call != null)
            {
                pool.TryPush(this);
                call.Invoke();
            }
            return false;
        }

        // Teardown must not strand a continuation-backed task in Pending. Execute the callback once
        // on the teardown thread; MoveNext clears and returns this pooled wrapper before invoking it.
        public void OnLoopDropped() => MoveNext();
    }

    // Main-thread work queue for a single PlayerLoopTiming. User code (MoveNext) never executes
    // while a lock is held: the pending array is swapped with a runner-owned array first, so a
    // continuation that enqueues more work cannot block on, or re-enter, the loop it is running in.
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
        IPlayerLoopItem[] pendingItems = new IPlayerLoopItem[InitialSize];
        IPlayerLoopItem[] runItems = new IPlayerLoopItem[InitialSize];
        readonly System.Collections.Generic.Queue<IPlayerLoopItem> waitQueue =
            new System.Collections.Generic.Queue<IPlayerLoopItem>(InitialSize);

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

        public void AddAction(IPlayerLoopItem item)
        {
            if (PlayerLoopHelper.TrackStatistics) Interlocked.Increment(ref TotalAdded);

            lock (gate)
            {
                if (running)
                {
                    // Deferred until the current run finishes: appending under the runner's own
                    // iteration would either be missed or force the run to hold the gate over user code.
                    waitQueue.Enqueue(item);
                }
                else
                {
                    Append(ref pendingItems, ref pendingCount, item);
                }
            }
        }

        /// <summary>
        /// Drop queued items and notify those that implement <see cref="IPlayerLoopItemDropped"/>.
        /// Product teardown calls Run() then Clear() for every timing (Update before FixedUpdate); a
        /// partial clear of only FixedUpdate degrades a parked fixed wait to the Update watchdog.
        /// </summary>
        public int Clear()
        {
            IPlayerLoopItem[] droppedItems;
            lock (gate)
            {
                var droppedCount = pendingCount + waitQueue.Count;
                if (droppedCount == 0) return 0;

                droppedItems = new IPlayerLoopItem[droppedCount];
                Array.Copy(pendingItems, droppedItems, pendingCount);
                waitQueue.CopyTo(droppedItems, pendingCount);
                Array.Clear(pendingItems, 0, pendingItems.Length);
                pendingCount = 0;
                waitQueue.Clear();
            }

            // Notify outside the gate: a dropped item may reset and push itself back to its pool.
            for (var i = 0; i < droppedItems.Length; i++)
            {
                (droppedItems[i] as IPlayerLoopItemDropped)?.OnLoopDropped();
            }
            return droppedItems.Length;
        }

        // delegate entrypoint (installed as the player loop updateDelegate).
        public void Run() => RunCore();

        [System.Diagnostics.DebuggerHidden]
        void RunCore()
        {
            int count;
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
            }

            var survivors = 0;
            var failedAt = count; // index of the item that aborted the run; count means "none"
            try
            {
                for (int i = 0; i < count; i++)
                {
                    var action = runItems[i];
                    runItems[i] = null;
                    if (action == null) continue;

                    try
                    {
                        if (action.MoveNext())
                        {
                            runItems[survivors++] = action;
                        }
                    }
                    catch (Exception ex)
                    {
                        PlayerLoopHelper.NoteItemFailure(action, ex);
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
                //   * the items after the throw are dropped through OnLoopDropped — the same path a
                //     teardown uses — so a pooled promise returns instead of being stranded in runItems;
                //   * anything enqueued while the run was in flight leaves waitQueue, or it waits for a
                //     second successful run that may never come.
                IPlayerLoopItem[] dropped;
                lock (gate)
                {
                    running = false;
                    for (int s = 0; s < survivors; s++)
                    {
                        Append(ref pendingItems, ref pendingCount, runItems[s]);
                        runItems[s] = null;
                    }
                    while (waitQueue.Count != 0)
                    {
                        Append(ref pendingItems, ref pendingCount, waitQueue.Dequeue());
                    }

                    var droppedCount = count - failedAt - 1;
                    dropped = droppedCount > 0 ? new IPlayerLoopItem[droppedCount] : Array.Empty<IPlayerLoopItem>();
                    if (droppedCount > 0)
                    {
                        Array.Copy(runItems, failedAt + 1, dropped, 0, droppedCount);
                        Array.Clear(runItems, failedAt + 1, droppedCount);
                    }
                }

                // Outside the gate: a dropped item may reset and push itself back to its pool.
                for (var d = 0; d < dropped.Length; d++)
                {
                    (dropped[d] as IPlayerLoopItemDropped)?.OnLoopDropped();
                }
                throw;
            }

            lock (gate)
            {
                running = false;
                for (int i = 0; i < survivors; i++)
                {
                    Append(ref pendingItems, ref pendingCount, runItems[i]);
                    runItems[i] = null;
                }
                while (waitQueue.Count != 0)
                {
                    Append(ref pendingItems, ref pendingCount, waitQueue.Dequeue());
                }
                if (PlayerLoopHelper.TrackStatistics)
                {
                    TotalRuns++;
                    TotalItemsRun += count;
                    if (count > PeakItemsInRun) PeakItemsInRun = count;
                }
            }
        }

        static void Append(ref IPlayerLoopItem[] array, ref int count, IPlayerLoopItem item)
        {
            if (array.Length == count)
            {
                Array.Resize(ref array, checked(count == 0 ? InitialSize : count * 2));
            }
            array[count++] = item;
        }
    }

    public static partial class PlayerLoopHelper
    {
        public static int MainThreadId => Volatile.Read(ref mainThreadId);

        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == Volatile.Read(ref mainThreadId);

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

        /// <summary>Timing and type name of the most recent dropped item, or null.</summary>
        public static string LastLoopItemFailureItem => Volatile.Read(ref lastLoopItemFailureItem);

        internal static void NoteItemFailure(IPlayerLoopItem item, Exception exception)
        {
            Interlocked.Increment(ref loopItemFailures);
            var name = item.GetType().FullName + " (" + item.GetType().Name + ")";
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
            runner.AddAction(action);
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
        {
            AddAction(timing, ContinuationAction.Create(continuation));
        }

        static void ThrowInvalidLoopTiming(PlayerLoopTiming playerLoopTiming)
        {
            throw new InvalidOperationException("Target playerLoopTiming is not injected. Please check PlayerLoopHelper.Initialize. PlayerLoopTiming:" + playerLoopTiming);
        }
    }
}
