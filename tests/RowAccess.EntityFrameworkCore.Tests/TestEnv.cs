using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using RowAccess.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace RowAccess.EntityFrameworkCore.Tests;

public class Department
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public string Name { get; set; } = "";
    public List<Employee> Employees { get; set; } = new();
}

public class Employee
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public string UserId { get; set; } = "";
    public int DepartmentId { get; set; }
    public string Name { get; set; } = "";
    public decimal Salary { get; set; }
    public DateOnly HiredOn { get; set; }
    public List<Vacation> Vacations { get; set; } = new();
}

public class Vacation
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public string Reason { get; set; } = "";
    public bool IsPublic { get; set; }
    public decimal Days { get; set; }
    public DateOnly StartsOn { get; set; }
    public List<VacationNote> Notes { get; set; } = new();
}

/// <summary>An unprotected entity under a protected one (for ThenInclude after a filtered collection).</summary>
public class VacationNote { public int Id { get; set; } public int VacationId { get; set; } public string Text { get; set; } = ""; }

/// <summary>An entity with a Guid context (for example a workspace): to the library, a context is not necessarily a company.</summary>
public class Document
{
    public int Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Title { get; set; } = "";
}

public class TestDb(DbContextOptions<TestDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public DbSet<Department> Departments => Set<Department>();
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<Vacation> Vacations => Set<Vacation>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<AccessGrant> Grants => Set<AccessGrant>();

    /// <summary>Pre-filtered set pattern: the filter always applies; to skip it, use Set&lt;Vacation&gt;().IgnoreAccessFilter().</summary>
    public IQueryable<Vacation> VisibleVacations => Set<Vacation>().ApplyAccessFilter();

    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;

    protected override void OnModelCreating(ModelBuilder b) => Configure(b);

    public static void Configure(ModelBuilder b)
    {
        b.Entity<Department>().ToTable("Departments");
        b.Entity<Employee>().ToTable("Employees");
        b.Entity<Vacation>().ToTable("Vacations");
        b.Entity<Document>().ToTable("Documents");
        b.Entity<VacationNote>().ToTable("VacationNotes");
        b.Entity<Vacation>().HasOne(v => v.Employee).WithMany(e => e.Vacations).HasForeignKey(v => v.EmployeeId);
        b.Entity<Department>().HasMany(d => d.Employees).WithOne().HasForeignKey(e => e.DepartmentId);
        b.Entity<AccessGrant>().ToTable("AccessGrants");

        // The tests insert explicit keys, so no provider may generate them (SQL Server would require IDENTITY_INSERT).
        b.Entity<Department>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<Employee>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<Vacation>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<VacationNote>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<Document>().Property(x => x.Id).ValueGeneratedNever();
    }
}

/// <summary>
/// The database provider of the run: ROWACCESS_PROVIDER = sqlite (default) | postgres | mysql | sqlserver. The whole suite
/// runs against it; each TestEnv creates its own database and drops it afterwards.
/// </summary>
public static class TestProvider
{
    public static string Name { get; } = (Environment.GetEnvironmentVariable("ROWACCESS_PROVIDER") ?? "sqlite").ToLowerInvariant();
    public static bool IsSqlite => Name == "sqlite";

    /// <summary>ROWACCESS_AUTOMATIC = 1 runs every TestEnv with the automatic filter (UseRowAccess) instead of the explicit mode.</summary>
    public static bool Automatic { get; } = Environment.GetEnvironmentVariable("ROWACCESS_AUTOMATIC") == "1";

    private static readonly string Pg = Environment.GetEnvironmentVariable("ROWACCESS_PG") ?? "Host=localhost;Username=postgres;Password=pg";
    private static readonly string Ms = Environment.GetEnvironmentVariable("ROWACCESS_SQLSERVER") ?? "Server=localhost;User Id=sa;Password=Pass@word1;TrustServerCertificate=true";
    private static readonly string My = Environment.GetEnvironmentVariable("ROWACCESS_MYSQL") ?? "Server=localhost;User=root;Password=my";

    /// <summary>The SQL without the parameter value lines each provider prints in ToQueryString() (SQL Server prints DECLARE).</summary>
    public static string SqlBody(string sql) => string.Join("\n", sql.Split('\n')
        .Where(l => !l.StartsWith(".param") && !l.StartsWith("-- @") && !l.StartsWith("SET @") && !l.StartsWith("DECLARE @")));

    /// <summary>ROWACCESS_COLLECTION_MODE = MultipleParameters | Parameter | Constant (only for provider testing).</summary>
    public static ParameterTranslationMode? CollectionMode { get; } =
        Enum.TryParse<ParameterTranslationMode>(Environment.GetEnvironmentVariable("ROWACCESS_COLLECTION_MODE"), out var m) ? m : null;

