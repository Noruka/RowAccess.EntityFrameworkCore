# Contributing

Thanks for your interest in RowAccess.EntityFrameworkCore. Bug reports, documentation fixes, tests and code are all welcome.

By participating you agree to follow the [code of conduct](CODE_OF_CONDUCT.md). Security problems must be reported privately as described in the [security policy](SECURITY.md), not as public issues.

## Before you start

- **Bugs**: search the [existing issues](https://github.com/Noruka/RowAccess.EntityFrameworkCore/issues) first. If it is new, open a bug report with a minimal reproduction: entity configuration, grants, the query and the provider.
- **Features and API changes**: open an issue to discuss the idea before writing code. The public API is frozen until 10.0.0, and changes need to fit the [design decisions](docs/design-decisions.md).
- **Small fixes** (typos, documentation, obvious bugs) can go straight to a pull request.

## Development setup

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Docker is optional and only needed to test against PostgreSQL, MySQL or SQL Server.

```bash
git clone https://github.com/Noruka/RowAccess.EntityFrameworkCore.git
cd RowAccess.EntityFrameworkCore
dotnet build RowAccess.EntityFrameworkCore.slnx
dotnet test RowAccess.EntityFrameworkCore.slnx
```

The tests use SQLite in memory by default. To run them against another provider, see [Running the tests](README.md#running-the-tests).

Read the [architecture](docs/architecture.md) document before changing the filter builder or the interceptors: the query interceptor only runs when EF Core compiles a query, so anything that changes its output must be part of the expression tree.

## Making changes

1. Fork the repository and create a branch from `master`.
2. Make your change, with tests.
3. Run the whole test suite on SQLite. If your change affects the generated SQL, the write validation or provider-specific behavior, also run it against PostgreSQL and MySQL (and SQL Server if you can).
4. Update the documentation (`README.md`, `docs/`) when behavior or public API changes.
5. Add an entry under `[Unreleased]` in [CHANGELOG.md](CHANGELOG.md) for user-visible changes.
6. Open a pull request against `master` and fill in the template.

The `tests` workflow builds every pull request and runs the suite on SQLite in both modes. Maintainers can start it manually (**Actions > tests > Run workflow**) to run it on PostgreSQL, SQL Server, MySQL and MariaDB too, and do so before a release. State in the pull request which other providers you ran the tests against.

### Guidelines

- **English only**: code, identifiers, comments, exception messages, tests, test data and documentation.
- **Public API is documented** with XML documentation comments. Avoid comments that only repeat what the code says; explain the why when it is not obvious.
- **Fail closed**: when the library cannot guarantee a filter is applied, it throws. Never drop a condition or a check silently.
- **Provider-agnostic**: use LINQ that EF Core can translate on every provider. Provider-specific code needs a strong reason and tests on that provider.
- **Keep the query cache healthy**: per-user values must become SQL parameters, not constants in the expression tree.
- **Tests**: every bug fix comes with a test that fails without it. Follow the existing structure in `tests/RowAccess.EntityFrameworkCore.Tests`, which uses a sample domain (employees, departments and vacations across two companies) through `TestEnv`.
- **Match the existing style**: nullable reference types enabled, file-scoped namespaces, `var` where the type is obvious.

### Public API

Both packages track their public API with [PublicApiAnalyzers](https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/PublicApiAnalyzers/PublicApiAnalyzers.Help.md). A new public member fails the build (`RS0016`) until it is listed in the project's `PublicAPI.Unshipped.txt`; the IDE code fix adds the line. Removing or changing a member listed in `PublicAPI.Shipped.txt` is a breaking change and needs a new major version. When a version is released, the maintainers move the unshipped lines to `PublicAPI.Shipped.txt`.

### Commits and pull requests

- Keep pull requests focused on one change.
- Write commit messages in the imperative mood ("Add field rule for enums", not "Added...").
- The `master` branch is protected: every change goes through a pull request.

## Validating a new EF Core version

The automatic filter and compiled query support build on internal EF Core APIs (warning `EF1001`): `AccessQueryProvider` derives from `EntityQueryProvider` and replaces `IAsyncQueryProvider`, and `AccessQueryCompiler` derives from `QueryCompiler` and replaces `IQueryCompiler`. EF Core may change these in any release, including patch releases, so validate every new EF Core version before raising the dependency or announcing support for it.

`EfCoreCompatibilityTests` pins down what the library relies on and fails with a message that names what changed:

- the constructors and virtual methods of `EntityQueryProvider` and `QueryCompiler`, and the other low-level members the library uses;
- that every RowAccess type still loads (missing EF Core types or methods are listed together);
- how EF Core calls the query provider and the query compiler, observed with probes that do not involve RowAccess;
- that `UseRowAccess` still replaces both services, and that the automatic filter and compiled queries are still applied.

The library is always compiled against its minimum EF Core version. The test project takes the EF Core version as an MSBuild property, so the suite runs the shipped binary on a newer EF Core, which is what applications do when they upgrade:

```bash
# Latest patch of the current major (the default is 10.0.*)
dotnet test RowAccess.EntityFrameworkCore.slnx -p:EfCoreVersion=10.0.15

# A new major version or a preview; it needs the matching .NET SDK
dotnet test RowAccess.EntityFrameworkCore.slnx -p:EfCoreVersion=11.0.0
dotnet test RowAccess.EntityFrameworkCore.slnx -p:EfCoreVersion=<exact preview version> -p:NpgsqlVersion=<exact preview version>
```

The package depends on EF Core `[10.0.0, 11.0.0)`, so a new major version restores with warning NU1608; widening that range is part of releasing the matching major version of RowAccess.

| Property | Default | Applies to |
|---|---|---|
| `EfCoreVersion` | `10.0.*` | `Microsoft.EntityFrameworkCore`, `.Relational`, `.Sqlite` and `.SqlServer` |
| `TestTargetFramework` | `net{major}.0` | the test project (EF Core 11 needs .NET 11) |
| `NpgsqlVersion` | `{major}.*` | `Npgsql.EntityFrameworkCore.PostgreSQL` |
| `MySqlVersion` | `{major}.*` | `Microting.EntityFrameworkCore.MySql` |
| `AspNetCoreVersion` | `{major}.*` | `Microsoft.AspNetCore.TestHost` |

Wildcards such as `11.*` never select a preview, so pass exact versions for previews. When a provider has no release for the new version yet, pin the previous one with its property and run the suite on SQLite only.

Before raising the dependency:

1. Run `EfCoreCompatibilityTests` first (`--filter FullyQualifiedName~EfCoreCompatibilityTests`). A failure there points at the EF Core change to adapt to.
2. Run the whole suite in both modes (`ROWACCESS_AUTOMATIC` unset and `ROWACCESS_AUTOMATIC=1`) on SQLite, and on PostgreSQL and SQL Server when the providers are available.
3. State the EF Core versions and providers you tested in the pull request.

## Versioning and releases

Versions follow [Semantic Versioning](https://semver.org/) with the major version aligned with EF Core (`10.x` targets EF Core 10), for example `10.0.0-preview.1`.

Releases are made by the maintainers: they update the changelog and push a `v*` tag (for example `v10.0.0-preview.1`). The publish workflow then builds, tests, packs and pushes the packages to NuGet.

## License

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
