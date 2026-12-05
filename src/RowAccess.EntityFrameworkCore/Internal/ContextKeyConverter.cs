using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;

namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Converts a context key (text) to the type of the context property.
/// </summary>
/// <remarks>
/// Messages never include the key: it comes from the client and ends up in logs. The parse exception is not attached
/// either, because its message can contain the input.
/// </remarks>
internal static class ContextKeyConverter
{
    private static readonly ConcurrentDictionary<Type, Func<string, object>> Parsers = new();

    private static readonly MethodInfo ParseMethod =
        typeof(ContextKeyConverter).GetMethod(nameof(Parse), BindingFlags.NonPublic | BindingFlags.Static)!;

    /// <summary>
    /// Converts <paramref name="key"/> to <paramref name="target"/>: <see cref="string"/>, an enum or any
    /// <see cref="IParsable{TSelf}"/> type. Fails with a clear message instead of comparing with a wrong value.
    /// </summary>
    public static object Convert(string key, Type target)
        => Parsers.GetOrAdd(Nullable.GetUnderlyingType(target) ?? target, CreateParser)(key);

    private static Func<string, object> CreateParser(Type type)
    {
        if (type == typeof(string))
        {
            return key => key;
        }

        if (type.IsEnum)
        {
            return key => Enum.TryParse(type, key, ignoreCase: false, out var value) ? value! : throw Invalid(type);
        }

        var parsable = type.GetInterfaces().Any(i => i.IsGenericType
                                                    && i.GetGenericTypeDefinition() == typeof(IParsable<>)
                                                    && i.GetGenericArguments()[0] == type);
        return parsable
            ? ParseMethod.MakeGenericMethod(type).CreateDelegate<Func<string, object>>()
            : _ => throw new AccessControlException($"Cannot convert the context key to {type.Name}: it must implement IParsable<{type.Name}>.");
    }

    private static object Parse<T>(string key)
        where T : IParsable<T>
    {
        try
        {
            return T.Parse(key, CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            throw Invalid(typeof(T));
        }
        catch (OverflowException)
        {
            throw Invalid(typeof(T));
        }
    }

    private static AccessControlException Invalid(Type type) => new($"A context key is not a valid {type.Name}.");
}
