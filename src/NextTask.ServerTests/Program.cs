// Manual-build (server) regression harness: `tests` (default) runs the behavior suite, `bench` prints
// the cost table. No UnityEngine stub, no editor: this is the same Runtime sources compiled with
// NEXTTASK_NETCORE, driven by PlayerLoopHelper.InitializeManual()/Pump().

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "bench") return Bench.Run();
        return Tests.Run();
    }
}
