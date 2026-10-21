// Host harness entry point: `tests` (default) runs the behavior suite, `bench` runs the benchmarks.

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "bench") return Bench.Run();
        return Tests.Run();
    }
}
