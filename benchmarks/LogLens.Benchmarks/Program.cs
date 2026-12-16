using BenchmarkDotNet.Running;

// dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- --filter '*'
// GUI latencies (headless, not BenchmarkDotNet): dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- gui [--sizes 1,5,10] [--nav-only]
if (args.Length > 0 && args[0] == "gui")
    return LogLens.Benchmarks.GuiBenchmarks.Run(args[1..]);
// Terminal viewer latencies (headless Terminal.Gui, not BenchmarkDotNet): dotnet run -c Release --project benchmarks/LogLens.Benchmarks -- tui [--sizes 1,10] [--startup <path of loglens>]
if (args.Length > 0 && args[0] == "tui")
    return LogLens.Benchmarks.TuiBenchmarks.Run(args[1..]);
BenchmarkSwitcher.FromAssembly(typeof(LogLens.Benchmarks.BenchmarkFile).Assembly).Run(args);
return 0;
