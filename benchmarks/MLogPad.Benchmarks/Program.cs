using BenchmarkDotNet.Running;

// dotnet run -c Release --project benchmarks/MLogPad.Benchmarks -- --filter '*'
BenchmarkSwitcher.FromAssembly(typeof(MLogPad.Benchmarks.BenchmarkFile).Assembly).Run(args);
