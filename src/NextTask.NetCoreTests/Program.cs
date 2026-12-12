// Host harness entry point: `tests` (default) runs the behavior suite, `bench` runs the benchmarks.

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "bench") return Bench.Run();
        if (args.Length > 0 && args[0] == "probe") return Probe.Run();
        if (args.Length > 0 && args[0] == "delaypump") return Probe.RunDelayPump();
        if (args.Length > 0 && args[0] == "delaymem") return Probe.RunDelayMemory();
        if (args.Length > 0 && args[0] == "mixpump") return Probe.RunMixedPump();
        if (args.Length > 0 && args[0] == "uninit") return Tests.RunUninitializedProbe();
        if (args.Length > 0 && args[0] == "looprepair") return Tests.RunLoopRepairProbe();
        if (args.Length > 0 && args[0] == "raceuninit") return Tests.RunRaceUninitializedProbe();
        if (args.Length > 0 && args[0] == "il2cppdefer") return Tests.RunIl2CppDeferProbe();
        return Tests.Run();
    }
}
