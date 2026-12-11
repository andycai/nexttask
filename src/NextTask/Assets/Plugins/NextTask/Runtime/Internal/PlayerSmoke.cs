#if NEXTTASK_PLAYER_SMOKE
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
using System.Collections;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

namespace Next.Tasks
{
    /// <summary>
    /// Player-run smoke gate. `PlayerBuildGate.BuildMacOSIL2CPP` sets NEXTTASK_PLAYER_SMOKE through
    /// `BuildPlayerOptions.extraScriptingDefines`, so this file is compiled out of every normal build
    /// and the shipped assembly never contains it.
    ///
    /// It exists because the host suite and the Editor tests both run on Mono. An IL2CPP Player is a
    /// different runtime: AOT generic instantiation, Boehm GC and the deferred pool return in the
    /// ENABLE_IL2CPP branch are all only exercised here. Every line it prints is grepped by
    /// `scripts/il2cpp-smoke.sh`; the process exit code carries the same verdict for machines that
    /// cannot read the log.
    /// </summary>
    internal static class PlayerSmoke
    {
        const string Tag = "PLAYER SMOKE";
        const int WatchdogSeconds = 120;

        static int passed;
        static int failed;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            // Passing checks would otherwise each carry a Debug.Log stack trace in a development
            // Player, burying the lines this gate is grepped for. Errors keep theirs.
            Application.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
            // The CPU is printed too: running the universal bundle's x86_64 slice under Rosetta must
            // be visible in the log, not inferred from which arch `arch` was told to use.
#if ENABLE_IL2CPP
            Debug.Log($"{Tag} INFO backend IL2CPP cpu {RuntimeInformation.ProcessArchitecture}");
#else
            Debug.Log($"{Tag} INFO backend Mono cpu {RuntimeInformation.ProcessArchitecture}");
#endif
            Run();
        }

        static async void Run()
        {
            try
            {
                // The watchdog is a separate task: a promise that never completes must fail the gate
                // instead of hanging the build script until its own timeout.
                var winner = await NextTask.WhenAny(
                    CheckAll(),
                    NextTask.Delay(TimeSpan.FromSeconds(WatchdogSeconds), ignoreTimeScale: true));

                if (winner != 0)
                {
                    Debug.LogError($"{Tag} SUMMARY watchdog: checks did not finish within {WatchdogSeconds}s");
                    Quit(1);
                    return;
                }

                if (failed == 0)
                {
                    Debug.Log($"{Tag} OK ({passed} checks)");
                    Quit(0);
                }
                else
                {
                    Debug.LogError($"{Tag} SUMMARY ({failed} of {passed + failed} checks failed)");
                    Quit(1);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"{Tag} SUMMARY exception: {ex}");
                Quit(1);
            }
        }

        static void Quit(int exitCode)
        {
            // Deliberately no Debug.Log after this: Quit ends the loop and the log file may be closed.
            Application.Quit(exitCode);
        }

        static void Check(string name, bool ok)
        {
            if (ok)
            {
                passed++;
                Debug.Log($"{Tag} PASS {name}");
            }
            else
            {
                failed++;
                Debug.LogError($"{Tag} FAIL {name}");
            }
        }

