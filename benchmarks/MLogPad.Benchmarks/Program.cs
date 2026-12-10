using BenchmarkDotNet.Running;

// dotnet run -c Release --project benchmarks/MLogPad.Benchmarks -- --filter '*'
// GUI latencies (headless, not BenchmarkDotNet): dotnet run -c Release --project benchmarks/MLogPad.Benchmarks -- gui [--sizes 1,5,10] [--nav-only]
if (args.Length > 0 && args[0] == "gui")
    return MLogPad.Benchmarks.GuiBenchmarks.Run(args[1..]);
BenchmarkSwitcher.FromAssembly(typeof(MLogPad.Benchmarks.BenchmarkFile).Assembly).Run(args);
return 0;
