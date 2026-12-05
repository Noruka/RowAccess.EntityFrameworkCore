using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Options extension added by <c>UseRowAccess</c>. It clears the
/// access context of an <see cref="IPoolableAccessDbContext"/> when EF Core returns the instance to the pool, so the next
/// lease never inherits the previous subject even if the application forgets to clear it.
/// </summary>
internal sealed class RowAccessOptionsExtension : IDbContextOptionsExtension
{
    private DbContextOptionsExtensionInfo? _info;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    // IResettableService allows multiple registrations: EF Core resets all of them when a pooled context is returned.
    public void ApplyServices(IServiceCollection services)
        => new EntityFrameworkServicesBuilder(services).TryAdd<IResettableService, PooledAccessReset>();

    public void Validate(IDbContextOptions options)
    {
    }

    private sealed class PooledAccessReset(ICurrentDbContext current) : IResettableService
    {
        public void ResetState()
        {
            if (current.Context is IPoolableAccessDbContext poolable)
            {
                poolable.SetAccessContext(null);
            }
        }

        public Task ResetStateAsync(CancellationToken cancellationToken = default)
        {
            ResetState();
            return Task.CompletedTask;
        }
    }

    private sealed class ExtensionInfo(IDbContextOptionsExtension extension) : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "";

        public override int GetServiceProviderHashCode() => 0;

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) => other is ExtensionInfo;

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) => debugInfo["RowAccess"] = "1";
    }
}
