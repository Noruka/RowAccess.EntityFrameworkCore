using System.Reflection;

namespace RowAccess.EntityFrameworkCore;

internal static class ReflectionExtensions
{
    /// <summary>
    /// Invokes a method without wrapping what it throws in <see cref="TargetInvocationException"/>, so callers see the
    /// documented exceptions.
    /// </summary>
    public static object? InvokeDirect(this MethodInfo method, object? target, params object?[] arguments)
        => method.Invoke(target, BindingFlags.DoNotWrapExceptions, binder: null, arguments, culture: null);
}
