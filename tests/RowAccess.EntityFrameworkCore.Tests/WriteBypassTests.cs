using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RowAccess.EntityFrameworkCore.Tests;

public class WbOrder
{
    public int Id { get; set; }
    public string OwnerId { get; set; } = "";
    public WbAddress? Address { get; set; }
    public List<WbLine> Lines { get; set; } = [];
}

public class WbAddress { public string Street { get; set; } = ""; }

public class WbLine
{
    public int Id { get; set; }
    public string Sku { get; set; } = "";
}

public class WbDept { public int Id { get; set; } }

public class WbTeam { public int Id { get; set; } }

public class WbEmp
{
    public int Id { get; set; }
    public int DeptId { get; set; }
    public int? TeamId { get; set; }
    public string OwnerId { get; set; } = "";
    public string Name { get; set; } = "";
}

public class WbProject
{
    public int Id { get; set; }
    public int DeptId { get; set; }
}

public class WbTask
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string OwnerId { get; set; } = "";
}

public class WbVisit
{
    public int Id { get; set; }
    public int EmpId { get; set; }
    public WbEmp Emp { get; set; } = null!;
}

public sealed class WbDb(DbContextOptions<WbDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<WbOrder>(o =>
        {
            o.Property(x => x.Id).ValueGeneratedNever();
            o.OwnsOne(x => x.Address);
            o.OwnsMany(x => x.Lines, l =>
            {
                l.WithOwner().HasForeignKey("OrderId");
                l.HasKey("OrderId", nameof(WbLine.Id));
                l.Property(x => x.Id).ValueGeneratedNever();
            });
        });
        b.Entity<WbDept>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<WbTeam>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<WbEmp>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasOne<WbDept>().WithMany().HasForeignKey(x => x.DeptId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<WbTeam>().WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<WbProject>(p =>
        {
            p.Property(x => x.Id).ValueGeneratedNever();
            p.HasOne<WbDept>().WithMany().HasForeignKey(x => x.DeptId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<WbTask>(t =>
        {
            t.Property(x => x.Id).ValueGeneratedNever();
            t.HasOne<WbProject>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<WbVisit>(v =>
        {
            v.Property(x => x.Id).ValueGeneratedNever();
            v.HasOne(x => x.Emp).WithMany().HasForeignKey(x => x.EmpId);
        });
    }
}

/// <summary>Writes that used to reach rows the subject may not write: owned entities, database cascades.</summary>
public sealed class WriteBypassTests : IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly AccessOptions _options = new AccessOptions()
        .Entity<WbOrder>("order", _ => { })
        .Entity<WbEmp>("emp", _ => { })
        .Entity<WbTask>("task", _ => { })
        .Entity<WbVisit>("visit", e => e.Path("EmpOwner", v => v.Emp.OwnerId));
    private readonly DbContextOptions<WbDb> _dbo;

    public WriteBypassTests()
    {
        _conn.Open();
        var query = new AccessQueryInterceptor(_options);
        var save = new AccessSaveChangesInterceptor(_options);
        var b = new DbContextOptionsBuilder<WbDb>().UseSqlite(_conn)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        if (TestProvider.Automatic)
        {
            b.UseRowAccess(query, save);
        }
        else
        {
            b.AddInterceptors(query, save);
        }

        _dbo = b.Options;
        using var db = Bypass();
        db.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    private WbDb Bypass() => new(_dbo, new AccessContext { Bypass = true }, _options);

    private WbDb Ana(params AccessGrant[] grants)
    {
        var ac = new AccessContext { Subject = new AccessSubject("ana") };
        ac.LoadGrantsAsync(new InMemoryAccessGrantStore(grants)).GetAwaiter().GetResult();
        return new WbDb(_dbo, ac, _options);
    }

    private static AccessGrant Grant(string entity, string action, AccessRule rule)
        => AccessGrant.Create("u:ana", null, $"{entity}.{action}", entity, rule);

    private static AccessGrant Own(string entity, string action) => Grant(entity, action, AccessRule.ForValues("OwnerId", new[] { "ana" }));

    private void Seed(params object[] rows)
    {
        using var db = Bypass();
        db.AddRange(rows);
        db.SaveChanges();
    }

    private List<int> Ids<T>(Func<IQueryable<T>, IQueryable<int>> ids) where T : class
    {
        using var db = Bypass();
        return [.. ids(_options.IsProtected(typeof(T)) ? db.Set<T>().ApplyAccessFilter() : db.Set<T>()).AsEnumerable().Order()];
    }

    [Fact]
    public void Owned_reference_is_written_with_the_update_rule_of_the_stored_owner()
    {
        Seed(new WbOrder { Id = 1, OwnerId = "ana", Address = new() { Street = "ana st" } },
             new WbOrder { Id = 2, OwnerId = "bob", Address = new() { Street = "bob st" } });
        using (var ana = Ana(Own("order", "update")))
        {
            var bobs = new WbOrder { Id = 2, OwnerId = "ana", Address = new() { Street = "bob st" } }; // a stub that lies about its owner
            ana.Attach(bobs);
            bobs.Address!.Street = "PWNED";
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = Ana(Own("order", "update")))
        {
            var bobs = new WbOrder { Id = 2, OwnerId = "bob" };
            ana.Attach(bobs);
            bobs.Address = new() { Street = "PWNED" }; // added owned entity, same row
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = Ana(Own("order", "update")))
        {
            var mine = new WbOrder { Id = 1, OwnerId = "ana", Address = new() { Street = "ana st" } };
            ana.Attach(mine);
            mine.Address!.Street = "new st";
            ana.SaveChanges();
        }

        using var check = Bypass();
        Assert.Equal(new[] { "new st", "bob st" }, check.Set<WbOrder>().ApplyAccessFilter().OrderBy(o => o.Id).Select(o => o.Address!.Street).ToList());
    }

    [Fact]
    public void Owned_collection_items_are_written_with_the_update_rule_of_the_stored_owner()
    {
        Seed(new WbOrder { Id = 1, OwnerId = "ana", Lines = [new() { Id = 1, Sku = "a" }] },
             new WbOrder { Id = 2, OwnerId = "bob", Lines = [new() { Id = 1, Sku = "b" }] });
        using (var ana = Ana(Own("order", "update")))
        {
            var bobs = new WbOrder { Id = 2, OwnerId = "bob", Lines = [new() { Id = 1, Sku = "b" }] };
            ana.Attach(bobs);
            bobs.Lines[0].Sku = "PWNED";
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = Ana(Own("order", "update")))
        {
            var bobs = new WbOrder { Id = 2, OwnerId = "bob" };
            ana.Attach(bobs);
            bobs.Lines.Add(new() { Id = 2, Sku = "PWNED" });
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = Ana(Own("order", "update")))
        {
            var mine = new WbOrder { Id = 1, OwnerId = "ana" };
            ana.Attach(mine);
            mine.Lines.Add(new() { Id = 2, Sku = "a2" });
            ana.SaveChanges();
        }
        using (var ana = Ana(Own("order", "create")))
        {
            ana.Add(new WbOrder { Id = 3, OwnerId = "ana", Lines = [new() { Id = 1, Sku = "c" }] }); // new owner: its create rule covers the lines
            ana.SaveChanges();
        }

        using var check = Bypass();
        Assert.Equal(new[] { "a", "a2", "b", "c" },
            check.Set<WbOrder>().ApplyAccessFilter().SelectMany(o => o.Lines.Select(l => l.Sku)).AsEnumerable().Order());
    }

    [Fact]
    public void Deleting_an_unprotected_principal_requires_the_delete_rule_of_the_rows_it_cascades_to()
    {
        Seed(new WbDept { Id = 1 }, new WbDept { Id = 2 },
             new WbEmp { Id = 1, DeptId = 1, OwnerId = "ana" }, new WbEmp { Id = 2, DeptId = 1, OwnerId = "bob" },
             new WbEmp { Id = 3, DeptId = 2, OwnerId = "ana" });
        using (var ana = Ana(Own("emp", "delete")))
        {
            ana.Remove(new WbDept { Id = 1 }); // would delete Bob's employee in the database
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = Ana(Own("emp", "delete")))
        {
            ana.Remove(new WbDept { Id = 2 });
            ana.SaveChanges();
        }

        Assert.Equal(new[] { 1, 2 }, Ids<WbEmp>(q => q.Select(e => e.Id)));
        Assert.Equal(new[] { 1 }, Ids<WbDept>(q => q.Select(d => d.Id)));
    }

    [Fact]
    public void A_batch_of_principals_only_denies_the_ones_whose_cascade_is_denied()
    {
        _options.OnWriteDenied = _ => WriteDeniedBehavior.Skip;
        Seed(new WbDept { Id = 1 }, new WbDept { Id = 2 }, new WbDept { Id = 3 },
             new WbEmp { Id = 1, DeptId = 1, OwnerId = "ana" }, new WbEmp { Id = 2, DeptId = 2, OwnerId = "bob" });
        using (var ana = Ana(Own("emp", "delete")))
        {
            ana.RemoveRange(new WbDept { Id = 1 }, new WbDept { Id = 2 }, new WbDept { Id = 3 });
            Assert.Equal(2, ana.SaveChanges());
        }

        Assert.Equal(new[] { 2 }, Ids<WbEmp>(q => q.Select(e => e.Id)));
        Assert.Equal(new[] { 2 }, Ids<WbDept>(q => q.Select(d => d.Id)));
    }

    [Fact]
    public void Deleting_a_principal_whose_relationship_sets_null_requires_the_update_rule_of_those_rows()
    {
        Seed(new WbDept { Id = 1 }, new WbTeam { Id = 1 }, new WbTeam { Id = 2 },
             new WbEmp { Id = 1, DeptId = 1, TeamId = 1, OwnerId = "ana" }, new WbEmp { Id = 2, DeptId = 1, TeamId = 1, OwnerId = "bob" },
             new WbEmp { Id = 3, DeptId = 1, TeamId = 2, OwnerId = "ana" });
        using (var ana = Ana(Own("emp", "update")))
        {
            ana.Remove(new WbTeam { Id = 1 }); // would clear Bob's TeamId
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = Ana(Own("emp", "update"))) // no delete grant needed: the rows are updated
        {
            ana.Remove(new WbTeam { Id = 2 });
            ana.SaveChanges();
        }

        Assert.Equal(new[] { 1, 2 }, Ids<WbEmp>(q => q.Where(e => e.TeamId == 1).Select(e => e.Id)));
        Assert.Equal(new[] { 3 }, Ids<WbEmp>(q => q.Where(e => e.TeamId == null).Select(e => e.Id)));
    }

    [Fact]
    public void Cascades_are_followed_through_unprotected_levels()
    {
        Seed(new WbDept { Id = 1 }, new WbDept { Id = 2 },
             new WbProject { Id = 1, DeptId = 1 }, new WbProject { Id = 2, DeptId = 2 },
             new WbTask { Id = 1, ProjectId = 1, OwnerId = "ana" }, new WbTask { Id = 2, ProjectId = 1, OwnerId = "bob" },
             new WbTask { Id = 3, ProjectId = 2, OwnerId = "ana" });
        using (var ana = Ana(Own("task", "delete")))
        {
            ana.Remove(new WbDept { Id = 1 }); // Dept -> Project -> Bob's task
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }
        using (var ana = Ana(Own("task", "delete")))
        {
            ana.Remove(new WbDept { Id = 2 });
            ana.SaveChanges();
        }

        Assert.Equal(new[] { 1, 2 }, Ids<WbTask>(q => q.Select(t => t.Id)));
        Assert.Equal(new[] { 1 }, Ids<WbProject>(q => q.Select(p => p.Id)));
    }

    [Fact]
    public void Rules_through_a_navigation_read_a_principal_written_in_the_same_save()
    {
        Seed(new WbDept { Id = 1 }, new WbEmp { Id = 2, DeptId = 1, OwnerId = "bob" });
        var grants = new[]
        {
            Grant("emp", "create", AccessRule.All()), Grant("emp", "update", AccessRule.All()),
            Grant("visit", "create", AccessRule.ForValues("EmpOwner", new[] { "ana" }))
        };
        using (var ana = Ana(grants))
        {
            ana.Add(new WbVisit { Id = 1, Emp = new WbEmp { Id = 10, DeptId = 1, OwnerId = "ana" } }); // not in the database yet
            ana.SaveChanges();
        }
        using (var ana = Ana(grants))
        {
            var bobs = ana.Set<WbEmp>().Attach(new WbEmp { Id = 2, DeptId = 1, OwnerId = "bob" }).Entity;
            bobs.OwnerId = "ana"; // the database still says Bob
            ana.Add(new WbVisit { Id = 2, Emp = bobs });
            ana.SaveChanges();
        }
        using (var ana = Ana(grants))
        {
            ana.Add(new WbVisit { Id = 3, Emp = new WbEmp { Id = 11, DeptId = 1, OwnerId = "bob" } });
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        Assert.Equal(new[] { 1, 2 }, Ids<WbVisit>(q => q.Select(v => v.Id)));
    }

    [Fact]
    public void String_range_rules_compare_ordinally_on_write_whatever_the_culture()
    {
        Seed(new WbDept { Id = 1 });
        var grant = Grant("emp", "create", AccessRule.ForFields(FieldCondition.Of("Name", FieldOperator.Ge, "a")));
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // by culture "B" >= "a"; by code point, as in the database, it is not
            using (var ana = Ana(grant))
            {
                ana.Add(new WbEmp { Id = 1, DeptId = 1, Name = "b" });
                ana.SaveChanges();
            }
            using (var ana = Ana(grant))
            {
                ana.Add(new WbEmp { Id = 2, DeptId = 1, Name = "B" });
                Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
