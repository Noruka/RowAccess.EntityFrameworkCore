using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RowAccess.EntityFrameworkCore.Tests;

public class RfEmp
{
    public int Id { get; set; }
    public string OwnerId { get; set; } = "";
}

public class RfVisit
{
    public int Id { get; set; }
    public int EmpId { get; set; }
    public RfEmp Emp { get; set; } = null!;
    public int? BackupId { get; set; }
}

public class RfShop
{
    public int Id { get; set; }
    public string OwnerId { get; set; } = "";
    public RfAddress Address { get; set; } = new();
    public List<RfLine> Lines { get; set; } = [];
}

public class RfAddress
{
    public string Country { get; set; } = "";
    public string Street { get; set; } = "";
}

public class RfLine
{
    public int Id { get; set; }
    public string Sku { get; set; } = "";
}

public sealed class RfDb(DbContextOptions<RfDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;
    public IQueryable<RfEmp> VisibleEmps => Set<RfEmp>().ApplyAccessFilter();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<RfEmp>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<RfVisit>(v =>
        {
            v.Property(x => x.Id).ValueGeneratedNever();
            v.HasOne(x => x.Emp).WithMany().OnDelete(DeleteBehavior.ClientCascade); // only EF Core cascades
            v.HasOne<RfEmp>().WithMany().HasForeignKey(x => x.BackupId).OnDelete(DeleteBehavior.ClientSetNull);
        });
        b.Entity<RfShop>(s =>
        {
            s.Property(x => x.Id).ValueGeneratedNever();
            s.OwnsOne(x => x.Address);
            s.OwnsMany(x => x.Lines, l => l.Property(x => x.Id).ValueGeneratedNever());
        });
    }
}

