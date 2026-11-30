using BenchmarkDotNet.Running;
using RowAccess.EntityFrameworkCore.Benchmarks;

// dotnet run -c Release -- cache [provider]     -> query compilation report (Microsoft.EntityFrameworkCore meter)
// dotnet run -c Release -- --filter '*'         -> BenchmarkDotNet (ROWACCESS_BENCH_PROVIDERS=sqlite,sqlserver,postgres)
if (args is ["cache", ..])
{
    CacheReport.Run(args.Length > 1 ? args[1] : "sqlite");
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(QueryBenchmarks).Assembly).Run(args);
