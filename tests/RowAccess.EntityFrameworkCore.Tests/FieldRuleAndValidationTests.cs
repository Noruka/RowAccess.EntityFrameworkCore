using System.Text.Json;
using Json.Schema;
using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;

namespace RowAccess.EntityFrameworkCore.Tests;

public class FieldRuleAndValidationTests
{
    private static int[] Ids(TestDb db) => db.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id).ToList().ToArray();
    private static AccessGrant G(string subject, AccessRule rule)
        => AccessGrant.Create(subject, "1", "vacations.read", nameof(Vacation), rule);

    [Fact]
    public void Field_rules_translate_to_sql_with_closed_operators()
    {
        using var env = new TestEnv();
        env.AddGrants(
            G("u:f1", AccessRule.ForFields(FieldCondition.Of("Id", FieldOperator.Between, 2, 3))),
            G("u:f2", AccessRule.ForFields(FieldCondition.Of("EmployeeId", FieldOperator.Ne, 1), FieldCondition.Of("IsPublic", FieldOperator.Eq, false))),
            G("u:f3", AccessRule.ForFields(FieldCondition.Of("Reason", FieldOperator.Ge, "T"))),        // string: Trip, Wedding
            G("u:f4", AccessRule.ForFields(FieldCondition.Of("Id", FieldOperator.NotIn, 1, 2))),
            G("u:f5", AccessRule.ForFields(FieldCondition.Of("Id", FieldOperator.Lt, 2)))  ,
            G("u:f5", AccessRule.ForFields(FieldCondition.Of("Id", FieldOperator.Gt, 3))));             // two rules: OR

        using (var f1 = env.As("f1", "1")) Assert.Equal(new[] { 2, 3 }, Ids(f1));
        using (var f2 = env.As("f2", "1")) Assert.Equal(new[] { 3, 4 }, Ids(f2));
        using (var f3 = env.As("f3", "1")) Assert.Equal(new[] { 1, 2 }, Ids(f3));
        using (var f4 = env.As("f4", "1")) Assert.Equal(new[] { 3, 4 }, Ids(f4));
        using (var f5 = env.As("f5", "1")) Assert.Equal(new[] { 1, 4 }, Ids(f5));
        using (var f2 = env.As("f2", "1"))
        {
            var sql = f2.Vacations.ApplyAccessFilter().Select(v => v.Id).ToQueryString();
            Assert.Matches(@"[`""\[]EmployeeId[`""\]] <> @", TestProvider.SqlBody(sql));
        }
    }

    [Fact]
    public void Validator_rejects_grants_that_do_not_match_the_configuration()
    {
        using var env = new TestEnv();
        var o = env.Options;
        using var db = env.AsBypass();
        IReadOnlyList<string> V(string entity, string permission, AccessRule rule, string? ctx = "1", string subject = "u:ana")
            => AccessGrantValidator.Validate(o, new AccessGrantKey(subject, ctx, permission, entity), rule, db.Model);

        Assert.Empty(V("Vacation", "vacations.read", AccessRule.ForScope("department", "Reason")));
        Assert.NotEmpty(V("Nope", "vacations.read", AccessRule.All()));                                   // entity
        Assert.NotEmpty(V("Vacation", "employees.read", AccessRule.All()));                               // permission of another entity
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.All(), subject: "ana"));               // subject without prefix
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.All(), ctx: "one"));                   // context not convertible
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.ForScope("manager")));                 // unknown scope
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.ForValues("Nope", new[] { 1 })));      // property
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.ForValues("Id", new[] { "x" })));      // value type
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.ForFields(FieldCondition.Of("Id", FieldOperator.Between, 1))));   // arity
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.ForFields(FieldCondition.Of<int>("Id", FieldOperator.IsNull)))); // not nullable
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.All("CompanyId")));                    // denying the context
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.All("Id")));                           // denying the key
        Assert.NotEmpty(V("Vacation", "vacations.read", AccessRule.All("Nope")));                         // unknown column
    }

    [Fact]
    public async Task Grant_admin_validates_before_saving()
    {
        using var env = new TestEnv();
        using var db = env.AsBypass();
        var admin = new EfAccessGrantAdmin(db, env.Options);
        await Assert.ThrowsAsync<AccessRuleValidationException>(() =>
            admin.GrantAsync(new AccessGrantKey("u:ana", "1", "vacations.read", "Vacation"), AccessRule.ForScope("manager")));
        var ok = await admin.GrantAsync(new AccessGrantKey("u:ana", "1", "vacations.update", "Vacation"), AccessRule.ForScope("own"));
        Assert.True(ok.Id > 0);
    }

    [Fact]
    public void Serialized_rules_match_the_published_json_schema()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "access-rule.schema.json");
        var schema = JsonSchema.FromText(File.ReadAllText(path));
        AccessRule[] valid =
        [
            AccessRule.All("Reason"),
            AccessRule.ForScope("department"),
            AccessRule.ForValues("Id", new[] { 1, 2 }),
            AccessRule.ForFields(FieldCondition.Of("Amount", FieldOperator.Between, 0, 1000), FieldCondition.Of<int>("ClosedAt", FieldOperator.IsNull))
        ];
        foreach (var r in valid)
            Assert.True(schema.Evaluate(JsonDocument.Parse(r.ToJson()).RootElement).IsValid, r.ToJson());

        string[] invalid =
        [
            """{"kind":"Script","code":"x => true"}""",                                  // no free-form expressions
            """{"kind":"Fields","conditions":[{"property":"Id","op":"Between","values":[1]}]}""",
            """{"kind":"Scope"}""",
            """{"kind":"Values","property":"Id","values":[]}"""
        ];
        foreach (var j in invalid)
            Assert.False(schema.Evaluate(JsonDocument.Parse(j).RootElement).IsValid, j);
    }
}
