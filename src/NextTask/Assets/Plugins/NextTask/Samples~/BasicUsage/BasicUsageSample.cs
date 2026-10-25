using System;
using System.Threading;
using Next.Tasks;
using UnityEngine;

namespace Next.Tasks.Samples
{
    /// <summary>
    /// The five things most callers need, in one file. Import this sample from the Package Manager,
    /// drop it on a GameObject, and press Play.
    /// </summary>
    public class BasicUsageSample : MonoBehaviour
    {
        [SerializeField] float startDelaySeconds = 0.5f;

        CancellationTokenSource requestCts;

        // async void is correct here and only here: Unity's own message entry points. Everywhere
        // else prefer `async NextTask`, so exceptions stay catchable by the caller.
        async void Start()
        {
            // 1. Sequencing. Delay counts game time, so a paused editor pauses the wait too.
            Debug.Log("loading...");
            await NextTask.Delay(TimeSpan.FromSeconds(startDelaySeconds));

            // 2. Concurrency without threads: all three run on the main thread, interleaved.
            var (a, b, c) = await NextTask.WhenAll(LoadPartAsync("mesh"), LoadPartAsync("textures"), LoadPartAsync("audio"));
            Debug.Log($"ready: {a}, {b}, {c}");

            // 3. Fire-and-forget, done on purpose. The task is consumed immediately, so a fault
            //    reaches NextTaskScheduler.UnobservedTaskException now instead of at GC time.
            WarmCacheAsync().Forget();
        }

        // 4. Timeouts are exceptions (TimeoutException), cancellation is OperationCanceledException.
        //    SuppressCancellationThrow turns the latter into data, which is what a UI wants:
        //    a canceled menu refresh is not a crash, but a real fault still must surface.
        async NextTask<(bool canceled, string data)> RefreshAsync(CancellationToken ct)
        {
            try
            {
                var data = await FetchAsync(ct).Timeout(TimeSpan.FromSeconds(5));
                return (false, data);
            }
            catch (TimeoutException)
            {
                Debug.LogWarning("server too slow, keeping the old data");
                return (false, null);
            }
        }

        // 5. Tying a task to this object's lifetime. WithCancellation does not stop the source
        //    (it never received the token); it stops *waiting* for it, and the abandoned source is
        //    consumed in the background rather than leaked.
        async void OnEnable()
        {
            requestCts = new CancellationTokenSource();
            try
            {
                var data = await FetchAsync(requestCts.Token).WithCancellation(requestCts.Token);
                Debug.Log($"got {data}");
            }
            catch (OperationCanceledException)
            {
                // expected when the object is disabled mid-flight
            }
        }

        void OnDisable()
        {
            requestCts?.Cancel();
            requestCts?.Dispose();
            requestCts = null;
        }

        static async NextTask<string> LoadPartAsync(string name)
        {
            await NextTask.DelayFrame(1);
            return name;
        }

        static async NextTask<string> FetchAsync(CancellationToken ct)
        {
            await NextTask.DelayFrame(10, PlayerLoopTiming.Update, ct);
            return "payload";
        }

        static async NextTask WarmCacheAsync()
        {
            await NextTask.Yield();
            throw new InvalidOperationException("this fault is reported, not swallowed");
        }
    }
}
