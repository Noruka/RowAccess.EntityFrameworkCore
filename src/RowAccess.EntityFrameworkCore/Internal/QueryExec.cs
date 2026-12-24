using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;

namespace RowAccess.EntityFrameworkCore;

/// <summary>Runs a scalar query (Any, FirstOrDefault...) synchronously or asynchronously.</summary>
internal static class QueryExec
{
    private static readonly MethodInfo ExecuteSync = typeof(IQueryProvider).GetMethods()
        .Single(m => m.Name == nameof(IQueryProvider.Execute) && m.IsGenericMethod);
    private static readonly MethodInfo ExecuteAsyncMethod = typeof(IAsyncQueryProvider)
        .GetMethod(nameof(IAsyncQueryProvider.ExecuteAsync))!;

    public static async ValueTask<object?> Scalar(DbContext db, Expression query, Type type, bool isAsync, CancellationToken ct)
    {
        var provider = db.GetService<IAsyncQueryProvider>();
        if (!isAsync)
        {
            return ExecuteSync.MakeGenericMethod(type).InvokeDirect(provider, query);
        }

        var task = (Task)ExecuteAsyncMethod.MakeGenericMethod(typeof(Task<>).MakeGenericType(type)).InvokeDirect(provider, query, ct)!;
        await task.ConfigureAwait(false);
        return task.GetType().GetProperty(nameof(Task<object>.Result))!.GetValue(task);
    }
}
