using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using Xunit.Abstractions;

namespace RowAccess.EntityFrameworkCore.Tests
{
    public class ContextAndNamingTests(ITestOutputHelper output)
    {
        [Fact]
        public void Context_is_whatever_the_integrator_binds_here_a_guid_workspace()
        {
            using var env = new TestEnv();
            env.AddGrants(AccessGrant.Create("u:ana", TestEnv.WorkspaceA.ToString(), "documents.read", "document", AccessRule.All()));

            using var inA = env.As("ana", TestEnv.WorkspaceA.ToString());
            using var inB = env.As("ana", TestEnv.WorkspaceB.ToString());
            Assert.Equal(new[] { "A1", "A2" }, inA.Documents.ApplyAccessFilter().OrderBy(d => d.Id).Select(d => d.Title).ToList().ToArray());
            Assert.Empty(inB.Documents.ApplyAccessFilter().Select(d => d.Title).ToList()); // another context, no grants

            using var bad = env.As("ana", "not-a-guid");
            Assert.Throws<AccessControlException>(() => bad.Documents.ApplyAccessFilter().Select(d => d.Id).ToList());
        }

        [Fact]
        public void Grants_use_the_stable_configured_name_not_the_clr_type_name()
        {
            using var env = new TestEnv();
            Assert.Equal("document", env.Options.EntityName<Document>());
            // A grant with the CLR type name does not apply: the contract is the configured name.
            env.AddGrants(AccessGrant.Create("u:bea", TestEnv.WorkspaceA.ToString(), "documents.read", nameof(Document), AccessRule.All()));
            using var bea = env.As("bea", TestEnv.WorkspaceA.ToString());
            Assert.Empty(bea.Documents.ApplyAccessFilter().Select(d => d.Id).ToList());
        }

        [Fact]
        public void Two_types_with_the_same_name_must_use_distinct_entity_names()
        {
            var options = new AccessOptions().Entity<Vacation>(e => e.Permission("vacations.read"));
            Assert.Throws<InvalidOperationException>(() => options.Entity<Other.Vacation>(e => e.Permission("x")));
            options.Entity<Other.Vacation>("other-vacation", e => e.Permission("x")); // with its own name, it works
        }

        [Fact]
        public void Values_rule_follows_the_provider_collection_mode_and_shares_compilation()
        {
            using var env = new TestEnv();
            env.AddGrants(AccessGrant.Create("u:mia", "1", "vacations.read", nameof(Vacation), AccessRule.ForValues("Id", new[] { 2, 4, 3 })));
            using var luis = env.As("luis", "1"); // Values [1, 3, 4]
            using var mia = env.As("mia", "1");   // Values [2, 4, 3]

            IQueryable<int> Q(TestDb d) => d.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => v.Id);
            var sql = Q(luis).ToQueryString();
            output.WriteLine(sql);
            var body = TestProvider.SqlBody(sql);
            Assert.DoesNotContain("json_each", body);   // the JSON mode is no longer forced
            Assert.DoesNotContain("JSON_TABLE", body);
            // MySQL (Microting fork 10.0.x) inlines the list as constants IN (1, 3, 4) unless
            // UseParameterizedCollectionMode(MultipleParameters) is set. TestProvider sets it, as the README recommends.
            Assert.DoesNotMatch(@"\b3\b", body); // values are parameters, not literals
            if (TestProvider.Name is "sqlite" or "sqlserver" or "mysql") Assert.Contains("IN (@", body); // EF 10: one parameter per value
            if (TestProvider.Name == "postgres") Assert.Contains("= ANY (@", body);      // Npgsql: native array

            var c0 = env.CompileCount;
            Assert.Equal(new[] { 1, 3, 4 }, Q(luis).ToList().ToArray());
            var c1 = env.CompileCount;
            Assert.Equal(new[] { 2, 3, 4 }, Q(mia).ToList().ToArray());
            Assert.Equal(c1, env.CompileCount);         // different values, same compiled query
            Assert.Equal(1, c1 - c0);
        }
    }
}

namespace RowAccess.EntityFrameworkCore.Tests.Other
{
    public class Vacation { public int Id { get; set; } }
}
