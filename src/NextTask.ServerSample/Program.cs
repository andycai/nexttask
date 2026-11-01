// A trial server built on the manual build: one world thread, a 50 Hz pump, sessions, off-thread
// I/O that hops back, timeouts, cancellation on disconnect, and a periodic tick.
//
// Run: dotnet run -c Release --project src/NextTask.ServerSample -- [seconds]
//
// Every number printed here comes from this run. The point is not to be a framework; it is to find
// out where the manual build rubs when real server code is written against it.

#pragma warning disable CS1591

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Next.Tasks;

static class Program
{
    static int Main(string[] args)
    {
        var seconds = args.Length > 0 ? double.Parse(args[0]) : 3.0;
        var sessionCount = args.Length > 1 ? int.Parse(args[1]) : 200;

        // A server has no player loop to install itself into: one call at startup.
        PlayerLoopHelper.InitializeManual();

        var faults = new ConcurrentQueue<Exception>();
        NextTaskLog.Sink = ex => faults.Enqueue(ex);

        var world = new World(sessionCount);

        // Measured on an idle world, before any traffic: with requests in flight the difference
        // between two runs is mostly other requests finishing, not the hop under test.
        world.ReportAllocation();
        Console.WriteLine();
        world.Run(seconds);

        var ok = world.Report(faults);
        return ok ? 0 : 1;
    }
}

sealed class Session
{
    public int Id;
    public CancellationTokenSource Cts = new CancellationTokenSource();
    public int Sent;
    public int InFlight;
    public bool Disconnected;
    public int Completed;
    public int Canceled;
    public int TimedOut;
    public int Faulted;
    public long DisconnectAtPump = -1;
    public long CanceledObservedAtPump = -1;
    public double NextRequestAtSeconds;
}

sealed class World
{
    readonly int sessionCount;

    public World(int sessionCount)
    {
        this.sessionCount = sessionCount;
    }

    const int TickMs = 16; // 62.5 Hz world: a 200 ms period is 12.5 ticks, so tick alignment matters

    readonly List<Session> sessions = new List<Session>();
    readonly ConcurrentQueue<Action> inbox = new ConcurrentQueue<Action>();
    readonly List<double> latenciesMs = new List<double>();

    long pumpCount;
    double pumpTotalMs;
    double pumpMaxMs;
    readonly List<double> pumpMsSamples = new List<double>();
    long allocatedBytes;
    int gen0Before;
    int gen1Before;
    int gen2Before;
    readonly List<double> hopLatenciesMs = new List<double>();
    int offThreadResumes;
    int requestStarts;
    int requestsStarted;
    double allocYield;
    double allocNextTaskDelay;
    double allocTaskDelay;
    int doubleAwaitThrew;
    int broadcastDelivered;
    int tickerNaiveCount;
    int tickerDeadlineCount;
    double tickerNaiveLastAtSeconds;
    double tickerDeadlineLastAtSeconds;
    double tickerNaiveDriftMs;
    double tickerDeadlineDriftMs;
    const double TickerPeriodSeconds = 0.2;

