namespace RowAccess.Sample.Api.Endpoints;

public static class SampleIndex
{
    public const string Text = """
        RowAccess sample API. Open requests.http for every case and its expected result.

        Identity (development headers, no identity provider):
          X-User: ana | bea | carl | dani | luis | eva | olga   a user (claim "sub")
          X-Client: payroll                                     a machine client (claim "client_id")
          X-Roles: hr, auditor, admin                           comma-separated roles
          X-Company: 1 | 2 | 1,2                                the active context(s)
          X-Tenant: main (default) | branch                     the tenant database

        Endpoints:
          GET    /me                               subject, contexts and loaded grants
          GET    /vacations                        filtered read
          GET    /vacations/entities               whole entities (fails if a column is denied)
          GET    /vacations/unfiltered             no filter (always fails closed)
          GET    /vacations/ignore-filter          IgnoreAccessFilter (auditor only)
          GET    /vacations/search?reason=x        Where on a possibly denied column
          GET    /vacations/with-employee          reference navigation
          GET    /vacations/join-employees         Join
          GET    /vacations/count-by-employee      GroupBy
          POST   /vacations                        create
          PUT    /vacations/{id}                   update
          DELETE /vacations?ids=1,2                delete (denied rows are skipped)
          POST   /vacations/make-public            ExecuteUpdate with the Update filter
          POST   /vacations/bulk-delete-with-read-filter  wrong filter for a bulk delete
          GET    /employees                        denied column (Salary)
          GET    /employees/with-vacations         filtered collection navigation
          GET    /employees/include-vacations      Include
          POST   /employees                        read-only entity
          GET    /departments                      nested collections
          GET    /expenses                         Scope, Values (named path) and Fields rules
          DELETE /expenses/{id}                    disabled action
          POST   /admin/grants                     add a grant (X-Roles: admin)
          DELETE /admin/grants/{id}                revoke a grant (X-Roles: admin)
          POST   /admin/reset                      recreate the tenant database (X-Roles: admin)
        """;
}
