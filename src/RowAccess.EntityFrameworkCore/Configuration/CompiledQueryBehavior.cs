namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// What happens when a compiled query (<c>EF.CompileQuery</c> or <c>EF.CompileAsyncQuery</c>) reads a protected entity.
/// </summary>
/// <remarks>
/// EF Core compiles these queries once and reuses the result for every DbContext, so the subject's filter cannot be part of
/// the compiled query. Compiled queries on unprotected entities are not affected. Only applies when RowAccess is registered
/// with <c>UseRowAccess</c>; with only the interceptors, compiled queries on protected entities always throw.
/// </remarks>
public enum CompiledQueryBehavior
{
    /// <summary>Throw <see cref="UnguardedQueryException"/> when the query runs. This is the default.</summary>
    Throw,

    /// <summary>
    /// Run the query through the regular query pipeline with the access filter of the current subject, exactly as if it had
    /// not been compiled. The result is safe, but the query loses the performance benefit of compilation: on each execution
    /// EF Core extracts the parameters and looks the query up in its cache.
    /// </summary>
    Filter,

    /// <summary>
    /// Run the query without any access filter, as compiled by EF Core. <b>Every row and column of the protected entities
    /// is visible to every subject.</b> Every execution is reported through <see cref="AccessEvents.OnAfterAccessFilter"/>
    /// with <see cref="AccessDecisions.CompiledUnfiltered"/> so it can be audited. Only use it for compiled queries that do
    /// not expose data the subject must not see.
    /// </summary>
    AllowUnfiltered,
}
