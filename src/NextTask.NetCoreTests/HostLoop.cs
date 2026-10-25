// Shared host-side player-loop pump. Both the behavior suite and the benchmarks drive the real
// injected loop through this, so a timing/shape change can never silently diverge between them.
#pragma warning disable CS1591

using UnityEngine;
using UnityEngine.LowLevel;

static class HostLoop
{
    static int pumpedFrames;

    /// <summary>
    /// Models <c>Time.timeScale</c>: <c>Time.deltaTime</c> is scaled, while <c>unscaledDeltaTime</c> and
    /// the realtime clock keep advancing. 0 is a paused game.
    /// </summary>
    public static float TimeScale = 1f;

    static float? nextScaledDelta;
    static float? nextRealtimeAdvance;

    /// <summary>
    /// One frame whose wall clock advances by <paramref name="realSeconds"/> while the scaled clock only
    /// advances by <paramref name="scaledSeconds"/>, which is what Unity's <c>Time.maximumDeltaTime</c>
    /// clamp (0.333s by default) does to a hitch. A timer that accumulates <c>Time.deltaTime</c> cannot
    /// see the hitch at all; one that compares an absolute deadline can.
    /// </summary>
    public static void PumpHitch(float realSeconds, float scaledSeconds = 0.333f)
    {
        nextRealtimeAdvance = realSeconds;
        nextScaledDelta = scaledSeconds;
        Pump(1);
    }

    /// <summary>Which player-loop header is being pumped. Allocations-free: a Type.Name lookup here
    /// would put a one-off allocation inside the zero-allocation benchmark window.</summary>
    // Note: the LastPostLateUpdate runner is injected inside the PostLateUpdate header (the same place
    // Unity puts it), so both report Phase.PostLateUpdate. Assertions about "last phase" must not rely
    // on this enum alone.
    public enum Phase
    {
        None,
        Initialization,
        EarlyUpdate,
        FixedUpdate,
        PreUpdate,
        Update,
        PreLateUpdate,
        PostLateUpdate
    }

    /// <summary>
    /// Phase currently being pumped. Coroutine drivers and continuations assert which phase they resume
    /// in; None outside a pump.
    /// </summary>
    public static Phase CurrentPhase { get; private set; }

    static Phase PhaseOf(System.Type type)
    {
        if (type == typeof(UnityEngine.PlayerLoop.FixedUpdate)) return Phase.FixedUpdate;
        if (type == typeof(UnityEngine.PlayerLoop.Update)) return Phase.Update;
        if (type == typeof(UnityEngine.PlayerLoop.PreUpdate)) return Phase.PreUpdate;
        if (type == typeof(UnityEngine.PlayerLoop.PreLateUpdate)) return Phase.PreLateUpdate;
        if (type == typeof(UnityEngine.PlayerLoop.PostLateUpdate)) return Phase.PostLateUpdate;
        if (type == typeof(UnityEngine.PlayerLoop.EarlyUpdate)) return Phase.EarlyUpdate;
        if (type == typeof(UnityEngine.PlayerLoop.Initialization)) return Phase.Initialization;
        return Phase.None;
    }

    /// <summary>Advance the injected player loop by <paramref name="frames"/> frames.</summary>
    public static void Pump(int frames = 1) => Run(frames, null);

    /// <summary>
    /// Advance only one player-loop header. Used to model a paused game where FixedUpdate does not run,
    /// so cancellation and timers can be checked without physics ticking.
    /// </summary>
    public static void PumpOnly(Phase phase, int frames = 1) => Run(frames, phase);

    static void Run(int frames, Phase? only)
    {
        for (int f = 0; f < frames; f++)
        {
            Time.frameCount = ++pumpedFrames;
            Time.deltaTime = nextScaledDelta ?? 0.016f * TimeScale;
            Time.unscaledDeltaTime = 0.016f;
            // Double-precision clocks advance by the same step, so deadline-based waits (Delay,
            // WaitForSeconds, Timeout) are deterministic in the host loop.
            Time.timeAsDouble += Time.deltaTime;
            Time.unscaledTimeAsDouble += Time.unscaledDeltaTime;
            Time.realtimeSinceStartupAsDouble += nextRealtimeAdvance ?? 0.016f;
            nextScaledDelta = null;
            nextRealtimeAdvance = null;

            var loop = PlayerLoop.currentLoop;
            foreach (var header in loop.subSystemList)
            {
                if (header.subSystemList == null) continue;
                var phase = PhaseOf(header.type);
                if (only.HasValue && only.Value != phase) continue;
                CurrentPhase = phase;
                foreach (var sub in header.subSystemList)
                {
                    sub.updateDelegate?.Invoke();
                }
            }
            CurrentPhase = Phase.None;
        }
    }

    /// <summary>Reset the frame counter (benchmarks isolate their own measurements).</summary>
    public static void ResetFrameCounter() => pumpedFrames = 0;
}
