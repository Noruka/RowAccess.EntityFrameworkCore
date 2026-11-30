using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Benchmarks;

/// <summary>A generic protected row: a tenant (the access context), an owner and a group.</summary>
public class Item
{
    public int Id { get; set; }
    public int TenantId { get; set; }
    public int OwnerId { get; set; }
    public int GroupId { get; set; }
    public decimal Amount { get; set; }
    public string Code { get; set; } = "";
}

/// <summary>Group membership, used by the scope rule (EXISTS subquery).</summary>
public class Member
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public int GroupId { get; set; }
    public int TenantId { get; set; }
}

/// <summary>Membership by a text code, used by a scope rule compared on a string.</summary>
public class CodeMember
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public string Code { get; set; } = "";
    public int TenantId { get; set; }
}

public class BenchDb(DbContextOptions<BenchDb> options, IAccessContext access, AccessOptions accessOptions)
    : DbContext(options), IAccessDbContext
{
    public IAccessContext AccessContext => access;
    public AccessOptions AccessOptions => accessOptions;
    public DbSet<Item> Items => Set<Item>();
    public DbSet<Member> Members => Set<Member>();
    public DbSet<CodeMember> CodeMembers => Set<CodeMember>();
    public DbSet<AccessGrant> Grants => Set<AccessGrant>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Item>().Property(i => i.Id).ValueGeneratedNever();
        b.Entity<Item>().Property(i => i.Amount).HasPrecision(18, 2);
        b.Entity<Item>().HasIndex(i => new { i.TenantId, i.OwnerId });
        b.Entity<Item>().HasIndex(i => new { i.TenantId, i.GroupId });
        b.Entity<Member>().Property(m => m.Id).ValueGeneratedNever();
        b.Entity<Member>().Property(m => m.UserId).HasMaxLength(64);
        b.Entity<Member>().HasIndex(m => new { m.UserId, m.GroupId, m.TenantId });
        b.Entity<Item>().Property(i => i.Code).HasMaxLength(16);
        b.Entity<CodeMember>().Property(m => m.Id).ValueGeneratedNever();
        b.Entity<CodeMember>().Property(m => m.UserId).HasMaxLength(64);
        b.Entity<CodeMember>().Property(m => m.Code).HasMaxLength(16);
        b.Entity<CodeMember>().HasIndex(m => new { m.UserId, m.Code, m.TenantId });
        b.ApplyRowAccess();
    }
}