    static double Ms(long startTimestamp) =>
        (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

    // ---- simulated I/O: finishes on a pool thread, resumes on the world thread by default ----
    static async NextTask<int> QueryAsync(string key, int workMs, CancellationToken cancellationToken)
    {
        await Task.Delay(workMs, cancellationToken).AsNextTask();
        return workMs;
    }

    // ---- one request -----------------------------------------------------------------------
    async NextTaskVoid HandleRequest(Session session, int seq)
    {
        var started = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref session.InFlight);
        Interlocked.Increment(ref requestStarts);
        try
        {
            if (!PlayerLoopHelper.IsMainThread) Interlocked.Increment(ref offThreadResumes);

            int value;
            if (seq % 5 == 0)
            {
                // Fan-out: three independent lookups in parallel, one result.
                var (a, b, c) = await NextTask.WhenAll(
                    QueryAsync("a", 10, session.Cts.Token),
                    QueryAsync("b", 20, session.Cts.Token),
                    QueryAsync("c", 30, session.Cts.Token));
                value = a + b + c;
            }
            else if (seq % 7 == 0)
            {
                // A slow backend with a deadline: the wrapper faults, the inner I/O is abandoned.
                value = await QueryAsync("slow", 150, session.Cts.Token)
                    .Timeout(TimeSpan.FromMilliseconds(100));
            }
            else if (seq % 11 == 0)
            {
                // No backend work at all: this measures the hop itself (pool thread -> world pump).
                value = await QueryAsync("noop", 0, session.Cts.Token);
                lock (hopLatenciesMs) hopLatenciesMs.Add(Ms(started));
            }
            else
            {
                value = await QueryAsync("q", 5 + seq % 40, session.Cts.Token);
            }

            // A bug in one handler must not take the world down: it is caught, routed through the
            // sink, and the session keeps its slot. Rate is per request, not per session sequence, so
            // the scenario is present at any duration and any session count.
            if (Interlocked.Increment(ref requestsStarted) % 53 == 0)
                throw new InvalidOperationException("handler bug on request " + seq);

            if (!PlayerLoopHelper.IsMainThread) Interlocked.Increment(ref offThreadResumes);
            session.Completed++;
            lock (latenciesMs) latenciesMs.Add(Ms(started));
            _ = value;
        }
        catch (OperationCanceledException)
        {
            session.Canceled++;
            if (!PlayerLoopHelper.IsMainThread) Interlocked.Increment(ref offThreadResumes);
            if (session.DisconnectAtPump >= 0 && session.CanceledObservedAtPump < 0)
                session.CanceledObservedAtPump = Interlocked.Read(ref pumpCount);
        }
        catch (TimeoutException)
        {
            session.TimedOut++;
            if (!PlayerLoopHelper.IsMainThread) Interlocked.Increment(ref offThreadResumes);
        }
        catch (Exception ex)
        {
            session.Faulted++;
            NextTaskLog.Error(ex);
        }
        finally
        {
            Interlocked.Decrement(ref session.InFlight);
        }
    }

