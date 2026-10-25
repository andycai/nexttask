#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using UnityEngine.LowLevel;
using PlayerLoopType = UnityEngine.PlayerLoop;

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
    internal sealed class ContinuationAction : IPlayerLoopItem, ITaskPoolNode<ContinuationAction>
    {
        static TaskPool<ContinuationAction> pool;

        ContinuationAction nextNode;
        public ref ContinuationAction NextNode => ref nextNode;

        Action continuation;

        ContinuationAction() { }

        static bool poolRegistered;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ContinuationAction Create(Action continuation)
        {
            if (!poolRegistered)
            {
                poolRegistered = true;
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
    }

    // Main-thread work queue for a single PlayerLoopTiming. User code (MoveNext) never executes
    // while a lock is held: the pending array is swapped with a runner-owned array first, so a
    // continuation that enqueues more work cannot block on, or re-enter, the loop it is running in.
    internal sealed class PlayerLoopRunner
    {
        const int InitialSize = 16;

        readonly PlayerLoopTiming timing;
        readonly object runningAndQueueLock = new object();
        readonly object arrayLock = new object();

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
            get { lock (arrayLock) return pendingCount; }
        }

        // Opt-in counters. Off by default so the hot path pays only one bool check.
        internal long TotalRuns;
        internal long TotalItemsRun;
        internal int PeakItemsInRun;
        internal long TotalAdded;

        public void AddAction(IPlayerLoopItem item)
        {
            if (PlayerLoopHelper.TrackStatistics) TotalAdded++;
            lock (runningAndQueueLock)
            {
                if (running)
                {
                    // Deferred until the current run finishes: appending under the runner's own
                    // iteration would either be missed or force the run to hold a lock over user code.
                    waitQueue.Enqueue(item);
                    return;
                }
            }

            lock (arrayLock)
            {
                Append(ref pendingItems, ref pendingCount, item);
            }
        }

        public int Clear()
        {
            lock (runningAndQueueLock)
            {
                lock (arrayLock)
                {
                    var dropped = pendingCount + waitQueue.Count;
                    Array.Clear(pendingItems, 0, pendingItems.Length);
                    pendingCount = 0;
                    waitQueue.Clear();
                    return dropped;
                }
            }
        }

        // delegate entrypoint (installed as the player loop updateDelegate).
        public void Run() => RunCore();

        [System.Diagnostics.DebuggerHidden]
        void RunCore()
        {
            lock (runningAndQueueLock)
            {
                if (running) return; // reentrant pump: the outer run already owns the queue
                running = true;
            }

            int count;
            lock (arrayLock)
            {
                var swap = runItems;
                runItems = pendingItems;
                pendingItems = swap;
                count = pendingCount;
                pendingCount = 0;
            }

            var survivors = 0;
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
                    try { UnityEngine.Debug.LogException(ex); } catch { }
                }
            }

            lock (runningAndQueueLock)
            {
                running = false;
                lock (arrayLock)
                {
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

    public static class PlayerLoopHelper
    {
        public static int MainThreadId => mainThreadId;

        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == mainThreadId;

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
            var snapshot = runners;
            if (snapshot == null) return Array.Empty<TimingStatistics>();

            var result = new TimingStatistics[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                var runner = snapshot[i];
                result[i] = runner == null
                    ? default
                    : new TimingStatistics((PlayerLoopTiming)i, runner.PendingCount,
                        runner.TotalAdded, runner.TotalRuns, runner.TotalItemsRun, runner.PeakItemsInRun);
            }
            return result;
        }

        static int mainThreadId;
        static PlayerLoopRunner[] runners;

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
            EnsureInstalled();
        }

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
            if (runners == null) return;

            // Run what is still queued, then drop the rest: these tasks belong to the editor session
            // that is ending and must not leak into the next one.
            for (int i = 0; i < runners.Length; i++)
            {
                if (runners[i] == null) continue;
                runners[i].Run();
                runners[i].Clear();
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

            if (runners != null)
            {
                for (int i = 0; i < runners.Length; i++)
                {
                    runners[i]?.Run();
                }
            }
        }
#endif

        static int FindLoopSystemIndex(PlayerLoopSystem[] playerLoopList, Type systemType)
        {
            for (int i = 0; i < playerLoopList.Length; i++)
            {
                if (playerLoopList[i].type == systemType)
                {
                    return i;
                }
            }
            throw new InvalidOperationException("Target PlayerLoopSystem does not found. Type:" + systemType.FullName);
        }

        static void InsertLoop(PlayerLoopSystem[] copyList, Type loopType, bool injectOnFirst,
            Type loopRunnerType, PlayerLoopTiming playerLoopTiming)
        {
            var i = FindLoopSystemIndex(copyList, loopType);
            // Reuse the existing runner when re-initializing: replacing it would silently drop
            // everything already queued for that timing (domain-reload-disabled play mode re-entry).
            var runner = runners[(int)playerLoopTiming] ?? (runners[(int)playerLoopTiming] = new PlayerLoopRunner(playerLoopTiming));
            copyList[i].subSystemList = InsertRunner(copyList[i], injectOnFirst, loopRunnerType, runner);
        }

        public static void Initialize(ref PlayerLoopSystem playerLoop)
        {
            // Initialize is public API (and the only entry point when the runtime callback never
            // fires, e.g. host tests), so the main thread must be recorded here too.
            if (mainThreadId == 0)
            {
                mainThreadId = Thread.CurrentThread.ManagedThreadId;
            }

            if (runners == null)
            {
                runners = new PlayerLoopRunner[4];
            }

            var copyList = playerLoop.subSystemList.ToArray();

            // Update (runner first: runs before user Update scripts)
            InsertLoop(copyList, typeof(PlayerLoopType.Update), true,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerUpdate), PlayerLoopTiming.Update);

            // FixedUpdate (at end: matches coroutine's WaitForFixedUpdate position)
            InsertLoop(copyList, typeof(PlayerLoopType.FixedUpdate), false,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerFixedUpdate), PlayerLoopTiming.FixedUpdate);

            // PostLateUpdate
            InsertLoop(copyList, typeof(PlayerLoopType.PostLateUpdate), false,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerPostLateUpdate), PlayerLoopTiming.PostLateUpdate);

            // LastPostLateUpdate (IL2CPP return-workaround continuation + WaitForEndOfFrame approximation)
            InsertLoop(copyList, typeof(PlayerLoopType.PostLateUpdate), false,
                typeof(NextTaskLoopRunners.NextTaskLoopRunnerLastPostLateUpdate), PlayerLoopTiming.LastPostLateUpdate);

            playerLoop.subSystemList = copyList;
            PlayerLoop.SetPlayerLoop(playerLoop);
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
        /// Cheap to call (no allocation); false means tasks would be queued into detached runners.
        /// </summary>
        public static bool IsInstalled => runners != null && IsTimingInstalled(PlayerLoopTiming.Update)
            && IsTimingInstalled(PlayerLoopTiming.FixedUpdate)
            && IsTimingInstalled(PlayerLoopTiming.PostLateUpdate)
            && IsTimingInstalled(PlayerLoopTiming.LastPostLateUpdate);

        /// <summary>True when the runner for <paramref name="timing"/> is present in the current loop.</summary>
        public static bool IsTimingInstalled(PlayerLoopTiming timing)
        {
            var index = (int)timing;
            if (index < 0 || index >= RunnerTypes.Length) return false;
            return ContainsRunner(PlayerLoop.GetCurrentPlayerLoop(), RunnerTypes[index]);
        }

        /// <summary>
        /// Re-attach the runners if the current loop no longer contains them, keeping the runner
        /// instances (and therefore everything already queued) intact. Returns true when it had to
        /// act, false when the loop was already healthy. Idempotent.
        /// </summary>
        public static bool EnsureInstalled()
        {
            if (IsInstalled) return false;
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            Initialize(ref loop);
            return true;
        }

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

        public static void AddAction(PlayerLoopTiming timing, IPlayerLoopItem action)
        {
            var snapshot = runners;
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

        static void ThrowNotInitialized()
        {
            throw new InvalidOperationException(
                "NextTask player loop is not initialized. Unity initializes it automatically after assemblies " +
                "load; in a host or a custom player loop call PlayerLoopHelper.Initialize(ref playerLoop) " +
                "before creating tasks.");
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