    public static void Use(DbContextOptionsBuilder b, SqliteConnection? sqlite, string database)
    {
        switch (Name)
        {
            case "postgres": b.UseNpgsql($"{Pg};Database={database}"); break;
            case "sqlserver": b.UseSqlServer($"{Ms};Database={database}"); break;
            case "mysql":
                var cs = $"{My};Database={database}";
                b.UseMySql(cs, new MySqlServerVersion(new Version(8, 0, 36)), my =>
                {
                    // Recommended MySQL setting: the Microting fork inlines collections as constants otherwise.
                    my.UseParameterizedCollectionMode(CollectionMode ?? ParameterTranslationMode.MultipleParameters);
                });
                break;
            default: b.UseSqlite(sqlite!); break;
        }
    }
}

public sealed class TestEnv : IDisposable
{
    public SqliteConnection? Conn { get; }
    private readonly string _database = "ra_" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>Applies this environment's provider and database (for test-specific contexts).</summary>
    public DbContextOptionsBuilder UseDatabase(DbContextOptionsBuilder b) { TestProvider.Use(b, Conn, _database); return b; }
    public AccessOptions Options { get; }
    public AccessQueryInterceptor? Interceptor { get; }
    private readonly List<string> _compileLog = new();
    private readonly DbContextOptions<TestDb> _dbo;

    public int CompileCount { get { lock (_compileLog) return _compileLog.Count(m => m.Contains("QueryCompilationStarting")); } }
    /// <summary>The text of the executed SQL commands (to count queries).</summary>
    public IReadOnlyList<string> Commands { get { lock (_compileLog) return _compileLog.Where(m => m.Contains("CommandExecuted")).ToList(); } }

