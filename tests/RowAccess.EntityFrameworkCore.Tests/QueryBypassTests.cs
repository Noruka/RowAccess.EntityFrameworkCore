using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>
/// Query shapes that must not skip the access rules: string Include, EF.Property on navigations, AutoInclude of protected
/// entities (a model error), entities handed to client code, ExecuteUpdate setters, ExecuteDelete cascades and predicates
/// nested in projections. Each test runs in the explicit and the automatic mode.
/// </summary>
public class QueryBypassTests
{
    [Theory, InlineData(false), InlineData(true)]
    public void String_Include_cannot_reach_a_protected_entity(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var ana = env.As("ana");

        Assert.Throws<UnguardedQueryException>(() => ana.Set<QbOrder>().ApplyAccessFilter().Include("Customer").ToList());
        Assert.Throws<UnguardedQueryException>(() => ana.Set<QbCustomer>().ApplyAccessFilter().Include("Orders").ToList());
        Assert.Throws<UnguardedQueryException>(() => ana.Set<QbTag>().Include("Orders").ToList());          // skip navigation
        Assert.Throws<UnguardedQueryException>(() => ana.Set<QbRegion>().Include("Depts.Emps").ToList());   // through an unprotected entity
        if (automatic)
        {
            Assert.Throws<UnguardedQueryException>(() => ana.Set<QbOrder>().Include("Customer").ToList());   // unmarked
            Assert.Throws<UnguardedQueryException>(() => ana.Set<QbCustomer>().Include("Orders").ToList());
        }

        Assert.Single(ana.Set<QbRegion>().Include("Depts").Single().Depts);
        var customer = ana.Set<QbCustomer>().ApplyAccessFilter().Include(c => c.Orders).Single();
        Assert.Equal(new[] { 3 }, customer.Orders.Select(o => o.Id).ToArray()); // the lambda Include is still filtered
    }

