using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>Logs (ILogger), metrics (Meter) and traces (ActivitySource) emitted by RowAccess.</summary>
public class DiagnosticsTests
{
    private const string Update = "vacations.update";

    [Fact]
    public void Logs_go_to_the_logger_factory_of_the_DbContext_with_stable_event_ids()
    {
        using var env = new TestEnv();
        var logs = new LogCollector();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        using (var ana = Create(env, factory, "ana", "1"))
        {
            _ = ana.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList();
            Assert.Throws<UnguardedQueryException>(() => ana.Vacations.ToList());
        }

        var built = Assert.Single(logs.Entries, e => e.Id.Id == RowAccessEventIds.FilterBuilt);
        Assert.Equal(LogLevel.Debug, built.Level);
        Assert.Equal(nameof(RowAccessEventIds.FilterBuilt), built.Id.Name);
        Assert.Equal(RowAccessDiagnostics.LoggerCategory, built.Category);
        Assert.Contains("'Vacation' (Read): Rules, 1 denied column(s)", built.Message, StringComparison.Ordinal);
        Assert.Contains(logs.Entries, e => e.Id.Id == RowAccessEventIds.NavigationFilterBuilt && e.Message.Contains("navigated from Vacation", StringComparison.Ordinal));

        var rejected = Assert.Single(logs.Entries, e => e.Id.Id == RowAccessEventIds.QueryRejected);
        Assert.Equal(LogLevel.Warning, rejected.Level);
        Assert.Null(rejected.Exception);
        Assert.Contains(nameof(UnguardedQueryException), rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Denied_writes_are_logged_as_warnings()
    {
        using var env = new TestEnv();
        env.AddGrants(AccessGrant.Create("u:ana", "2", Update, nameof(Vacation), AccessRule.ForScope("own")));
        var logs = new LogCollector();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));

        using (var ana = Create(env, factory, "ana", "2"))
        {
            var mine = ana.Vacations.ApplyAccessFilter().Single(v => v.Id == 6);
            mine.EmployeeId = 4;
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        var denied = Assert.Single(logs.Entries, e => e.Id.Id == RowAccessEventIds.WriteDenied);
        Assert.Equal(LogLevel.Warning, denied.Level);
        Assert.Contains("Update denied on 'Vacation'", denied.Message, StringComparison.Ordinal);
        Assert.Contains("Behavior: Throw", denied.Message, StringComparison.Ordinal);
        var validated = Assert.Single(logs.Entries, e => e.Id.Id == RowAccessEventIds.WritesValidated);
        Assert.Contains("1 denied", validated.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Metrics_follow_OpenTelemetry_naming_and_tags()
    {
        using var env = new TestEnv(o => o.OnWriteDenied = _ => WriteDeniedBehavior.Skip);
        env.AddGrants(AccessGrant.Create("u:ana", "2", Update, nameof(Vacation), AccessRule.ForScope("own")));
        var measurements = new ConcurrentBag<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == RowAccessDiagnostics.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) => measurements.Add((i.Name, v, ToDictionary(tags))));
        listener.SetMeasurementEventCallback<double>((i, v, tags, _) => measurements.Add((i.Name, v, ToDictionary(tags))));
        listener.Start();

        using (var ana = env.As("ana", "2"))
        {
            var mine = ana.Vacations.ApplyAccessFilter().Single(v => v.Id == 6);
            mine.EmployeeId = 4;
            ana.SaveChanges();
        }

        using (var nobody = env.As("nobody", "2"))
        {
            Assert.Empty(nobody.Vacations.ApplyAccessFilter().ToList());
        }

        Assert.Contains(measurements, m => m.Name == "rowaccess.filter.decisions"
            && Tag(m.Tags, "rowaccess.entity") == "Vacation" && Tag(m.Tags, "rowaccess.action") == "read"
            && Tag(m.Tags, "rowaccess.decision") == "rules" && m.Tags["rowaccess.navigation"] is false);
        Assert.Contains(measurements, m => m.Name == "rowaccess.filter.decisions"
            && Tag(m.Tags, "rowaccess.entity") == "Vacation" && Tag(m.Tags, "rowaccess.decision") == "no_grants");
        Assert.Contains(measurements, m => m.Name == "rowaccess.filter.duration" && m.Value > 0 && Tag(m.Tags, "rowaccess.entity") == "Vacation");
        Assert.Contains(measurements, m => m.Name == "rowaccess.write.checks" && Tag(m.Tags, "rowaccess.action") == "update");
        Assert.Contains(measurements, m => m.Name == "rowaccess.write.denied"
            && Tag(m.Tags, "rowaccess.entity") == "Vacation" && Tag(m.Tags, "rowaccess.action") == "update"
            && Tag(m.Tags, "rowaccess.write.behavior") == "skip");
        Assert.Contains(measurements, m => m.Name == "rowaccess.write.validation.duration" && m.Value > 0);
        Assert.Contains(measurements, m => m.Name == "rowaccess.grants.load.duration" && !m.Tags.ContainsKey("error.type"));
        Assert.Contains(measurements, m => m.Name == "rowaccess.grants.loaded");
    }

    [Fact]
    public async Task Rejected_queries_are_counted_by_error_type()
    {
        using var env = new TestEnv(automatic: false);
        var types = new ConcurrentBag<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument is { Name: "rowaccess.query.rejected", Meter.Name: RowAccessDiagnostics.MeterName })
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => types.Add(ToDictionary(tags)["error.type"] as string));
        listener.Start();

