# MinimalKafka

MinimalKafka is a .NET library for Kafka consumers and producers with minimal-API-style routing, middleware, resilience, and stream processing.

- Use the .NET SDK selected by `global.json`; package management is NuGet, with versions centralized in `Directory.Packages.props`.
- Build for validation with `dotnet build -c Release -p:GeneratePackageOnBuild=false`. Run CI-style tests with `dotnet test -c Release --no-build`.
- Consult the relevant guide before changing or validating an area:
  - [Build and test](docs/agent-guides/build-and-test.md)
  - [Architecture](docs/agent-guides/architecture.md)
  - [Code and test conventions](docs/agent-guides/code-and-test-conventions.md)