        static async NextTask CheckAll()
        {
            // PlayerLoopTiming paths (the IL2CPP build compiles the deferred return branch).
            {
                var startFrame = Time.frameCount;
                await NextTask.DelayFrame(3);
                Check("DelayFrame(3) resumes three frames later", Time.frameCount - startFrame >= 3);
            }

            {
                var start = Time.realtimeSinceStartupAsDouble;
                await NextTask.Delay(TimeSpan.FromSeconds(0.05), DelayType.Realtime);
                Check("Delay(Realtime) resumes after its deadline", Time.realtimeSinceStartupAsDouble - start >= 0.04);
            }

            {
                // No frame-count bound: a headless Player runs far above 60 fps, so the fixed timestep
                // fires once every many frames. The properties worth asserting are that the fixed runner
                // delivers the continuation at all (a missing injection would hang until the watchdog)
                // and that it runs inside the fixed timestep phase, not in Update.
                // Reaching the next line at all is the "it resumed" evidence; a missing runner would hang
                // until the watchdog. The assertion below is the part a frame count could not provide.
                await NextTask.Yield(PlayerLoopTiming.FixedUpdate);
                Check("Yield(FixedUpdate) resumes inside the fixed timestep", Time.inFixedTimeStep);
            }

            // Timeout as data: both branches, and the abandoned inner task must not fault the gate.
            {
                var fast = await NextTask.FromResult(42).TimeoutWithoutException(TimeSpan.FromSeconds(10));
                Check("TimeoutWithoutException completes with IsTimeout == false", !fast.IsTimeout && fast.Result == 42);

                // Never(), not a long frame count: at headless frame rates a fixed number of frames can
                // finish well inside the 0.05s deadline, which would turn a correct library red.
                var slow = await NextTask.WhenAny(NextTask.Never()).TimeoutWithoutException(TimeSpan.FromSeconds(0.05));
                Check("TimeoutWithoutException reports IsTimeout == true", slow.IsTimeout && slow.Result == 0);
            }

            // The coroutine bridge, driven by an actual MonoBehaviour coroutine.
            {
                var resumptions = 0;
                var host = new GameObject("smoke-coroutine-host").AddComponent<CoroutineHost>();
                host.StartCoroutine(host.Drive(NextTask.DelayFrame(3).ToCoroutine(), () => resumptions++));
                await NextTask.DelayFrame(10);
                Check("ToCoroutine resumes inside a player coroutine", resumptions == 1);
                UnityEngine.Object.Destroy(host.gameObject);
            }

            // Cancellation that comes from the engine clock, not a thread timer.
            {
                var cts = new CancellationTokenSource();
                var handle = cts.CancelAfterSlim(TimeSpan.FromSeconds(0.05));
                // Wall clock, not a frame count: a headless Player renders far faster than 60 fps, so a
                // fixed number of frames can pass before a realtime deadline is due.
                var deadline = Time.realtimeSinceStartupAsDouble + 2.0;
                while (!cts.IsCancellationRequested && Time.realtimeSinceStartupAsDouble < deadline)
                {
                    await NextTask.Yield();
                }
                Check("CancelAfterSlim cancels on the player loop", cts.IsCancellationRequested);
                handle.Dispose();
                cts.Dispose();
            }

            {
                var cts = new CancellationTokenSource();
                var never = NextTask.Never(cts.Token);
                cts.Cancel();
                await NextTask.Yield();
                Check("Never(token) is Canceled once the token fires", never.Status.IsCanceled());
                cts.Dispose();
            }

            // Destroy detection for an object that never activated: this is the P1 fix from the audit.
            {
                var go = new GameObject("smoke-never-activated");
                go.SetActive(false);
                var token = go.GetCancellationTokenOnDestroy();
                UnityEngine.Object.Destroy(go);
                await NextTask.DelayFrame(3);
                Check("destroy token of a never-activated object is canceled", token.IsCancellationRequested);
            }

            // Pool reuse over many iterations. Only "does not fault and does not deadlock" is asserted:
            // TaskTracker's assertions compile only under UNITY_EDITOR / NEXTTASK_TASK_TRACKING, and this
            // build defines neither, so a leak would not be caught here.
            {
                var completed = 0;
                for (var i = 0; i < 200; i++)
                {
                    await NextTask.DelayFrame(1);
                    completed++;
                }
                Check("200 pooled DelayFrame awaits complete", completed == 200);
            }

            // AsTask mapping without a SynchronizationContext in the Player.
            {
                var t = NextTask.DelayFrame(2).AsTask();
                while (!t.IsCompleted) await NextTask.Yield();
                Check("AsTask(DelayFrame(2)) completes", t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion);

                var faulted = NextTask.FromException(new ApplicationException("smoke")).AsTask();
                Check("AsTask maps a fault to Faulted", faulted.IsFaulted);
            }

            GC.Collect();
            Debug.Log($"{Tag} INFO managed heap {GC.GetTotalMemory(true)} bytes after collection");
        }

        sealed class CoroutineHost : MonoBehaviour
        {
            public IEnumerator Drive(IEnumerator driven, Action onDone)
            {
                yield return driven;
                onDone();
            }
        }
    }
}
#endif