    [Theory, InlineData(false), InlineData(true)]
    public void EF_Property_cannot_reach_a_protected_navigation(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var ana = env.As("ana");
        var orders = ana.Set<QbOrder>().ApplyAccessFilter();

        Assert.Throws<DeniedColumnException>(() => orders.Select(o => EF.Property<QbCustomer>(o, "Customer").Secret).ToList());
        Assert.Throws<DeniedColumnException>(() => orders.Select(o => EF.Property<object>(o, "Customer")).ToList());
        Assert.Throws<DeniedColumnException>(() => orders.Select(o => new QbBox { Value = (object)o.Customer }).ToList()); // boxed into a DTO
        Assert.Throws<DeniedColumnException>(() => orders.Select(o => new QbBox((object)o.Customer)).ToList());
        Assert.Throws<DeniedColumnException>(() =>
            ana.Set<QbCustomer>().ApplyAccessFilter().Select(c => EF.Property<List<QbOrder>>(c, "Orders").Count).ToList());
        if (automatic)
        {
            Assert.Throws<DeniedColumnException>(() => ana.Set<QbOrder>().Select(o => EF.Property<object>(o, "Customer")).ToList()); // unmarked
            Assert.Throws<DeniedColumnException>(() => ana.Set<QbOrder>().Select(o => EF.Property<QbCustomer>(o, "Customer").Secret).ToList());
        }

        Assert.Equal(new[] { null, "ana-secret" }, orders.OrderBy(o => o.Id).Select(o => o.Customer.Secret).ToArray());
        var column = nameof(QbOrder.Note);
        Assert.Equal(new[] { 1, 3 }, orders.OrderBy(o => EF.Property<string>(o, column)).ThenBy(o => o.Id).Select(o => o.Id).ToArray());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void AutoInclude_of_a_protected_entity_is_a_model_validation_error(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var db = env.As("ana", autoInclude: true);

        var error = Assert.Throws<InvalidOperationException>(() => db.Set<QbRegion>().ToList());
        Assert.Contains("QbDept.Emps auto-includes QbEmp", error.Message);        // reached through an unprotected entity
        Assert.Contains("QbCustomer.Orders auto-includes QbOrder", error.Message); // protected to protected
        Assert.Contains("QbTag.Orders auto-includes QbOrder", error.Message);      // skip navigation
        Assert.Contains("Navigation(x => x.Emps).AutoInclude(false)", error.Message);
        Assert.DoesNotContain("QbRegion.Depts", error.Message);                     // unprotected target
        Assert.Throws<InvalidOperationException>(() => db.Set<QbCustomer>().ApplyAccessFilter().IgnoreAutoIncludes().ToList());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void AutoInclude_of_unprotected_entities_keeps_working(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var db = env.As("ana", (o, a, ao) => new QbSafeAutoIncludeDb(o, a, ao));

        Assert.Single(db.Set<QbRegion>().Single().Depts);
        Assert.Single(db.Set<QbOrder>().ApplyAccessFilter().Single(o => o.Id == 1).Tags); // from a protected entity, skip navigation
        Assert.Equal(new[] { "eng" }, db.Set<QbDept>().Select(d => d.Name).ToArray());
        Assert.Empty(db.Set<QbRegion>().Include(r => r.Depts).Single().Depts.Single().Emps);
        var customer = db.Set<QbCustomer>().ApplyAccessFilter().Include(c => c.Orders).Single();
        Assert.Equal(new[] { 3 }, customer.Orders.Select(o => o.Id).ToArray());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void DTOs_are_checked_by_the_entities_they_bind(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var db = env.As("ana");
        var emps = db.Set<QbEmp>().ApplyAccessFilter();

        // Unassigned entity members are not materialized.
        Assert.Equal("eng", db.Set<QbDept>().Select(d => new QbDeptDto { Name = d.Name }).Single().Name);
        Assert.Equal("ana", emps.Select(e => new QbEmpDto { Name = e.Name }).Single().Name);
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => new QbEmpDto { Emp = e }).ToList());
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => new QbBox { Value = (object)e }).ToList()); // boxed into object members
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => new QbBox((object)e)).ToList());
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => ValueTuple.Create(e.Id, e.Mentees.FirstOrDefault())).ToList()); // tuple
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => KeyValuePair.Create(e.Id, e.Mentees.FirstOrDefault())).ToList());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Entities_handed_to_client_code_cannot_have_denied_columns(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var ana = env.As("ana");
        var emps = ana.Set<QbEmp>().ApplyAccessFilter();

        Assert.Throws<DeniedColumnException>(() => emps.Select(e => QbClient.Name(e)).ToList());                         // static method
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => QbClient.Count(e.Mentees)).ToList());                // collection navigation
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => QbClient.Name(e.Mentees.FirstOrDefault())).ToList());
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => e.Mentees.FirstOrDefault()!.Describe()).ToList());   // instance method
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => new QbBox { Value = e.Id > 0 ? (object)e.Mentees : null }).ToList());
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => new QbBox { Value = (object?)e.Mentees.FirstOrDefault() ?? "none" }).ToList());
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => e.SalaryText).ToList());                             // unmapped member
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => e.Mentor!.SalaryText).ToList());                     // on a navigation
        Func<QbEmp?, string?> peek = m => m?.Salary;
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => peek(e.Mentees.FirstOrDefault())).ToList());          // delegate
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => new { e }).Select(x => peek(x.e)).ToList());
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => e.Mentees.FirstOrDefault()! + "x").ToList());          // user-defined operator
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => (string)e.Mentees.FirstOrDefault()!).ToList());       // user-defined conversion
        Assert.Throws<DeniedColumnException>(() => emps.Select(e => Microsoft.EntityFrameworkCore.QbFake.QbFakeExtensions.Peek(e.Mentees.FirstOrDefault())).ToList());
        Assert.Throws<DeniedColumnException>(() => emps.Where(e => e.Salary.Contains('9')).ToList());

        // Translated methods, and client methods that only receive columns, are not uses of the entity.
        Assert.Equal(new[] { "ANA" }, emps.Where(e => e.Name.Contains("an") && string.Compare(e.Name, "b") < 0).Select(e => e.Name.ToUpper()).ToArray());
        Assert.Equal(new[] { 3 }, emps.Where(e => Math.Abs(e.Id) == 1).Select(e => QbClient.Length(e.Name)).ToArray());
        Assert.Equal(new[] { 0 }, emps.Select(e => e.Mentees.Count).ToArray()); // bob's row is filtered out
        Assert.Single(emps.Select(e => $"{e.Id} {e.Name} {e.OwnerId} {e.DeptId}").ToList()); // string.Format(string, object[])
    }

    [Fact]
    public void DTOs_cannot_bind_whole_entities_with_denied_columns()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1"); // Vacation.Reason is denied
        var employees = ana.Employees.ApplyAccessFilter();

        Assert.Throws<DeniedColumnException>(() => employees.Select(e => new QbVacationDto { Vacation = e.Vacations.OrderBy(v => v.Id).FirstOrDefault() }).ToList());
        Assert.Throws<DeniedColumnException>(() => employees.Select(e => new QbVacationDto { Vacations = e.Vacations.ToList() }).ToList());
        Assert.Throws<DeniedColumnException>(() => employees.Select(e => (System.Collections.IEnumerable)e.Vacations).ToList()); // no element type
        Assert.Throws<DeniedColumnException>(() => employees.Select(e => new QbBox { Value = (object)e.Vacations }).ToList());
        Assert.Throws<DeniedColumnException>(() => employees.Select(e => new QbBox { Value = (object?)e.Vacations.OrderBy(v => v.Id).FirstOrDefault() }).ToList());
        Assert.NotEmpty(employees.Select(e => new QbVacationDto { Ids = e.Vacations.Select(v => v.Id).ToList() }).ToList());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Bulk_operations_only_reach_the_rows_of_their_guard(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var ana = env.As("ana");

        Assert.Throws<AccessDeniedException>(() => ana.Set<QbCustomer>().ApplyAccessFilter(AccessAction.Delete).SelectMany(c => c.Orders).ExecuteDelete());
        Assert.Throws<AccessDeniedException>(() => ana.Set<QbCustomer>().ApplyAccessFilter(AccessAction.Update).SelectMany(c => c.Orders)
            .ExecuteUpdate(s => s.SetProperty(o => o.Note, "x")));
        Assert.Throws<AccessDeniedException>(() =>
            ana.Set<QbRegion>().Join(ana.Set<QbOrder>().ApplyAccessFilter(), r => r.Id, o => o.Id, (r, o) => o).ExecuteDelete());
        if (automatic)
        {
            Assert.Throws<AccessDeniedException>(() => ana.Set<QbCustomer>().SelectMany(c => c.Orders).ExecuteDelete()); // unmarked
            Assert.Throws<AccessDeniedException>(() =>
                ana.Set<QbCustomer>().Join(ana.Set<QbOrder>(), c => c.Id, o => o.CustomerId, (c, o) => o).ExecuteUpdate(s => s.SetProperty(o => o.Note, "x")));
        }

        Assert.Equal(1, ana.Set<QbOrder>().ApplyAccessFilter(AccessAction.Update).OrderBy(o => o.Id).Where(o => o.Id > 1).TagWith("t")
            .ExecuteUpdate(s => s.SetProperty(o => o.Note, "x")));
        using var bypass = env.Bypass();
        Assert.Equal(4, bypass.Set<QbOrder>().ApplyAccessFilter().Count());
        Assert.Equal(new[] { 3 }, bypass.Set<QbOrder>().ApplyAccessFilter().Where(o => o.Note == "x").Select(o => o.Id).ToArray());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void ExecuteUpdate_cannot_set_what_the_update_rule_reads_through_EF_Property(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var ana = env.As("ana");
        var orders = ana.Set<QbOrder>().ApplyAccessFilter(AccessAction.Update);

        // The update rule reads OwnerId through EF.Property (scope path); setting it would move rows out of reach.
        Assert.Throws<AccessDeniedException>(() => orders.ExecuteUpdate(s => s.SetProperty(o => o.OwnerId, "zed")));
        Assert.Throws<AccessDeniedException>(() => orders.ExecuteUpdate(s => s.SetProperty(o => EF.Property<string>(o, "OwnerId"), "zed")));
        Assert.Throws<AccessDeniedException>(() => orders.ExecuteUpdate(s => s.SetProperty(o => o.Note.Trim(), "zed"))); // not verifiable

        Assert.Equal(2, orders.ExecuteUpdate(s => s.SetProperty(o => o.Note, "updated")));
        using var bypass = env.Bypass();
        var all = bypass.Set<QbOrder>().ApplyAccessFilter().OrderBy(o => o.Id).ToList();
        Assert.Equal(new[] { "ana", "bob", "ana", "bob" }, all.Select(o => o.OwnerId).ToArray());
        Assert.Equal(new[] { 1, 3 }, all.Where(o => o.Note == "updated").Select(o => o.Id).ToArray());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void ExecuteDelete_cannot_cascade_in_the_database_to_protected_entities(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var ana = env.As("ana");

        Assert.Throws<AccessDeniedException>(() => ana.Set<QbDept>().ExecuteDelete());     // Cascade
        Assert.Throws<AccessDeniedException>(() => ana.Set<QbRegion>().ExecuteDelete());   // Cascade through an unprotected entity
        Assert.Throws<AccessDeniedException>(() => ana.Set<QbProject>().ExecuteDelete());  // SetNull
        Assert.Throws<AccessDeniedException>(() => ana.Set<QbCustomer>().ApplyAccessFilter(AccessAction.Delete).ExecuteDelete());
        if (automatic)
        {
            Assert.Throws<AccessDeniedException>(() => ana.Set<QbCustomer>().ExecuteDelete()); // unmarked
        }

        Assert.Equal(1, ana.Set<QbShop>().ExecuteDelete());                                                      // unprotected dependents
        Assert.Equal(1, ana.Set<QbOrder>().ApplyAccessFilter(AccessAction.Delete).Where(o => o.Id == 3).ExecuteDelete());
        using var bypass = env.Bypass();
        Assert.Equal(2, bypass.Set<QbEmp>().ApplyAccessFilter().Count());
        Assert.Equal(2, bypass.Set<QbCustomer>().ApplyAccessFilter().Count());
    }

    [Fact]
    public void Include_of_a_collection_with_denied_columns_throws()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1"); // Vacation.Reason is denied

        Assert.Throws<DeniedColumnException>(() => ana.Employees.ApplyAccessFilter().Include(e => e.Vacations).ToList());
        Assert.NotEmpty(ana.Employees.ApplyAccessFilter().SelectMany(e => e.Vacations.Select(v => v.Id)).ToList());
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Denied_columns_in_predicates_nested_in_projections_throw(bool automatic)
    {
        using var env = new QbEnv(automatic);
        using var ana = env.As("ana");
        var groups = ana.Set<QbEmp>().ApplyAccessFilter().GroupBy(e => e.DeptId);

        Assert.Throws<DeniedColumnException>(() => groups.Select(g => g.Count(e => e.Salary == "999")).ToList());
        Assert.Throws<DeniedColumnException>(() => groups.Select(g => g.Max(e => e.Salary)).ToList());
        Assert.Throws<DeniedColumnException>(() => groups.Select(g => g.Where(e => e.Salary != "").Select(e => e.Name).Count()).ToList());

        Assert.Equal(new[] { 1 }, groups.Select(g => g.Count(e => e.Name != "")).ToArray());
        var projected = ana.Set<QbEmp>().ApplyAccessFilter().Select(e => new { e.Name, e.Salary }).Single();
        Assert.Equal("ana", projected.Name);
        Assert.Null(projected.Salary); // the denied value is defaulted, not read
    }
}

public class QbCustomer
{
    public int Id { get; set; }
    public string OwnerId { get; set; } = "";
    public string Secret { get; set; } = "";
    public List<QbOrder> Orders { get; set; } = [];
}

public class QbOrder
{
    public int Id { get; set; }
    public string OwnerId { get; set; } = "";
    public string Note { get; set; } = "";
    public int CustomerId { get; set; }
    public QbCustomer Customer { get; set; } = null!;
    public int? ProjectId { get; set; }
    public List<QbTag> Tags { get; set; } = [];
}

public class QbTag
{
    public int Id { get; set; }
    public List<QbOrder> Orders { get; set; } = [];
}

public class QbProject
{
    public int Id { get; set; }
    public List<QbOrder> Orders { get; set; } = [];
}

public class QbRegion
{
    public int Id { get; set; }
    public List<QbDept> Depts { get; set; } = [];
}

public class QbDept
{
    public int Id { get; set; }
    public int RegionId { get; set; }
    public string Name { get; set; } = "";
    public List<QbEmp> Emps { get; set; } = [];
}

public class QbEmp
{
    public int Id { get; set; }
    public int DeptId { get; set; }
    public string OwnerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Salary { get; set; } = "";
    public int? MentorId { get; set; }
    public QbEmp? Mentor { get; set; }
    public List<QbEmp> Mentees { get; set; } = [];
    public string SalaryText => "salary " + Salary; // not mapped

    public string Describe() => $"{Name}: {Salary}";

    public static string operator +(QbEmp e, string s) => e.Salary + s;

    public static explicit operator string(QbEmp e) => e.Salary;
}

public static class QbClient
{
    public static string? Name(QbEmp? e) => e?.Salary;

    public static int Count(IEnumerable<QbEmp> emps) => emps.Count();

    public static int Length(string s) => s.Length;
}

public class QbShop
{
    public int Id { get; set; }
    public List<QbItem> Items { get; set; } = [];
}

public class QbItem
{
    public int Id { get; set; }
    public int ShopId { get; set; }
}

public class QbDb(DbContextOptions<QbDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;

    protected override void OnModelCreating(ModelBuilder b)
    {
        foreach (var type in new[] { typeof(QbCustomer), typeof(QbOrder), typeof(QbTag), typeof(QbProject), typeof(QbRegion), typeof(QbDept), typeof(QbEmp), typeof(QbShop), typeof(QbItem) })
        {
            b.Entity(type).Property(nameof(QbItem.Id)).ValueGeneratedNever();
        }

        b.Entity<QbOrder>().HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<QbProject>().HasMany(p => p.Orders).WithOne().HasForeignKey(o => o.ProjectId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<QbTag>().HasMany(t => t.Orders).WithMany(o => o.Tags);
        b.Entity<QbRegion>().HasMany(r => r.Depts).WithOne().HasForeignKey(d => d.RegionId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<QbDept>().HasMany(d => d.Emps).WithOne().HasForeignKey(e => e.DeptId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<QbEmp>().HasOne(e => e.Mentor).WithMany(e => e.Mentees).HasForeignKey(e => e.MentorId);
        b.Entity<QbShop>().HasMany(s => s.Items).WithOne().HasForeignKey(i => i.ShopId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>Same model, with auto-includes towards protected entities.</summary>
public class QbAutoIncludeDb(DbContextOptions<QbDb> options, IAccessContext access, AccessOptions accessOptions)
    : QbDb(options, access, accessOptions)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<QbRegion>().Navigation(r => r.Depts).AutoInclude();
        b.Entity<QbDept>().Navigation(d => d.Emps).AutoInclude();
        b.Entity<QbCustomer>().Navigation(c => c.Orders).AutoInclude();
        b.Entity<QbTag>().Navigation(t => t.Orders).AutoInclude();
    }
}

/// <summary>Same model, with auto-includes towards unprotected entities only.</summary>
public class QbSafeAutoIncludeDb(DbContextOptions<QbDb> options, IAccessContext access, AccessOptions accessOptions)
    : QbDb(options, access, accessOptions)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<QbRegion>().Navigation(r => r.Depts).AutoInclude();
        b.Entity<QbOrder>().Navigation(o => o.Tags).AutoInclude();
    }
}

/// <summary>
/// Ana owns customer 1, orders 1 and 3 and employee 1 (whose Salary she cannot read). Order updates use a scope whose path
/// reads OwnerId through EF.Property.
/// </summary>
public sealed class QbEnv : IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly DbContextOptions<QbDb> _options;
    private readonly InMemoryAccessGrantStore _grants;

    public QbEnv(bool automatic)
    {
        Options = new AccessOptions()
            .EntityNames(EntityNameStyle.TypeName)
            .Scope<QbEmp>("mine", nameof(QbEmp.Name), nameof(QbEmp.OwnerId))
            .Entity<QbCustomer>()
            .Entity<QbOrder>(e => e.Scope("mine", o => EF.Property<string>(o, nameof(QbOrder.OwnerId))))
            .Entity<QbEmp>();
        _conn.Open();
        var builder = new DbContextOptionsBuilder<QbDb>().UseSqlite(_conn)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        _options = (automatic
            ? builder.UseRowAccess(Options)
            : builder.AddInterceptors(new AccessQueryInterceptor(Options), new AccessSaveChangesInterceptor(Options))).Options;

        var owned = AccessRule.ForValues(nameof(QbCustomer.OwnerId), new[] { "ana" });
        _grants = new InMemoryAccessGrantStore(
            from entity in new[] { nameof(QbCustomer), nameof(QbOrder), nameof(QbEmp) }
            from action in new[] { "read", "update", "delete" }
            select AccessGrant.Create("u:ana", null, $"{entity}.{action}", entity, (entity, action) switch
            {
                (nameof(QbEmp), "read") => AccessRule.ForValues(nameof(QbEmp.OwnerId), new[] { "ana" }, nameof(QbEmp.Salary)),
                (nameof(QbOrder), "update") => AccessRule.ForScope("mine"),
                _ => owned,
            }));

        using var seed = Bypass();
        seed.Database.EnsureCreated();
        var tagged = new List<QbOrder>
        {
            new() { Id = 1, OwnerId = "ana", Note = "n", CustomerId = 2, ProjectId = 1 },
            new() { Id = 2, OwnerId = "bob", Note = "n", CustomerId = 2, ProjectId = 1 },
        };
        seed.AddRange(
            new QbCustomer { Id = 1, OwnerId = "ana", Secret = "ana-secret" },
            new QbCustomer { Id = 2, OwnerId = "bob", Secret = "bob-secret" },
            new QbProject { Id = 1 },
            new QbTag { Id = 1, Orders = tagged },
            new QbOrder { Id = 3, OwnerId = "ana", Note = "n", CustomerId = 1 },
            new QbOrder { Id = 4, OwnerId = "bob", Note = "n", CustomerId = 1 },
            new QbRegion { Id = 1 },
            new QbDept { Id = 1, RegionId = 1, Name = "eng" },
            new QbEmp { Id = 1, DeptId = 1, OwnerId = "ana", Name = "ana", Salary = "100" },
            new QbEmp { Id = 2, DeptId = 1, OwnerId = "bob", Name = "bob", Salary = "999", MentorId = 1 },
            new QbShop { Id = 1, Items = [new QbItem { Id = 1 }, new QbItem { Id = 2 }] });
        seed.SaveChanges();
    }

    public AccessOptions Options { get; }

    public QbDb Bypass() => new(_options, new AccessContext { Bypass = true }, Options);

    public QbDb As(string user, bool autoInclude = false)
        => As(user, autoInclude ? (o, a, ao) => new QbAutoIncludeDb(o, a, ao) : (o, a, ao) => new QbDb(o, a, ao));

    public QbDb As(string user, Func<DbContextOptions<QbDb>, IAccessContext, AccessOptions, QbDb> create)
    {
        var access = new AccessContext { Subject = new AccessSubject(user) };
        access.LoadGrantsAsync(_grants).GetAwaiter().GetResult();
        return create(_options, access, Options);
    }

    public void Dispose() => _conn.Dispose();
}

public class QbDeptDto
{
    public QbDept? Dept { get; set; }
    public string Name { get; set; } = "";
}

public class QbBox
{
    public QbBox() { }

    public QbBox(object? value) => Value = value;

    public object? Value { get; set; }
}

public class QbEmpDto
{
    public QbEmp? Emp { get; set; }
    public string Name { get; set; } = "";
}

public class QbVacationDto
{
    public Vacation? Vacation { get; set; }
    public List<Vacation>? Vacations { get; set; }
    public List<int>? Ids { get; set; }
}
