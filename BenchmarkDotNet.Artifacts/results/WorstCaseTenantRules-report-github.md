```

BenchmarkDotNet v0.15.8, macOS 27.0.1 (26A434) [Darwin 27.0.0]
Apple M4, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.402
  [Host]   : .NET 10.0.13 (10.0.13, 10.0.1326.50504), Arm64 RyuJIT armv8.0-a
  ShortRun : .NET 10.0.13 (10.0.13, 10.0.1326.50504), Arm64 RyuJIT armv8.0-a

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method        | Mean           | Error        | StdDev      | Gen0      | Gen1      | Allocated   |
|-------------- |---------------:|-------------:|------------:|----------:|----------:|------------:|
| Evaluate_warm |       908.2 μs |     104.5 μs |     5.73 μs |   54.6875 |   16.6016 |   448.76 KB |
| Compile_cold  | 1,017,267.0 μs | 173,006.8 μs | 9,483.09 μs | 9000.0000 | 3000.0000 | 81047.08 KB |
