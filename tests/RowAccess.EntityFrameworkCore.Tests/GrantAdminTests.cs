using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

public class GrantAdminTests
{
    private static List<int> Ids(TestDb d) => d.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList();
    private static AccessGrantKey Key(string subject, string? ctx = "1") => new(subject, ctx, "vacations.read", nameof(Vacation));

    [Fact]
    public async Task Grant_adds_access_and_is_idempotent()
    {
        using var env = new TestEnv();
        using var admin = env.As("admin", "1");
        var a = new EfAccessGrantAdmin(admin);
        using (var before = env.As("newbie", "1")) Assert.Empty(Ids(before));

        var g1 = await a.GrantAsync(Key("u:newbie"), AccessRule.ForScope("own"));
        var g2 = await a.GrantAsync(Key("u:newbie"), AccessRule.ForScope("own"));
        Assert.Equal(g1.Id, g2.Id);

        using var after = env.As("newbie", "1");
        Assert.Empty(Ids(after)); // "own" without an employee record: empty, but no error
        await a.GrantAsync(Key("u:newbie"), AccessRule.ForValues("Id", new[] { 5 }));
        using var after2 = env.As("newbie", "1");
        Assert.Empty(Ids(after2)); // vacation 5 belongs to company 2: the context still applies
        await a.GrantAsync(Key("u:newbie"), AccessRule.ForValues("Id", new[] { 4 }));
        using var after3 = env.As("newbie", "1");
        Assert.Equal(new[] { 4 }, Ids(after3));
    }

    [Fact]
    public async Task Revoke_by_id_by_key_and_all()
    {
        using var env = new TestEnv();
        using var admin = env.As("admin", "1");
        var a = new EfAccessGrantAdmin(admin);

        using (var luis = env.As("luis", "1")) Assert.Equal(new[] { 1, 3, 4 }, Ids(luis));
        Assert.Equal(1, await a.RevokeAsync(Key("u:luis")));
        using (var luis = env.As("luis", "1")) Assert.Empty(Ids(luis));
        Assert.Equal(0, await a.RevokeAsync(Key("u:luis")));
        Assert.False(await a.RevokeAsync(99999));

        var g = await a.GrantAsync(Key("u:luis"), AccessRule.All());
        Assert.True(await a.RevokeAsync(g.Id));

        // Ana is removed: she loses her grants in both companies.
        Assert.True(await a.RevokeAllAsync("u:ana") >= 3);
        using (var ana1 = env.As("ana", "1")) Assert.Empty(Ids(ana1));
        using (var ana2 = env.As("ana", "2")) Assert.Empty(Ids(ana2));
    }

    [Fact]
    public async Task Replace_swaps_rules_only_under_that_key()
    {
        using var env = new TestEnv();
        using var admin = env.As("admin", "1");
        var a = new EfAccessGrantAdmin(admin);

        // Ana (company 1): from "department" to explicit values
        await a.ReplaceAsync(Key("u:ana"), [AccessRule.ForValues("Id", new[] { 4 })]);
        using (var ana1 = env.As("ana", "1")) Assert.Equal(new[] { 4 }, Ids(ana1));
        // Ana's company 2 is untouched
        using (var ana2 = env.As("ana", "2")) Assert.Equal(new[] { 6 }, Ids(ana2));

        // No rules means revoke
        await a.ReplaceAsync(Key("u:ana"), []);
        using (var ana1 = env.As("ana", "1")) Assert.Empty(Ids(ana1));

        // Several rules are combined with OR
        await a.ReplaceAsync(Key("u:ana"), [AccessRule.ForValues("Id", new[] { 1 }), AccessRule.ForValues("Id", new[] { 4 })]);
        using (var ana1 = env.As("ana", "1")) Assert.Equal(new[] { 1, 4 }, Ids(ana1));
    }
}