    // ---- periodic work ---------------------------------------------------------------------
    // Naive: sleep "period" from the point of resume. Every resume is up to one tick late, and the
    // error accumulates - this is what a hand-rolled server tick loop does by default.
    async NextTaskVoid NaiveTicker(Stopwatch clock, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await NextTask.Delay((int)(TickerPeriodSeconds * 1000), DelayType.Realtime,
                PlayerLoopTiming.Update, cancellationToken);
            Interlocked.Increment(ref tickerNaiveCount);
            tickerNaiveLastAtSeconds = clock.Elapsed.TotalSeconds;
        }
    }

    // Deadline-based: the period is kept on the clock, and the wait only polls until the deadline.
    async NextTaskVoid DeadlineTicker(Stopwatch clock, CancellationToken cancellationToken)
    {
        const double periodSeconds = TickerPeriodSeconds;
        var next = clock.Elapsed.TotalSeconds + periodSeconds;
        while (!cancellationToken.IsCancellationRequested)
        {
            await NextTask.WaitUntil(() => clock.Elapsed.TotalSeconds >= next,
                PlayerLoopTiming.Update, cancellationToken);
            Interlocked.Increment(ref tickerDeadlineCount);
            tickerDeadlineLastAtSeconds = clock.Elapsed.TotalSeconds;
            next += periodSeconds;
            // If the world fell far behind, jump to the present instead of replaying missed periods.
            if (clock.Elapsed.TotalSeconds - next > periodSeconds) next = clock.Elapsed.TotalSeconds + periodSeconds;
        }
    }

    // ---- broadcast: one result, many waiters -------------------------------------------------
    // A pooled task is single-consumer (awaiting it twice throws), so a broadcast needs either one
    // shareable completion source or one wrapper per waiter. This is the shape that works.
    async NextTaskVoid Broadcast(int waiters, CancellationToken cancellationToken)
    {
        var shared = new NextTaskCompletionSource<int>();
        var readers = new NextTask[waiters];
        for (var i = 0; i < waiters; i++)
        {
            readers[i] = ReadAsync(shared.Task, cancellationToken);
        }

        // Produce from off the world thread; every reader must still resume here.
        await Task.Run(() => 42).AsNextTask();
        shared.TrySetResult(42);

        await NextTask.WhenAll(readers);
        Interlocked.Add(ref broadcastDelivered, waiters);
    }

    static async NextTask ReadAsync(NextTask<int> source, CancellationToken cancellationToken)
    {
        var value = await source;
        if (value != 42) throw new InvalidOperationException("broadcast delivered the wrong value");
    }

    // ---- where the allocation comes from ---------------------------------------------------
    // The world loop's own machinery is zero-allocation; a server's per-request cost depends on what
    // it awaits. These three numbers are the difference, measured on this run.
    static int hopDone;

    static async NextTaskVoid HopYield()
    {
        await NextTask.Yield();
        Interlocked.Increment(ref hopDone);
    }

    static async NextTaskVoid HopNextTaskDelay()
    {
        await NextTask.Delay(1, DelayType.Realtime, PlayerLoopTiming.Update, CancellationToken.None);
        Interlocked.Increment(ref hopDone);
    }

    static async NextTaskVoid HopTaskDelay()
    {
        await Task.Delay(1).AsNextTask();
        Interlocked.Increment(ref hopDone);
    }

    static double MeasureAllocationPerHop(Func<NextTaskVoid> start, int count)
    {
        // Three passes and the last one is reported. The first pass that reaches N concurrent hops
        // grows the runner's pending array (16 -> 32 -> ... -> 2048 slots): a one-time cost that would
        // otherwise be attributed to every await.
        var bytes = 0.0;
        for (var pass = 0; pass < 3; pass++)
        {
            hopDone = 0;
            for (var i = 0; i < count; i++) start();
            for (var guard = 0; hopDone < count && guard < 200_000; guard++) PlayerLoopHelper.Pump();
            if (pass < 2) continue;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            hopDone = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++) start();
            for (var guard = 0; hopDone < count && guard < 200_000; guard++) PlayerLoopHelper.Pump();
            var after = GC.GetAllocatedBytesForCurrentThread();
            bytes = (after - before) / (double)count;
        }
        return bytes;
    }

    public void ReportAllocation()
    {
        const int count = 2000;
        allocYield = MeasureAllocationPerHop(HopYield, count);
        allocNextTaskDelay = MeasureAllocationPerHop(HopNextTaskDelay, count);
        allocTaskDelay = MeasureAllocationPerHop(HopTaskDelay, count);
        Console.WriteLine($"allocation per await+resume: NextTask.Yield {allocYield:F2} B, "
            + $"NextTask.Delay(1) {allocNextTaskDelay:F2} B, Task.Delay(1).AsNextTask() {allocTaskDelay:F2} B");
    }

    // ---- main loop -------------------------------------------------------------------------
    public void Run(double seconds)
    {
        var clock = Stopwatch.StartNew();
        var tick = TimeSpan.FromMilliseconds(TickMs);
        gen0Before = GC.CollectionCount(0);
        gen1Before = GC.CollectionCount(1);
        gen2Before = GC.CollectionCount(2);
        allocatedBytes = GC.GetTotalAllocatedBytes();
        var nextTick = clock.Elapsed;

        for (var i = 0; i < sessionCount; i++)
        {
            // Staggered start, like real clients: sessions that all fire on the same millisecond
            // produce a burst every 250 ms and an idle world in between, which measures nothing useful.
            var session = new Session
            {
                Id = i,
                NextRequestAtSeconds = (double)i / sessionCount * 0.25,
            };
            sessions.Add(session);
        }

        using var stopTicker = new CancellationTokenSource();
        var naive = NaiveTicker(clock, stopTicker.Token);
        var deadline = DeadlineTicker(clock, stopTicker.Token);
        var broadcast = Broadcast(50, stopTicker.Token);

        // A pooled task is single-consumer: the second await must throw, not hand back stale state.
        // (A value task from FromResult has no source at all and is freely re-awaitable - that
        // difference is exactly why the pooled/pool-free split matters.)
        var pooled = NextTask.Yield().ToNextTask();
        PlayerLoopHelper.Pump();
        pooled.GetAwaiter().GetResult();
        try
        {
            pooled.GetAwaiter().GetResult();
        }
        catch (InvalidOperationException)
        {
            Interlocked.Increment(ref doubleAwaitThrew);
        }

        var runUntil = TimeSpan.FromSeconds(seconds);
        while (clock.Elapsed < runUntil)
        {
            // Cross-thread work (a socket loop, a DB callback) is queued and drained on the world thread.
            while (inbox.TryDequeue(out var work)) work();

            var pumpStarted = Stopwatch.GetTimestamp();
            PlayerLoopHelper.Pump();
            var pumpMs = Ms(pumpStarted);
            pumpCount++;
            pumpTotalMs += pumpMs;
            if (pumpMs > pumpMaxMs) pumpMaxMs = pumpMs;
            pumpMsSamples.Add(pumpMs);

            var elapsed = clock.Elapsed.TotalSeconds;

            // Traffic: each session asks again 250 ms after its last request.
            foreach (var session in sessions)
            {
                if (session.Disconnected || elapsed < session.NextRequestAtSeconds) continue;
                session.NextRequestAtSeconds = elapsed + 0.25;
                var seq = session.Sent++;
                var _ = HandleRequest(session, seq);
            }

            // Churn: retire a session mid-flight and see how fast its handler observes the cancel.
            if (pumpCount % 37 == 0)
            {
                // Only a session with work in flight can show a cancel latency; picking an idle one
                // measures nothing and would read as "instant".
                var victim = sessions.FirstOrDefault(s =>
                    !s.Disconnected && s.Sent > 2 && Volatile.Read(ref s.InFlight) > 0);
                if (victim != null)
                {
                    victim.Disconnected = true;
                    victim.DisconnectAtPump = pumpCount;
                    victim.Cts.Cancel();
                }
            }

            nextTick += tick;
            var wait = nextTick - clock.Elapsed;
            if (wait > TimeSpan.Zero) Thread.Sleep(wait);
            else nextTick = clock.Elapsed; // fell behind: do not try to catch up
        }

        stopTicker.Cancel();
        for (var i = 0; i < 4; i++) PlayerLoopHelper.Pump(); // let the tickers and stragglers finish

        // Drift: 0.2 s period, so expected count is seconds / 0.2.
        tickerNaiveDriftMs = tickerNaiveCount == 0
            ? 0
            : (tickerNaiveLastAtSeconds - tickerNaiveCount * TickerPeriodSeconds) * 1000.0;
        tickerDeadlineDriftMs = tickerDeadlineCount == 0
            ? 0
            : (tickerDeadlineLastAtSeconds - tickerDeadlineCount * TickerPeriodSeconds) * 1000.0;
        _ = naive;
        _ = deadline;
        _ = broadcast;

        var allocated = GC.GetTotalAllocatedBytes() - allocatedBytes;
        Console.WriteLine();
        Console.WriteLine($"run: {seconds:F1} s wall, {sessionCount} sessions, {pumpCount} pumps at {TickMs} ms");
        if (pumpMsSamples.Count > 0)
        {
            var pumps = pumpMsSamples.OrderBy(x => x).ToArray();
            Console.WriteLine($"pump cost: avg {pumpTotalMs / pumpCount:F2} ms, p50 {pumps[pumps.Length / 2]:F2} ms, "
                + $"p99 {pumps[(int)(pumps.Length * 0.99)]:F2} ms, max {pumps[pumps.Length - 1]:F2} ms");
        }
        Console.WriteLine($"GC: gen0 {GC.CollectionCount(0) - gen0Before}, gen1 {GC.CollectionCount(1) - gen1Before}, "
            + $"gen2 {GC.CollectionCount(2) - gen2Before}; allocated {(GC.GetTotalAllocatedBytes() - allocatedBytes) / 1e6:F1} MB "
            + $"({(GC.GetTotalAllocatedBytes() - allocatedBytes) / pumpCount / 1024.0:F1} KB/pump)");
        var totalRequests = sessions.Sum(s => s.Sent);
        var done = sessions.Sum(s => s.Completed);
        var canceled = sessions.Sum(s => s.Canceled);
        var timedOut = sessions.Sum(s => s.TimedOut);
        var faulted = sessions.Sum(s => s.Faulted);
        Console.WriteLine($"requests: {totalRequests} sent, {done} completed, {timedOut} timed out, "
            + $"{canceled} canceled, {faulted} faulted");
        Console.WriteLine($"throughput: {totalRequests / seconds:F0} req/s, {done / seconds:F0} completed/s");
        if (latenciesMs.Count > 0)
        {
            var sorted = latenciesMs.OrderBy(x => x).ToArray();
            Console.WriteLine($"latency: p50 {sorted[sorted.Length / 2]:F1} ms, "
                + $"p95 {sorted[(int)(sorted.Length * 0.95)]:F1} ms, max {sorted[sorted.Length - 1]:F1} ms");
        }

        if (hopLatenciesMs.Count > 0)
        {
            var hops = hopLatenciesMs.OrderBy(x => x).ToArray();
            Console.WriteLine($"hop (backends do 0 ms of work): p50 {hops[hops.Length / 2]:F1} ms, "
                + $"p95 {hops[(int)(hops.Length * 0.95)]:F1} ms, min {hops[0]:F1} ms, one tick = {TickMs} ms");
        }

        var disconnects = sessions.Where(s => s.DisconnectAtPump >= 0).ToList();
        var observed = disconnects.Where(s => s.CanceledObservedAtPump >= 0).ToList();
        var ticksToObserve = observed.Count == 0
            ? -1
            : observed.Max(s => s.CanceledObservedAtPump - s.DisconnectAtPump);
        Console.WriteLine($"disconnects: {disconnects.Count} canceled, {observed.Count} observed by a handler, "
            + $"worst tick latency {ticksToObserve} ticks ({ticksToObserve * TickMs} ms)");
        Console.WriteLine($"ticker ({TickerPeriodSeconds * 1000:F0} ms period): naive {tickerNaiveCount} ticks, "
            + $"late by {tickerNaiveDriftMs:F0} ms; deadline {tickerDeadlineCount} ticks, "
            + $"late by {tickerDeadlineDriftMs:F0} ms");

    }

    // ---- assertions ------------------------------------------------------------------------
    public bool Report(ConcurrentQueue<Exception> faults)
    {
        var failures = 0;
        void Check(bool condition, string name, string detail = "")
        {
            Console.WriteLine((condition ? "PASS  " : "FAIL  ") + name + (detail.Length == 0 ? "" : " :: " + detail));
            if (!condition) failures++;
        }

        Check(offThreadResumes == 0, "every continuation ran on the world thread", "violations=" + offThreadResumes);
        Check(doubleAwaitThrew == 1, "a pooled task rejects a second await instead of aliasing");
        Check(broadcastDelivered == 50, "one result fanned out to 50 waiters", "delivered=" + broadcastDelivered);
        var handlerFaults = sessions.Sum(s => s.Faulted);
        Check(handlerFaults > 0 && faults.Count == handlerFaults,
            "a throwing handler is caught and routed to the sink",
            $"handled={handlerFaults} sunk={faults.Count}");
        Check(sessions.Sum(s => s.Sent) > handlerFaults,
            "the world kept serving after handler faults", $"{sessions.Sum(s => s.Sent)} requests total");
        Check(tickerDeadlineDriftMs < tickerNaiveDriftMs,
            "a deadline-based tick drifts less than a resume-based one at a non-aligned period",
            $"naive={tickerNaiveDriftMs:F0} ms deadline={tickerDeadlineDriftMs:F0} ms");
        // The pump is allowed to overrun one tick occasionally (a GC pause lands inside it). What must
        // hold is that the typical pump leaves the world thread free; p99 is reported, not asserted,
        // because it is the measured saturation point of this workload, not a property of the library.
        var pumpP50 = pumpMsSamples.Count == 0 ? 0 : pumpMsSamples.OrderBy(x => x).ElementAt(pumpMsSamples.Count / 2);
        var pumpP99 = pumpMsSamples.Count == 0 ? 0 : pumpMsSamples.OrderBy(x => x).ElementAt((int)(pumpMsSamples.Count * 0.99));
        Check(pumpP50 < TickMs * 0.25, "the median pump is under a quarter tick", $"p50={pumpP50:F2} ms of {TickMs} ms");
        if (pumpP99 > TickMs)
        {
            Console.WriteLine($"NOTE  pump p99 {pumpP99:F2} ms exceeds one tick at this load: the world thread is saturated");
        }

        var sessionsWithTraffic = sessions.Count(s => s.Sent > 0);
        Check(sessionsWithTraffic > 0, "traffic was generated", "sessions=" + sessionsWithTraffic);
        Check(sessions.Sum(s => s.TimedOut) > 0, "the slow backend hit its deadline",
            "timeouts=" + sessions.Sum(s => s.TimedOut));
        Check(sessions.Sum(s => s.Canceled) > 0, "a disconnect canceled in-flight work",
            "canceled=" + sessions.Sum(s => s.Canceled));
        Check(allocYield <= 0.5, "await NextTask.Yield() + resume is allocation free", $"{allocYield:F2} B/op");
        Check(allocNextTaskDelay <= 0.5, "await NextTask.Delay(1) + resume is allocation free",
            $"{allocNextTaskDelay:F2} B/op");
        Check(allocTaskDelay > 50, "bridging a BCL Task is where the per-request allocation comes from",
            $"{allocTaskDelay:F2} B/op");

        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "TRIAL PASSED" : failures + " TRIAL CHECK(S) FAILED");
        return failures == 0;
    }
}
