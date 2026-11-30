# Security policy

RowAccess.EntityFrameworkCore is an access control library, so a bug can expose data that should stay hidden. Security reports are taken seriously and handled with priority.

## Supported versions

The project is a release candidate for 10.0.0. Only the latest published version receives security fixes.

| Version | Supported |
|---|---|
| Latest `10.x` pre-release | Yes |
| Older pre-releases | No |

## Reporting a vulnerability

**Do not open a public issue, discussion or pull request for a security problem.**

Report it privately through GitHub: go to the [Security tab](https://github.com/Noruka/RowAccess.EntityFrameworkCore/security) of the repository and choose **Report a vulnerability**. This opens a private advisory that only the maintainers can see.

Please include:

- the affected package and version;
- the database provider and EF Core version;
- the access configuration, grants and query that reproduce the problem (a minimal project or failing test is ideal);
- what you expected and what happened (for example, which rows or columns were exposed).

## What counts as a vulnerability

Examples of issues to report privately:

- a query, navigation or projection that returns rows or columns the rules should hide;
- a write (`SaveChanges`, `ExecuteUpdate`, `ExecuteDelete`) that is accepted although the rules deny it;
- grants from one context, tenant or cache partition applied in another;
- a way to bypass `ApplyAccessFilter`, the fail-closed checks or `CanIgnoreAccessFilter`.

Misconfiguration in an application (for example, a grant that is broader than intended) is not a vulnerability in the library, but reports about confusing APIs that make such mistakes likely are welcome as regular issues.

## What to expect

- An acknowledgement within 7 days.
- An assessment and, if confirmed, a plan for a fix. Fixes are released as a new package version and published as a GitHub security advisory.
- Credit in the advisory, unless you prefer to remain anonymous.

Please give the maintainers a reasonable time to release a fix before disclosing the issue publicly.
