using System.Globalization;
using System.Reflection;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Converts a context key (text) to the type of the context property.
/// </summary>
internal static class ContextKeyConverter
{
    /// <summary>
    /// Converts <paramref name="key"/> to <paramref name="target"/>: <see cref="string"/>, an enum or any
    /// <see cref="IParsable{TSelf}"/> type. Fails with a clear message instead of comparing with a wrong value.
    /// </summary>
    public static object Convert(string key, Type target)
    {
        var type = Nullable.GetUnderlyingType(target) ?? target;
        if (type == typeof(string))
        {
            return key;
        }

        if (type.IsEnum)
        {
            return Enum.TryParse(type, key, ignoreCase: false, out var value)
                ? value!
                : throw new AccessControlException($"Context key '{key}' is not a valid {type.Name}.");
        }

        var parsable = type.GetInterfaces().FirstOrDefault(i => i.IsGenericType
                                                               && i.GetGenericTypeDefinition() == typeof(IParsable<>)
                                                               && i.GetGenericArguments()[0] == type);
        if (parsable is null)
        {
            throw new AccessControlException($"Cannot convert the context key to {type.Name}: it must implement IParsable<{type.Name}>.");
        }

        var parse = type.GetMethod("Parse", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(IFormatProvider)])
                    ?? type.GetInterfaceMap(parsable).TargetMethods.First(m => m.Name.EndsWith("Parse", StringComparison.Ordinal) && m.GetParameters().Length == 2);
        try
        {
            return parse.Invoke(null, [key, CultureInfo.InvariantCulture])!;
        }
        catch (TargetInvocationException e) when (e.InnerException is FormatException or OverflowException)
        {
            throw new AccessControlException($"Context key '{key}' is not a valid {type.Name}.", e.InnerException);
        }
    }
}
