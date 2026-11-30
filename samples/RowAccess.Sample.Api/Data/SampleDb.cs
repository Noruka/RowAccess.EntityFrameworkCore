using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using RowAccess.Sample.Api.Domain;

namespace RowAccess.Sample.Api.Data;

public class SampleDb(DbContextOptions<SampleDb> options, IAccessContext accessContext, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<Vacation> Vacations => Set<Vacation>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<AccessGrant> AccessGrants => Set<AccessGrant>();

    public IAccessContext AccessContext => accessContext;
    public AccessOptions AccessOptions => accessOptions;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Department>().ToTable("Departments");
        modelBuilder.Entity<Employee>().ToTable("Employees");
        modelBuilder.Entity<Vacation>().ToTable("Vacations");
        modelBuilder.Entity<Expense>().ToTable("Expenses");
        modelBuilder.Entity<AccessGrant>().ToTable("AccessGrants");
        modelBuilder.Entity<Department>().HasMany(d => d.Employees).WithOne(e => e.Department).HasForeignKey(e => e.DepartmentId);
        modelBuilder.Entity<Vacation>().HasOne(v => v.Employee).WithMany(e => e.Vacations).HasForeignKey(v => v.EmployeeId);
        modelBuilder.Entity<Expense>().HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId);
    }
}
