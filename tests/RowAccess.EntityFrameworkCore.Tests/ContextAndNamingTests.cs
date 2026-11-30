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
            Assert.Empty(inB.Documents.ApplyAccessFilter().Select(d => d.Title).ToList()); // otro contexto, sin grants

            using var bad = env.As("ana", "no-es-un-guid");
            Assert.Throws<AccessControlException>(() => bad.Documents.ApplyAccessFilter().Select(d => d.Id).ToList());
        }

        [Fact]
        public void Grants_use_the_stable_configured_name_not_the_clr_type_name()
        {
            using var env = new TestEnv();
            Assert.Equal("document", env.Options.EntityName<Document>());
            // Un grant con el nombre del tipo CLR no vale: el contrato es el nombre configurado.
            env.AddGrants(AccessGrant.Create("u:bea", TestEnv.WorkspaceA.ToString(), "documents.read", nameof(Document), AccessRule.All()));
            using var bea = env.As("bea", TestEnv.WorkspaceA.ToString());
            Assert.Empty(bea.Documents.ApplyAccessFilter().Select(d => d.Id).ToList());
        }

        [Fact]
        public void Two_types_with_the_same_name_must_use_distinct_entity_names()
        {
            var options = new AccessOptions().Entity<Vacation>(e => e.Permission("vacations.read"));
            Assert.Throws<InvalidOperationException>(() => options.Entity<Other.Vacation>(e => e.Permission("x")));
            options.Entity<Other.Vacation>("other-vacation", e => e.Permission("x")); // con nombre propio, sí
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
            Assert.DoesNotContain("json_each", body);   // ya no se fuerza el modo JSON
            Assert.DoesNotContain("JSON_TABLE", body);
            // MySQL (fork Microting 10.0.x): sin UseParameterizedCollectionMode(MultipleParameters) incrusta la lista como
            // constantes IN (1, 3, 4). TestProvider lo configura, como se recomienda en el README.
            Assert.DoesNotMatch(@"\b3\b", body); // los valores van como parámetros, no como literales
            if (TestProvider.Name is "sqlite" or "sqlserver" or "mysql") Assert.Contains("IN (@", body); // EF10: un parámetro por valor
            if (TestProvider.Name == "postgres") Assert.Contains("= ANY (@", body);      // Npgsql: array nativo

            var c0 = env.CompileCount;
            Assert.Equal(new[] { 1, 3, 4 }, Q(luis).ToList().ToArray());
            var c1 = env.CompileCount;
            Assert.Equal(new[] { 2, 3, 4 }, Q(mia).ToList().ToArray());
            Assert.Equal(c1, env.CompileCount);         // valores distintos, misma compilación
            Assert.Equal(1, c1 - c0);
        }
    }
}

namespace RowAccess.EntityFrameworkCore.Tests.Other
{
    public class Vacation { public int Id { get; set; } }
}