    public TestEnv(Action<AccessOptions>? tweak = null,
                    Action<EntityAccessBuilder<Vacation>>? vacationExtra = null,
                    bool registerInterceptor = true,
                    bool? automatic = null)
    {
        Options = BuildOptions(vacationExtra);
        tweak?.Invoke(Options);

        if (TestProvider.IsSqlite)
        {
            Conn = new SqliteConnection("DataSource=:memory:");
            Conn.Open();
        }

        var ob = new DbContextOptionsBuilder<TestDb>();
        TestProvider.Use(ob, Conn, _database);
        ob.LogTo(m => { lock (_compileLog) _compileLog.Add(m); },
                   new[] { CoreEventId.QueryCompilationStarting, RelationalEventId.CommandExecuted }, LogLevel.Debug)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning).Throw(CoreEventId.FirstWithoutOrderByAndFilterWarning));
        if (registerInterceptor)
        {
            Interceptor = new AccessQueryInterceptor(Options);
            if (automatic ?? TestProvider.Automatic)
            {
                ob.UseRowAccess(Interceptor, new AccessSaveChangesInterceptor(Options));
            }
            else
            {
                ob.AddInterceptors(Interceptor, new AccessSaveChangesInterceptor(Options));
            }
        }
        _dbo = ob.Options;

        using var seed = new TestDb(_dbo, new AccessContext { Bypass = true }, Options);
        seed.Database.EnsureCreated();
        Seed(seed);
    }

    public static readonly Guid WorkspaceA = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff");
    public static readonly Guid WorkspaceB = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    private static AccessOptions BuildOptions(Action<EntityAccessBuilder<Vacation>>? vacationExtra)
        => new AccessOptions()
            .EntityNames(EntityNameStyle.TypeName)
            .Scope<Employee>("own", nameof(Employee.UserId), nameof(Employee.Id), nameof(Employee.CompanyId))
            .Scope<Employee>("department", nameof(Employee.UserId), nameof(Employee.DepartmentId), nameof(Employee.CompanyId))
            .Entity<Vacation>(e =>
            {
                e.Read("vacations.read").Create("vacations.create").Update("vacations.update").Delete("vacations.delete")
                 .BindContext(v => v.CompanyId)
                 .Scope("own", v => v.EmployeeId)
                 .Scope("department", v => v.Employee.DepartmentId);
                vacationExtra?.Invoke(e);
            })
            .Entity<Document>("document", e => e.Permission("documents.read").BindContext(d => d.WorkspaceId))
            .Entity<Employee>(e => e.Permission("employees.read").BindContext(x => x.CompanyId)
                 .Scope("own", x => x.Id)
                 .Scope("department", x => x.DepartmentId));

    private static void Seed(TestDb db)
    {
        db.Departments.AddRange(
            new Department { Id = 1, CompanyId = 1, Name = "Eng" },
            new Department { Id = 2, CompanyId = 1, Name = "Ops" },
            new Department { Id = 3, CompanyId = 2, Name = "Sales" });

        db.Employees.AddRange(
            new Employee { Id = 1, CompanyId = 1, UserId = "ana", DepartmentId = 1, Name = "Ana", Salary = 3000 },
            new Employee { Id = 2, CompanyId = 1, UserId = "bea", DepartmentId = 1, Name = "Bea", Salary = 2800 },
            new Employee { Id = 3, CompanyId = 1, UserId = "carl", DepartmentId = 2, Name = "Carl", Salary = 2500 },
            new Employee { Id = 4, CompanyId = 2, UserId = "dani", DepartmentId = 3, Name = "Dani", Salary = 2700 },
            new Employee { Id = 5, CompanyId = 2, UserId = "ana", DepartmentId = 3, Name = "Ana (Sales)", Salary = 3100 });

        db.Vacations.AddRange(
            new Vacation { Id = 1, CompanyId = 1, EmployeeId = 1, Reason = "Wedding", IsPublic = false },
            new Vacation { Id = 2, CompanyId = 1, EmployeeId = 1, Reason = "Trip", IsPublic = true },
            new Vacation { Id = 3, CompanyId = 1, EmployeeId = 2, Reason = "Sick leave", IsPublic = false },
            new Vacation { Id = 4, CompanyId = 1, EmployeeId = 3, Reason = "Holiday", IsPublic = false },
            new Vacation { Id = 5, CompanyId = 2, EmployeeId = 4, Reason = "Surgery", IsPublic = false },
            new Vacation { Id = 6, CompanyId = 2, EmployeeId = 5, Reason = "Summer", IsPublic = false });

        db.Set<VacationNote>().AddRange(
            new VacationNote { Id = 1, VacationId = 1, Text = "note 1" },
            new VacationNote { Id = 2, VacationId = 3, Text = "note 3" });
        db.Documents.AddRange(
            new Document { Id = 1, WorkspaceId = WorkspaceA, Title = "A1" },
            new Document { Id = 2, WorkspaceId = WorkspaceA, Title = "A2" },
            new Document { Id = 3, WorkspaceId = WorkspaceB, Title = "B1" });

        const string vac = "vacations.read", emp = "employees.read";
        db.Grants.AddRange(
            // Company 1: users see their department; Reason is hidden
            AccessGrant.Create("u:ana", "1", vac, nameof(Vacation), AccessRule.ForScope("department", "Reason")),
            AccessGrant.Create("u:bea", "1", vac, nameof(Vacation), AccessRule.ForScope("department", "Reason")),
            AccessGrant.Create("u:carl", "1", vac, nameof(Vacation), AccessRule.ForScope("department", "Reason")),
            // Company 2: Ana only sees her own, Reason visible
            AccessGrant.Create("u:ana", "2", vac, nameof(Vacation), AccessRule.ForScope("own")),
            // HR by role, company 1 only
            AccessGrant.Create("r:hr", "1", vac, nameof(Vacation), AccessRule.All()),
            // Explicit values (specific keys)
            AccessGrant.Create("u:luis", "1", vac, nameof(Vacation), AccessRule.ForValues("Id", new[] { 1, 3, 4 })),
            // M2M app: every company (null ContextKey)
            AccessGrant.Create("m:payroll", null, vac, nameof(Vacation), AccessRule.All()),
            // Employees: Ana only herself; Bea her department without Salary
            AccessGrant.Create("u:ana", "1", emp, nameof(Employee), AccessRule.ForScope("own")),
            AccessGrant.Create("u:bea", "1", emp, nameof(Employee), AccessRule.ForScope("department", "Salary")));
        db.SaveChanges();
    }

    /// <summary>Adds grants after seeding (for single-test scenarios).</summary>
    public void AddGrants(params AccessGrant[] grants)
    {
        using var db = new TestDb(_dbo, new AccessContext { Bypass = true }, Options);
        db.Grants.AddRange(grants);
        db.SaveChanges();
    }

    /// <summary>Several active contexts at once.</summary>
    public TestDb AsMany(string user, string[] contexts, string[]? roles = null, SubjectKind kind = SubjectKind.User)
    {
        var ac = new AccessContext { Subject = new AccessSubject(user, kind, roles), ContextKeys = contexts };
        using (var loader = new TestDb(_dbo, new AccessContext { Bypass = true }, Options))
            ac.LoadGrantsAsync(new EfAccessGrantStore(loader)).GetAwaiter().GetResult();
        return new TestDb(_dbo, ac, Options);
    }

    public DbContextOptions<TestDb> DbOptions => _dbo;

    public TestDb AsBypass() => new(_dbo, new AccessContext { Bypass = true }, Options);

    public TestDb As(string? user, string? ctx, string[]? roles = null, SubjectKind kind = SubjectKind.User)
    {
        var ac = new AccessContext
        {
            Subject = user is null ? null : new AccessSubject(user, kind, roles),
            ContextKey = ctx
        };
        using (var loader = new TestDb(_dbo, new AccessContext { Bypass = true }, Options))
            ac.LoadGrantsAsync(new EfAccessGrantStore(loader)).GetAwaiter().GetResult();
        return new TestDb(_dbo, ac, Options);
    }

    public void Dispose()
    {
        if (TestProvider.IsSqlite) { Conn!.Dispose(); return; }
        using var db = new TestDb(_dbo, new AccessContext { Bypass = true }, Options);
        db.Database.EnsureDeleted();
    }
}
