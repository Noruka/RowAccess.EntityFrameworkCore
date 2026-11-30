using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Jobs;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// A shorter job than the default (one launch, 3 warmups, 12 iterations), with allocations and GitHub tables.
/// ROWACCESS_BENCH_DRY=1 runs every benchmark once, to check that the suite works.
/// </summary>
public sealed class BenchConfig : ManualConfig
{
    public BenchConfig()
    {
        AddJob(Environment.GetEnvironmentVariable("ROWACCESS_BENCH_DRY") == "1"
            ? Job.Dry
            : Job.Default.WithLaunchCount(1).WithWarmupCount(3).WithIterationCount(12));
        AddDiagnoser(MemoryDiagnoser.Default);
        AddExporter(MarkdownExporter.GitHub);
        AddColumn(StatisticColumn.Median);
        HideColumns(Column.Error, Column.RatioSD, Column.Gen1, Column.Gen2);
        SummaryStyle = BenchmarkDotNet.Reports.SummaryStyle.Default.WithRatioStyle(RatioStyle.Percentage);
    }
}

/// <summary>The providers to run: ROWACCESS_BENCH_PROVIDERS (comma separated), all three by default.</summary>
public static class Providers
{
    public static IEnumerable<string> All { get; } =
        (Environment.GetEnvironmentVariable("ROWACCESS_BENCH_PROVIDERS") ?? "sqlite,sqlserver,postgres")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
