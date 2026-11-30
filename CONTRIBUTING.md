# Contributing

Thanks for your interest in RowAccess.EntityFrameworkCore. Bug reports, documentation fixes, tests and code are all welcome.

By participating you agree to follow the [code of conduct](CODE_OF_CONDUCT.md). Security problems must be reported privately as described in the [security policy](SECURITY.md), not as public issues.

## Before you start

- **Bugs**: search the [existing issues](https://github.com/Noruka/RowAccess.EntityFrameworkCore/issues) first. If it is new, open a bug report with a minimal reproduction: entity configuration, grants, the query and the provider.
- **Features and API changes**: open an issue to discuss the idea before writing code. The library is in preview and the API can still change, but changes need to fit the [design decisions](docs/design-decisions.md).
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
3. Run the whole test suite on SQLite. If your change affects the generated SQL, the write validation or provider-specific behaviour, also run it against PostgreSQL and MySQL (and SQL Server if you can).
4. Update the documentation (`README.md`, `docs/`) when behaviour or public API changes.
5. Add an entry under `[Unreleased]` in [CHANGELOG.md](CHANGELOG.md) for user-visible changes.
6. Open a pull request against `master` and fill in the template.

There is no continuous integration for the test suite yet, so please state in the pull request which providers you ran the tests against.

### Guidelines

- **English only**: code, identifiers, comments, exception messages, tests, test data and documentation.
- **Public API is documented** with XML documentation comments. Avoid comments that only repeat what the code says; explain the why when it is not obvious.
- **Fail closed**: when the library cannot guarantee a filter is applied, it throws. Never drop a condition or a check silently.
- **Provider-agnostic**: use LINQ that EF Core can translate on every provider. Provider-specific code needs a strong reason and tests on that provider.
- **Keep the query cache healthy**: per-user values must become SQL parameters, not constants in the expression tree.
- **Tests**: every bug fix comes with a test that fails without it. Follow the existing structure in `tests/RowAccess.EntityFrameworkCore.Tests`, which uses a sample domain (employees, departments and vacations across two companies) through `TestEnv`.
- **Match the existing style**: nullable reference types enabled, file-scoped namespaces, `var` where the type is obvious.

### Commits and pull requests

- Keep pull requests focused on one change.
- Write commit messages in the imperative mood ("Add field rule for enums", not "Added...").
- The `master` branch is protected: every change goes through a pull request.

## Versioning and releases

Versions follow [Semantic Versioning](https://semver.org/) with the major version aligned with EF Core (`10.x` targets EF Core 10), for example `10.0.0-preview.1`.

Releases are made by the maintainers: they update the changelog and push a `v*` tag (for example `v10.0.0-preview.1`). The publish workflow then builds, tests, packs and pushes the packages to NuGet.

## License

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
