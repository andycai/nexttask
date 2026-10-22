// Shared host-side player-loop pump. Both the behavior suite and the benchmarks drive the real
// injected loop through this, so a timing/shape change can never silently diverge between them.
#pragma warning disable CS1591

using UnityEngine;
using UnityEngine.LowLevel;

static class HostLoop
{
    static int pumpedFrames;

    /// <summary>Advance the injected player loop by <paramref name="frames"/> frames.</summary>
    public static void Pump(int frames = 1)
    {
        for (int f = 0; f < frames; f++)
        {
            Time.frameCount = ++pumpedFrames;
            Time.deltaTime = 0.016f;
            Time.unscaledDeltaTime = 0.016f;
            // Double-precision clocks advance by the same step, so deadline-based waits (Delay,
            // WaitForSeconds, Timeout) are deterministic in the host loop.
            Time.timeAsDouble += Time.deltaTime;
            Time.unscaledTimeAsDouble += Time.deltaTime;
            Time.realtimeSinceStartupAsDouble += Time.deltaTime;

            var loop = PlayerLoop.currentLoop;
            foreach (var header in loop.subSystemList)
            {
                if (header.subSystemList == null) continue;
                foreach (var sub in header.subSystemList)
                {
                    sub.updateDelegate?.Invoke();
                }
            }
        }
    }

    /// <summary>Reset the frame counter (benchmarks isolate their own measurements).</summary>
    public static void ResetFrameCounter() => pumpedFrames = 0;
}
