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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ContinuationAction Create(Action continuation)
        {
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

    internal sealed class PlayerLoopRunner
    {
        const int InitialSize = 16;

        readonly PlayerLoopTiming timing;
        readonly object runningAndQueueLock = new object();
        readonly object arrayLock = new object();

        int tail;
        bool running;
        IPlayerLoopItem[] loopItems = new IPlayerLoopItem[InitialSize];
        System.Collections.Generic.Queue<IPlayerLoopItem> waitQueue = new System.Collections.Generic.Queue<IPlayerLoopItem>(InitialSize);

        public PlayerLoopRunner(PlayerLoopTiming timing)
        {
            this.timing = timing;
        }

        public void AddAction(IPlayerLoopItem item)
        {
            lock (runningAndQueueLock)
            {
                if (running)
                {
                    waitQueue.Enqueue(item);
                    return;
                }
            }

            lock (arrayLock)
            {
                if (loopItems.Length == tail)
                {
                    Array.Resize(ref loopItems, checked(tail * 2));
                }
                loopItems[tail++] = item;
            }
        }

        public int Clear()
        {
            lock (arrayLock)
            {
                var rest = tail;
                Array.Clear(loopItems, 0, loopItems.Length);
                tail = 0;
                return rest;
            }
        }

        // delegate entrypoint.
        public void Run() => RunCore();

        [System.Diagnostics.DebuggerHidden]
        void RunCore()
        {
            lock (runningAndQueueLock)
            {
                running = true;
            }

            lock (arrayLock)
            {
                var j = tail - 1;
                for (int i = 0; i < loopItems.Length; i++)
                {
                    var action = loopItems[i];
                    if (action != null)
                    {
                        try
                        {
                            if (!action.MoveNext())
                            {
                                loopItems[i] = null;
                            }
                            else
                            {
                                continue; // next i
                            }
                        }
                        catch (Exception ex)
                        {
                            loopItems[i] = null;
                            try { UnityEngine.Debug.LogException(ex); } catch { }
                        }
                    }

                    // find null, loop from tail
                    while (i < j)
                    {
                        var fromTail = loopItems[j];
                        if (fromTail != null)
                        {
                            try
                            {
                                if (!fromTail.MoveNext())
                                {
                                    loopItems[j] = null;
                                    j--;
                                    continue; // next j
                                }
                                else
                                {
                                    // swap
                                    loopItems[i] = fromTail;
                                    loopItems[j] = null;
                                    j--;
                                    goto NEXT_LOOP; // next i
                                }
                            }
                            catch (Exception ex)
                            {
                                loopItems[j] = null;
                                j--;
                                try { UnityEngine.Debug.LogException(ex); } catch { }
                                continue; // next j
                            }
                        }
                        else
                        {
                            j--;
                        }
                    }

                    tail = i; // loop end
                    break; // LOOP END

                    NEXT_LOOP:
                    continue;
                }
            }

            lock (runningAndQueueLock)
            {
                running = false;
                lock (arrayLock)
                {
                    while (waitQueue.Count != 0)
                    {
                        if (loopItems.Length == tail)
                        {
                            Array.Resize(ref loopItems, checked(tail * 2));
                        }
                        loopItems[tail++] = waitQueue.Dequeue();
                    }
                }
            }
        }
    }

    public static class PlayerLoopHelper
    {
        public static int MainThreadId => mainThreadId;

        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == mainThreadId;

        static int mainThreadId;
        static PlayerLoopRunner[] runners;

        static PlayerLoopSystem[] InsertRunner(PlayerLoopSystem loopSystem, bool injectOnFirst,
            Type loopRunnerType, PlayerLoopRunner runner)
        {
#if UNITY_EDITOR
            EditorApplication.playModeStateChanged += (state) =>
            {
                if (state == PlayModeStateChange.EnteredEditMode || state == PlayModeStateChange.ExitingEditMode)
                {
                    // run rest action before clear.
                    if (runner != null)
                    {
                        runner.Run();
                        runner.Clear();
                    }
                }
            };
#endif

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

#if UNITY_EDITOR
            // When domain reload is disabled, re-initialization is required when entering play mode;
            // otherwise, pending tasks will leak between play mode sessions.
            var domainReloadDisabled = EditorSettings.enterPlayModeOptionsEnabled &&
                EditorSettings.enterPlayModeOptions.HasFlag(EnterPlayModeOptions.DisableDomainReload);
            if (!domainReloadDisabled && runners != null) return;
#else
            if (runners != null) return; // already initialized
#endif

            var playerLoop = PlayerLoop.GetCurrentPlayerLoop();
            Initialize(ref playerLoop);
        }

#if UNITY_EDITOR
        [InitializeOnLoadMethod]
        static void InitOnEditor()
        {
            Init();
            EditorApplication.update += ForceEditorPlayerLoopUpdate;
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
            copyList[i].subSystemList = InsertRunner(copyList[i], injectOnFirst,
                loopRunnerType, runners[(int)playerLoopTiming] = new PlayerLoopRunner(playerLoopTiming));
        }

        public static void Initialize(ref PlayerLoopSystem playerLoop)
        {
            runners = new PlayerLoopRunner[4];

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

        public static void AddAction(PlayerLoopTiming timing, IPlayerLoopItem action)
        {
            var runner = runners[(int)timing];
            if (runner == null)
            {
                ThrowInvalidLoopTiming(timing);
            }
            runner.AddAction(action);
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
