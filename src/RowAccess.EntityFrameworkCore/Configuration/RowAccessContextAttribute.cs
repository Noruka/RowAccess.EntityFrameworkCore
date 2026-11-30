namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Marks the property that binds a protected entity to the active context, like
/// <see cref="EntityAccessBuilder{T}.BindContext{TKey}"/>. Fluent configuration takes precedence.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class RowAccessContextAttribute : Attribute;
