#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

using System;
#if !NEXTTASK_NETCORE
using UnityEngine;
#endif

namespace Next.Tasks
{
    /// <summary>
    /// Where the library writes a failure that has no caller left to throw to: a loop item that threw
    /// and was dropped, or a subscriber that threw while an unobserved exception was being published.
    /// Unity routes these to <c>Debug.LogException</c>; a server build (NEXTTASK_NETCORE) has no
    /// UnityEngine, so it writes to stderr unless <see cref="Sink"/> replaces it.
    /// </summary>
    public static class NextTaskLog
    {
        static Action<Exception> sink;

        /// <summary>
        /// Replaces the platform sink (a logger, a crash reporter). Set it once during startup; null
        /// restores the platform default. A sink that throws is swallowed: a broken logger must not
        /// take down the code that was only trying to report a failure.
        /// </summary>
        public static Action<Exception> Sink
        {
            get => System.Threading.Volatile.Read(ref sink);
            set => System.Threading.Volatile.Write(ref sink, value);
        }

        /// <summary>Report a failure through the configured sink (or the platform default).</summary>
        public static void Error(Exception exception)
        {
            if (exception == null) return;

            var handler = System.Threading.Volatile.Read(ref sink);
            if (handler != null)
            {
                try { handler(exception); return; } catch { /* see Sink */ }
            }

#if NEXTTASK_NETCORE
            Console.Error.WriteLine("[NextTask] " + exception);
#else
            try { Debug.LogException(exception); } catch { }
#endif
        }
    }
}