/// <summary>Findings of the review of the audit fixes: late registrations, Skip with dependent checks, owned values.</summary>
public sealed class ReviewFixTests : IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly AccessOptions _options = new AccessOptions()
        .Entity<RfVisit>("visit", e => e.Path("EmpOwner", v => v.Emp.OwnerId))
        .Entity<RfShop>("shop", e => e.Path("Country", s => s.Address.Country));
    private readonly DbContextOptions<RfDb> _dbo;

    public ReviewFixTests()
    {
        _conn.Open();
        var b = new DbContextOptionsBuilder<RfDb>().UseSqlite(_conn)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        _dbo = (TestProvider.Automatic
            ? b.UseRowAccess(_options)
            : b.AddInterceptors(new AccessQueryInterceptor(_options), new AccessSaveChangesInterceptor(_options))).Options;
        using var db = Bypass();
        db.Database.EnsureCreated();
        db.AddRange(
            new RfEmp { Id = 1, OwnerId = "ana" }, new RfEmp { Id = 2, OwnerId = "bob" },
            new RfVisit { Id = 1, EmpId = 2, BackupId = 1 },
            new RfShop { Id = 1, OwnerId = "ana", Address = new() { Country = "ES" }, Lines = [new() { Id = 1 }] },
            new RfShop { Id = 2, OwnerId = "bob", Address = new() { Country = "FR" }, Lines = [new() { Id = 2 }] });
        db.SaveChanges();
    }

    public void Dispose() => _conn.Dispose();

    private RfDb Bypass() => new(_dbo, new AccessContext { Bypass = true }, _options);

    private RfDb Ana(params AccessGrant[] grants)
    {
        var ac = new AccessContext { Subject = new AccessSubject("ana") };
        ac.LoadGrantsAsync(new InMemoryAccessGrantStore(grants)).GetAwaiter().GetResult();
        return new RfDb(_dbo, ac, _options);
    }

    private static AccessGrant Grant(string entity, string action, AccessRule rule)
        => AccessGrant.Create("u:ana", null, $"{entity}.{action}", entity, rule);

    [Fact]
    public void An_entity_registered_after_first_use_filters_navigations_to_it()
    {
        var visitRead = Grant("visit", "read", AccessRule.All());
        using (var ana = Ana(visitRead))
        {
            Assert.Equal(new[] { "bob" }, ana.Set<RfVisit>().ApplyAccessFilter().Select(v => v.Emp.OwnerId).ToArray());
        }

        _options.Entity<RfEmp>("emp", _ => { });

        using (var ana = Ana(visitRead))
        {
            Assert.Equal(new string?[] { null }, ana.Set<RfVisit>().ApplyAccessFilter().Select(v => v.Emp.OwnerId).ToArray());
        }
    }

    [Fact]
    public void Skip_validates_again_the_writes_that_read_a_discarded_principal()
    {
        _options.Entity<RfEmp>("emp", _ => { });
        _options.OnWriteDenied = _ => WriteDeniedBehavior.Skip;
        using (var ana = Ana(
                   Grant("emp", "update", AccessRule.ForValues("OwnerId", new[] { "ana" })),
                   Grant("visit", "create", AccessRule.ForValues("EmpOwner", new[] { "ana" }))))
        {
            var bobs = new RfEmp { Id = 2, OwnerId = "bob" };
            ana.Attach(bobs);
            bobs.OwnerId = "ana";                        // denied: the stored row is bob's
            ana.Add(new RfVisit { Id = 10, EmpId = 2 }); // allowed only by the discarded change
            ana.SaveChanges();
        }

        using var db = Bypass();
        Assert.Equal("bob", db.Set<RfEmp>().ApplyAccessFilter().Single(e => e.Id == 2).OwnerId);
        Assert.False(db.Set<RfVisit>().ApplyAccessFilter().Any(v => v.Id == 10));
    }

    [Fact]
    public void Changing_an_owned_value_that_the_owner_rule_reads_is_denied()
    {
        var update = Grant("shop", "update", AccessRule.ForValues("Country", new[] { "ES" }));
        using (var ana = Ana(update))
        {
            var mine = new RfShop { Id = 1, OwnerId = "ana", Address = new() { Country = "ES" } };
            ana.Attach(mine);
            mine.Address.Country = "FR"; // would move the row out of the subject's reach
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        using (var ana = Ana(update))
        {
            var mine = new RfShop { Id = 1, OwnerId = "ana", Address = new() { Country = "ES" } };
            ana.Attach(mine);
            mine.Address.Street = "Main St"; // not read by the rule
            ana.SaveChanges();
        }

        using var db = Bypass();
        Assert.Equal("ES|Main St", db.Set<RfShop>().ApplyAccessFilter().Where(s => s.Id == 1).Select(s => s.Address.Country + "|" + s.Address.Street).Single());
    }

    [Fact]
    public void Skipping_a_denied_owner_delete_keeps_its_owned_rows()
    {
        _options.OnWriteDenied = _ => WriteDeniedBehavior.Skip;
        using (var ana = Ana(
                   Grant("shop", "delete", AccessRule.ForValues("Country", new[] { "ES" })),
                   Grant("shop", "update", AccessRule.ForValues("Country", new[] { "ES" }))))
        {
            var bobs = new RfShop { Id = 2, OwnerId = "bob", Address = new() { Country = "FR" }, Lines = [new() { Id = 2 }] };
            ana.Attach(bobs);
            ana.Remove(bobs);
            ana.SaveChanges();
        }

        using var db = Bypass();
        Assert.Equal(new[] { 2 }, db.Set<RfShop>().ApplyAccessFilter().Where(s => s.Id == 2).SelectMany(s => s.Lines.Select(l => l.Id)).ToArray());
    }

    [Fact]
    public void Cascades_deferred_to_SaveChanges_are_validated()
    {
        using (var ana = Ana(Grant("visit", "read", AccessRule.All()))) // no visit delete
        {
            ana.ChangeTracker.CascadeDeleteTiming = CascadeTiming.OnSaveChanges;
            _ = ana.Set<RfVisit>().ApplyAccessFilter().ToList();
            ana.Remove(ana.Set<RfEmp>().Single(e => e.Id == 2));
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        using var db = Bypass();
        Assert.True(db.Set<RfVisit>().ApplyAccessFilter().Any(v => v.Id == 1));
    }

    [Fact]
    public void Orphans_deleted_on_SaveChanges_are_validated()
    {
        using (var ana = Ana(Grant("visit", "read", AccessRule.All()), Grant("visit", "update", AccessRule.All()))) // no visit delete
        {
            ana.ChangeTracker.DeleteOrphansTiming = CascadeTiming.OnSaveChanges;
            var visit = ana.Set<RfVisit>().ApplyAccessFilter().Include(v => v.Emp).Single();
            visit.Emp = null!; // EF Core deletes the orphan when saving
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        using var db = Bypass();
        Assert.True(db.Set<RfVisit>().ApplyAccessFilter().Any(v => v.Id == 1));
    }

    [Theory]
    [InlineData(2, CascadeTiming.Immediate), InlineData(2, CascadeTiming.OnSaveChanges)] // ClientCascade deletes the visit
    [InlineData(1, CascadeTiming.Immediate), InlineData(1, CascadeTiming.OnSaveChanges)] // ClientSetNull clears its BackupId
    public void A_skipped_write_is_not_applied_again_by_a_client_cascade(int empId, CascadeTiming timing)
    {
        _options.OnWriteDenied = _ => WriteDeniedBehavior.Skip;
        using (var ana = Ana(Grant("visit", "read", AccessRule.All()))) // no visit update or delete
        {
            ana.ChangeTracker.CascadeDeleteTiming = timing;
            _ = ana.Set<RfVisit>().ApplyAccessFilter().ToList();
            ana.Remove(ana.Set<RfEmp>().Single(e => e.Id == empId));
            Assert.Throws<AccessDeniedException>(() => ana.SaveChanges());
        }

        using var db = Bypass();
        Assert.Equal(1, db.Set<RfVisit>().ApplyAccessFilter().Where(v => v.Id == 1).Select(v => v.BackupId).Single());
    }

    [Fact]
    public void Cascade_timing_Never_is_left_to_EF_Core()
    {
        using var ana = Ana(Grant("visit", "read", AccessRule.All()), Grant("visit", "delete", AccessRule.All()));
        ana.ChangeTracker.CascadeDeleteTiming = CascadeTiming.Never;
        ana.ChangeTracker.DeleteOrphansTiming = CascadeTiming.Never;
        var visit = ana.Set<RfVisit>().ApplyAccessFilter().Include(v => v.Emp).Single();
        visit.Emp = null!; // severs a required relationship: EF Core refuses to delete the orphan
        Assert.Throws<InvalidOperationException>(() => ana.SaveChanges());
    }

    [Fact]
    public void Skip_validates_the_orphans_of_a_skipped_principal()
    {
        _options.Entity<RfEmp>("emp", _ => { });
        _options.OnWriteDenied = _ => WriteDeniedBehavior.Skip;
        using (var ana = Ana(Grant("visit", "read", AccessRule.All()), Grant("visit", "update", AccessRule.All()))) // no visit delete
        {
            var visit = ana.Set<RfVisit>().ApplyAccessFilter().Single(v => v.Id == 1);
            visit.Emp = new RfEmp { Id = 60, OwnerId = "bob" }; // its create is denied: skipping it orphans the visit
            _ = Record.Exception(() => ana.SaveChanges());
        }

        using var db = Bypass();
        Assert.True(db.Set<RfVisit>().ApplyAccessFilter().Any(v => v.Id == 1));
    }

    [Fact]
    public void A_captured_query_is_evaluated_once()
    {
        _options.Entity<RfEmp>("emp", _ => { });
        var built = 0;
        _options.Events.OnAfterAccessFilter += a => built += a.EntityType == typeof(RfEmp) && a.NavigatedFrom is null ? 1 : 0;
        using var ana = Ana(Grant("visit", "read", AccessRule.All()), Grant("emp", "read", AccessRule.ForValues("OwnerId", new[] { "ana" })));

        Assert.Equal(0, ana.Set<RfVisit>().ApplyAccessFilter().Count(v => ana.VisibleEmps.Any(e => e.Id == v.EmpId)));
        Assert.Equal(1, built);
    }
}