        using var ana = env.As("ana", "1");
        await Assert.ThrowsAsync<UnguardedQueryException>(() => ana.Vacations.ToListAsync());

        Assert.Contains(typeof(UnguardedQueryException).FullName, types);
    }

    [Fact]
    public async Task Activities_are_created_under_the_current_activity()
    {
        using var env = new TestEnv();
        var stopped = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == RowAccessDiagnostics.ActivitySourceName || s.Name == "test",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Add,
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("test");
        using var parent = source.StartActivity("request")!;

        var access = new AccessContext { Subject = new AccessSubject("ana"), ContextKey = "1" };
        await access.LoadGrantsAsync(new InMemoryAccessGrantStore(
            [AccessGrant.Create("u:ana", "1", "vacations.read", nameof(Vacation), AccessRule.ForScope("own"))]));
        using (var db = new TestDb(env.DbOptions, access, env.Options))
        {
            _ = await db.Vacations.ApplyAccessFilter().Select(v => v.Id).ToListAsync();
        }

        var mine = stopped.Where(a => a.ParentSpanId == parent.SpanId).ToList();
        var load = Assert.Single(mine, a => a.OperationName == "rowaccess.grants.load");
        Assert.Equal(1, load.GetTagItem("rowaccess.grants.count"));
        var filter = Assert.Single(mine, a => a.OperationName == "rowaccess.filter");
        Assert.Equal(ActivityKind.Internal, filter.Kind);
        Assert.Equal("Vacation", filter.GetTagItem("rowaccess.entity"));
        Assert.Equal("read", filter.GetTagItem("rowaccess.action"));
        Assert.Equal("rules", filter.GetTagItem("rowaccess.decision"));
    }

    private static TestDb Create(TestEnv env, ILoggerFactory factory, string user, string context)
    {
        var builder = new DbContextOptionsBuilder<TestDb>();
        env.UseDatabase(builder);
        builder.UseLoggerFactory(factory)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .AddInterceptors(new AccessQueryInterceptor(env.Options), new AccessSaveChangesInterceptor(env.Options));
        using var seed = env.As(user, context);
        return new TestDb(builder.Options, seed.AccessContext, env.Options);
    }

    private static Dictionary<string, object?> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var result = new Dictionary<string, object?>();
        foreach (var tag in tags)
        {
            result[tag.Key] = tag.Value;
        }

        return result;
    }

    private static string? Tag(Dictionary<string, object?> tags, string key) => tags.TryGetValue(key, out var value) ? value as string : null;

    private sealed record LogEntry(string Category, LogLevel Level, EventId Id, string Message, Exception? Exception);

    private sealed class LogCollector : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Queue { get; } = new();

        public IReadOnlyList<LogEntry> Entries => Queue.Where(e => e.Category == RowAccessDiagnostics.LoggerCategory).ToList();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Queue);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<LogEntry> queue) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => queue.Enqueue(new LogEntry(category, logLevel, eventId, formatter(state, exception), exception));
        }
    }
}
