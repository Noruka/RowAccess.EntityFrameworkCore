using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq.Expressions;
using BenchmarkDotNet.Attributes;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>
/// The CPU cost of building an access filter (no database round trip): without listeners, and with a MeterListener and an
/// ActivityListener that record everything, as an OpenTelemetry exporter would. Run it on an older commit to compare.
/// </summary>
[Config(typeof(BenchConfig))]
public class DiagnosticsBenchmarks
{
    private const string Name = "RowAccess.EntityFrameworkCore";
    private BenchEnvironment _env = null!;
    private BenchDb _db = null!;
    private MeterListener? _meters;
    private ActivityListener? _activities;
    private long _measurements;

    [Params(false, true)]
    public bool Listening { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _env = new BenchEnvironment("sqlite");
        _db = _env.Create(Mode.Explicit, BenchEnvironment.As(1, [BenchEnvironment.Grant(1, AccessRule.ForValues(nameof(Item.OwnerId), BenchEnvironment.OwnersOf(1)))]));
        if (!Listening)
        {
            return;
        }

        _meters = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == Name)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meters.SetMeasurementEventCallback<long>((_, _, _, _) => Interlocked.Increment(ref _measurements));
        _meters.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref _measurements));
        _meters.Start();
        _activities = new ActivityListener
        {
            ShouldListenTo = s => s.Name == Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _ => Interlocked.Increment(ref _measurements),
        };
        ActivitySource.AddActivityListener(_activities);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _meters?.Dispose();
        _activities?.Dispose();
        _db.Dispose();
        _env.Dispose();
    }

    [Benchmark(Description = "Build the access filter (ApplyAccessFilter)")]
    public Expression BuildFilter() => _db.Items.ApplyAccessFilter().Expression;
}
