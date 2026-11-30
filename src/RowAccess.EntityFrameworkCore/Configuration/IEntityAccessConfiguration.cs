namespace RowAccess.EntityFrameworkCore;

/// <summary>
/// Groups the access configuration of one entity in its own class, like EF Core's <c>IEntityTypeConfiguration&lt;T&gt;</c>.
/// Apply it with <see cref="AccessOptions.ApplyConfiguration{T}"/> or <see cref="AccessOptions.ApplyConfigurationsFromAssembly"/>.
/// </summary>
/// <typeparam name="T">The entity type.</typeparam>
public interface IEntityAccessConfiguration<T>
    where T : class
{
    /// <summary>
    /// Configures the entity.
    /// </summary>
    /// <param name="builder">The builder.</param>
    void Configure(EntityAccessBuilder<T> builder);
}
