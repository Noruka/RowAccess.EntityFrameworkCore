using Microsoft.EntityFrameworkCore;
using RowAccess.EntityFrameworkCore;
using Xunit.Abstractions;

namespace RowAccess.EntityFrameworkCore.Tests;

public class ScenarioTests(ITestOutputHelper output)
{
    private static List<int> Ids(IQueryable<Vacation> q) => q.OrderBy(v => v.Id).Select(v => v.Id).ToList();

    // ---------- Filas: scopes, valores, All, contexto, M2M ----------

    [Fact]
    public void Department_scope_returns_colleagues_in_active_company()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        using var bea = env.As("bea", "1");
        using var carl = env.As("carl", "1");

        Assert.Equal(new[] { 1, 2, 3 }, Ids(ana.Vacations.ApplyAccessFilter()));
        Assert.Equal(new[] { 1, 2, 3 }, Ids(bea.Vacations.ApplyAccessFilter()));
        Assert.Equal(new[] { 4 }, Ids(carl.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void Same_user_gets_different_rules_in_other_company()
    {
        using var env = new TestEnv();
        using var ana2 = env.As("ana", "2");
        // En la empresa 2 solo "own", y "own" se resuelve con SU ficha de esa empresa (empleado 5).
        Assert.Equal(new[] { 6 }, Ids(ana2.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void All_rule_still_respects_tenant_and_missing_grants_in_other_company_deny()
    {
        using var env = new TestEnv();
        using var hr1 = env.As("rrhh", "1", roles: ["hr"]);
        using var hr2 = env.As("rrhh", "2", roles: ["hr"]);
        Assert.Equal(new[] { 1, 2, 3, 4 }, Ids(hr1.Vacations.ApplyAccessFilter()));
        Assert.Empty(Ids(hr2.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void Values_rule_filters_by_explicit_keys()
    {
        using var env = new TestEnv();
        using var luis = env.As("luis", "1");
        Assert.Equal(new[] { 1, 3, 4 }, Ids(luis.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void Machine_subject_with_null_context_grant_works_in_any_company()
    {
        using var env = new TestEnv();
        using var m2 = env.As("payroll", "2", kind: SubjectKind.Machine);
        using var m1 = env.As("payroll", "1", kind: SubjectKind.Machine);
        Assert.Equal(new[] { 5, 6 }, Ids(m2.Vacations.ApplyAccessFilter()));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Ids(m1.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void Subject_without_grants_gets_nothing()
    {
        using var env = new TestEnv();
        using var nobody = env.As("nobody", "1");
        Assert.Empty(Ids(nobody.Vacations.ApplyAccessFilter()));
    }

    // ---------- Sin identidad / sin contexto ----------

    [Fact]
    public void Missing_identity_default_is_deny()
    {
        using var env = new TestEnv();
        using var anon = env.As(null, "1");
        Assert.Empty(Ids(anon.Vacations.ApplyAccessFilter()));
    }

    [Fact]
    public void Missing_identity_throw_allow_and_custom_filter()
    {
        using (var env = new TestEnv(o => o.MissingIdentity = MissingIdentityBehavior.Throw))
        {
            using var anon = env.As(null, "1");
            Assert.Throws<AccessContextMissingException>(() => anon.Vacations.ApplyAccessFilter());
        }
        using (var env = new TestEnv(o => o.MissingIdentity = MissingIdentityBehavior.Allow))
        {
            using var anon = env.As(null, "1");
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, Ids(anon.Vacations.ApplyAccessFilter()));
        }
        using (var env = new TestEnv(vacationExtra: v =>
                   v.OnMissingIdentity(_ => MissingDecision.Filter<Vacation>(x => x.IsPublic))))
        {
            using var anon = env.As(null, "1");
            Assert.Equal(new[] { 2 }, Ids(anon.Vacations.ApplyAccessFilter()));
        }
    }

    [Fact]
    public void Missing_context_is_denied_or_throws_by_config()
    {
        using (var env = new TestEnv())
        {
            using var ana = env.As("ana", null);
            Assert.Empty(Ids(ana.Vacations.ApplyAccessFilter()));
        }
        using (var env = new TestEnv(o => o.MissingContext = MissingIdentityBehavior.Throw))
        {
            using var ana = env.As("ana", null);
            Assert.Throws<AccessContextMissingException>(() => ana.Vacations.ApplyAccessFilter());
        }
    }

    // ---------- Caché de consultas y parametrización ----------

    [Fact]
    public void Different_users_same_rule_shape_reuse_one_compiled_query()
    {
        using var env = new TestEnv();
        // La forma también incluye las reglas de las entidades a las que se puede navegar (Employee):
        // Carl recibe la misma regla de Employee que Bea para que ambos compartan forma completa.
        env.AddGrants(AccessGrant.Create("u:carl", "1", "employees.read", nameof(Employee), AccessRule.ForScope("department", "Salary")));
        using var ana = env.As("ana", "1");
        using var bea = env.As("bea", "1");
        using var carl = env.As("carl", "1");
        using var hr = env.As("rrhh", "1", roles: ["hr"]);

        List<int> Run(TestDb d) => d.Vacations.ApplyAccessFilter().Select(v => v.Id).OrderBy(i => i).ToList();

        var c0 = env.CompileCount; var i0 = env.Interceptor!.Invocations;
        Run(bea);
        var c1 = env.CompileCount; var i1 = env.Interceptor.Invocations;
        Run(carl); Run(bea);
        var c2 = env.CompileCount; var i2 = env.Interceptor.Invocations;
        Run(ana);
        var c3 = env.CompileCount;
        Run(hr);
        var c4 = env.CompileCount;

        output.WriteLine($"compilaciones: bea {c1 - c0}; carl+bea {c2 - c1}; ana (otra regla de Employee) {c3 - c2}; hr (All) {c4 - c3}");
        output.WriteLine($"invocaciones del interceptor: primera ejecución {i1 - i0}, siguientes 2 ejecuciones {i2 - i1}");

        Assert.Equal(1, c1 - c0);   // primera vez: se compila
        Assert.Equal(0, c2 - c1);   // otro usuario con la misma forma de reglas: ninguna compilación nueva
        Assert.Equal(1, c3 - c2);   // misma regla de Vacation pero otra de Employee (own): otra forma
        Assert.Equal(1, c4 - c3);   // la regla All genera otra forma: una compilación más (acotado por tipos de regla)
    }

    [Fact]
    public void Department_scope_translates_to_exists_subquery_with_parameters()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        var sql = ana.Vacations.ApplyAccessFilter().Select(v => v.Id).ToQueryString();
        output.WriteLine(sql);
        Assert.Contains("EXISTS", sql);
        Assert.DoesNotContain("RowAccess", sql, StringComparison.OrdinalIgnoreCase); // los marcadores no llegan al SQL
    }

    // ---------- Columnas denegadas ----------

    [Fact]
    public void Denied_column_is_omitted_from_select_sql_and_value_is_default()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        using var hr = env.As("rrhh", "1", roles: ["hr"]);

        var qa = ana.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => new { v.Id, v.Reason });
        var sqlA = qa.ToQueryString();
        output.WriteLine("ANA:\n" + sqlA);
        Assert.DoesNotContain("Reason", sqlA);
        var rowsA = qa.ToList();
        Assert.Equal(3, rowsA.Count);
        Assert.All(rowsA, r => Assert.Null(r.Reason));

        var qh = hr.Vacations.ApplyAccessFilter().OrderBy(v => v.Id).Select(v => new { v.Id, v.Reason });
        var sqlH = qh.ToQueryString();
        output.WriteLine("HR:\n" + sqlH);
        Assert.Contains("Reason", sqlH);
        Assert.Equal("Boda", qh.ToList()[0].Reason);
    }

    [Fact]
    public void Denied_column_in_where_orderby_or_ef_property_throws()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        var q = ana.Vacations.ApplyAccessFilter();

        Assert.Throws<DeniedColumnException>(() => q.Where(v => v.Reason == "Boda").Select(v => v.Id).ToList());
        Assert.Throws<DeniedColumnException>(() => q.OrderBy(v => v.Reason).Select(v => v.Id).ToList());
        Assert.Throws<DeniedColumnException>(() => q.Where(v => EF.Property<string>(v, "Reason") == "Boda").Select(v => v.Id).ToList());
    }

    [Fact]
    public void Whole_entity_with_denied_columns_requires_projection_but_not_without_denials()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        using var hr = env.As("rrhh", "1", roles: ["hr"]);

        Assert.Throws<DeniedColumnException>(() => ana.Vacations.ApplyAccessFilter().ToList());
        Assert.Throws<DeniedColumnException>(() => ana.Vacations.ApplyAccessFilter().FirstOrDefault());
        Assert.Throws<DeniedColumnException>(() => ana.Vacations.ApplyAccessFilter().Select(v => new { v }).ToList());
        Assert.Equal(4, hr.Vacations.ApplyAccessFilter().ToList().Count);
    }

    [Fact]
    public void Employee_salary_is_omitted_for_department_viewer()
    {
        using var env = new TestEnv();
        using var bea = env.As("bea", "1");
        var rows = bea.Employees.ApplyAccessFilter().OrderBy(e => e.Id).Select(e => new { e.Name, e.Salary }).ToList();
        Assert.Equal(new[] { "Ana", "Bea" }, rows.Select(r => r.Name).ToArray());
        Assert.All(rows, r => Assert.Equal(0m, r.Salary));
    }

    // ---------- Fail-closed ----------

    [Fact]
    public void Reading_protected_entity_without_ApplyAccessFilter_throws()
    {
        using var env = new TestEnv();
        using var ana = env.As("ana", "1");
        Assert.Throws<UnguardedQueryException>(() => ana.Vacations.ToList());
        Assert.Throws<UnguardedQueryException>(() => ana.Employees.Select(e => e.Id).ToList());
        Assert.Equal(3, ana.Departments.ToList().Count); // entidad no protegida: libre
    }

    [Fact]
    public void Without_interceptor_the_guard_marker_fails_closed()
    {
        using var env = new TestEnv(registerInterceptor: false);
        using var ana = env.As("ana", "1");
        Assert.ThrowsAny<Exception>(() => ana.Vacations.ApplyAccessFilter().Select(v => v.Id).ToList());
    }

    // ---------- Eventos ----------

    [Fact]
    public void Before_event_can_add_predicate_and_bypass_and_after_event_reports()
    {
        using var env = new TestEnv();
        AfterAccessFilterArgs? after = null;
        env.Options.Events.OnBeforeAccessFilter += a =>
        {
            if (a.EntityType != typeof(Vacation)) return;
            if (a.Access.Subject?.Id == "support") a.Bypass = true;
            else a.AddPredicate<Vacation>(v => !v.IsPublic);
        };
        env.Options.Events.OnAfterAccessFilter += a => { if (a.Access.Subject?.Id == "ana") after = a; };

        using var ana = env.As("ana", "1");
        Assert.Equal(new[] { 1, 3 }, Ids(ana.Vacations.ApplyAccessFilter())); // 2 es pública y queda fuera por el predicado extra
        Assert.NotNull(after);
        Assert.Equal("Rules", after!.Decision);
        Assert.Equal(new[] { "Reason" }, after.DeniedColumns.ToArray());
        Assert.NotNull(after.Predicate);

        using var support = env.As("support", "1");
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, Ids(support.Vacations.ApplyAccessFilter()));
    }
}
