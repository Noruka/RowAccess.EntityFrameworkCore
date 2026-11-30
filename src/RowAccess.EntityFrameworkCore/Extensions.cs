using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace RowAccess.EntityFrameworkCore;

public static class AccessQueryableExtensions
{
    /// <summary>db.Vacations.ApplyAccessFilter(): el DbContext debe implementar IAccessDbContext.</summary>
    public static IQueryable<T> ApplyAccessFilter<T>(this DbSet<T> set) where T : class
        => set.ApplyAccessFilter(AccessAction.Read);

    /// <summary>Filtro de una acción concreta. Update/Delete solo valen como origen de ExecuteUpdate/ExecuteDelete.</summary>
    public static IQueryable<T> ApplyAccessFilter<T>(this DbSet<T> set, AccessAction action) where T : class
    {
        var db = ((IInfrastructure<IServiceProvider>)set).GetService<ICurrentDbContext>().Context;
        if (db is not IAccessDbContext adb)
            throw new InvalidOperationException($"{db.GetType().Name} debe implementar IAccessDbContext para usar ApplyAccessFilter() sin argumentos.");
        return AccessFilterBuilder.Apply(set, db, adb.AccessContext ?? EmptyAccessContext.Instance, adb.AccessOptions, action);
    }

    /// <summary>Salta el filtro (como IgnoreQueryFilters). Solo si AccessOptions.CanIgnoreAccessFilter lo permite para el
    /// contexto actual; se notifica en OnAfterAccessFilter (Decision = "Ignored"). Pensado para el patrón de DbSets ya filtrados:
    /// <c>public IQueryable&lt;Vacation&gt; Vacations =&gt; Set&lt;Vacation&gt;().ApplyAccessFilter();</c> y
    /// <c>db.Set&lt;Vacation&gt;().IgnoreAccessFilter()</c> cuando haga falta.</summary>
    public static IQueryable<T> IgnoreAccessFilter<T>(this DbSet<T> set) where T : class
    {
        var db = ((IInfrastructure<IServiceProvider>)set).GetService<ICurrentDbContext>().Context;
        if (db is not IAccessDbContext adb)
            throw new InvalidOperationException($"{db.GetType().Name} debe implementar IAccessDbContext.");
        return AccessFilterBuilder.Apply(set, db, adb.AccessContext ?? EmptyAccessContext.Instance, adb.AccessOptions, ignore: true);
    }

    /// <summary>Sobrecarga explícita (jobs, tests, o consultas ya compuestas).</summary>
    public static IQueryable<T> ApplyAccessFilter<T>(this IQueryable<T> query, DbContext db, IAccessContext access, AccessOptions options)
        where T : class
        => AccessFilterBuilder.Apply(query, db, access, options);
}

public static class AccessDbContextExtensions
{
    /// <summary>AccessOptions registradas en el DbContext a través de su AccessQueryInterceptor (útil en contextos con pooling,
    /// cuyo constructor solo recibe DbContextOptions).</summary>
    public static AccessOptions GetAccessOptions(this DbContext db)
        => db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors?
               .OfType<AccessQueryInterceptor>().FirstOrDefault()?.Options
           ?? throw new InvalidOperationException("Falta registrar AccessQueryInterceptor en el DbContext.");
}

/// <summary>Fábrica scoped sobre el pool (singleton): cada instancia prestada recibe el IAccessContext del scope actual.
/// Patrón de MS Learn "Managing state in pooled contexts".</summary>
public sealed class AccessDbContextFactory<TContext>(IDbContextFactory<TContext> pool, IAccessContext access)
    where TContext : DbContext, IPoolableAccessDbContext
{
    public TContext CreateDbContext()
    {
        var db = pool.CreateDbContext();
        db.SetAccessContext(access);
        return db;
    }
}
