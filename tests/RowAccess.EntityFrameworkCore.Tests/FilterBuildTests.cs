using Microsoft.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

/// <summary>What the filter builder puts in the guards: read-denied columns of write guards and navigation filters.</summary>
public class FilterBuildTests
{
    private static IQueryable<Vacation> Source(TestDb db, AccessAction action, bool automatic)
        => automatic ? db.Vacations : db.Vacations.ApplyAccessFilter(action);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteUpdate_and_ExecuteDelete_cannot_use_columns_the_subject_cannot_read(bool automatic)
    {
        using var env = new TestEnv(automatic: automatic);
        env.AddGrants(
            AccessGrant.Create("u:ana", "1", "vacations.update", nameof(Vacation), AccessRule.ForScope("own")),
            AccessGrant.Create("u:ana", "1", "vacations.delete", nameof(Vacation), AccessRule.ForScope("own")),
            AccessGrant.Create("u:ana", "2", "vacations.update", nameof(Vacation), AccessRule.ForScope("own")));

        using (var ana = env.As("ana", "1")) // Reason is denied to her in company 1
        {
            Assert.Throws<DeniedColumnException>(() => Source(ana, AccessAction.Update, automatic)
                .ExecuteUpdate(s => s.SetProperty(v => v.Days, v => v.Reason.Length)));
            Assert.Throws<DeniedColumnException>(() => Source(ana, AccessAction.Update, automatic)
                .ExecuteUpdate(s => s.SetProperty(v => v.Reason, "x")));
            Assert.Throws<DeniedColumnException>(() => Source(ana, AccessAction.Update, automatic)
                .Where(v => v.Reason == "Wedding").ExecuteUpdate(s => s.SetProperty(v => v.IsPublic, true)));
            Assert.Throws<DeniedColumnException>(() => Source(ana, AccessAction.Delete, automatic)
                .Where(v => v.Reason == "Wedding").ExecuteDelete());

            Assert.Equal(2, Source(ana, AccessAction.Update, automatic).Where(v => v.Id > 0).ExecuteUpdate(s => s.SetProperty(v => v.IsPublic, true)));
        }

        using (var ana = env.As("ana", "2")) // Reason is visible to her in company 2
        {
            Assert.Equal(1, Source(ana, AccessAction.Update, automatic)
                .Where(v => v.Reason == "Summer").ExecuteUpdate(s => s.SetProperty(v => v.Reason, "Winter")));
        }

        using var bypass = env.AsBypass();
        var all = bypass.Vacations.ApplyAccessFilter().OrderBy(v => v.Id);
        Assert.Equal(["Wedding", "Trip", "Sick leave", "Holiday", "Surgery", "Winter"], all.Select(v => v.Reason).ToArray());
        Assert.Equal([1, 2], all.Where(v => v.IsPublic).Select(v => v.Id).ToArray());
    }

    [Fact]
    public void Automatic_mode_builds_only_the_navigation_filters_the_query_needs()
    {
        using var env = new TestEnv(automatic: true);
        var built = new List<string>();
        env.Options.Events.OnAfterAccessFilter += a => built.Add(a.NavigatedFrom is null ? a.EntityType.Name : $"{a.EntityType.Name}<-{a.NavigatedFrom.Name}");
        using var ana = env.As("ana", "1");

        // Vacation reaches itself (Employee.Vacations), so that filter stays; Employee is never navigated.
        Assert.Equal([1, 2, 3], ana.Vacations.OrderBy(v => v.Id).Select(v => v.Id).ToArray());
        Assert.Equal(["Vacation<-Vacation", "Vacation"], Drain(built));

        // Navigating builds the target's filter, which still applies: Ana only sees herself.
        Assert.Equal("Ana,Ana,", string.Join(",", ana.Vacations.OrderBy(v => v.Id).Select(v => v.Employee.Name)));
        Assert.Equal(["Vacation<-Vacation", "Employee<-Vacation", "Vacation"], Drain(built));

        // Also when the navigation is inside a captured query.
        var departments = ana.Vacations.Where(v => v.Employee.Name == "Ana").Select(v => v.Employee.DepartmentId);
        Assert.Equal(["Eng"], ana.Departments.Where(d => departments.Contains(d.Id)).Select(d => d.Name).ToArray());
        Assert.Equal(["Vacation<-Vacation", "Employee<-Vacation", "Vacation"], Drain(built));

        // An explicit filter is composed later, so it keeps every reachable navigation filter.
        Assert.Equal([1, 2, 3], ana.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToArray());
        Assert.Equal(["Vacation<-Vacation", "Employee<-Vacation", "Vacation"], Drain(built));
    }

    private static string[] Drain(List<string> built)
    {
        var result = built.ToArray();
        built.Clear();
        return result;
    }
}
