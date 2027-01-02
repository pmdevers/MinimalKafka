# Build and test

The repository uses the .NET SDK pinned in `global.json` (`10.0.401`, rolling forward to the latest feature band). CI builds on Ubuntu 24.04.

## Build and package

Build the solution in Release without generating NuGet packages during the build:

```sh
dotnet build MinimalKafka.sln -c Release -p:GeneratePackageOnBuild=false
```

The CI sequence builds from the repository root, then tests the Release binaries:

```sh
dotnet build -c Release -p:GeneratePackageOnBuild=false
dotnet test -c Release --no-build
```

Pack the already-built projects without restoring or rebuilding:

```sh
dotnet pack -v normal --no-build --no-restore -c Release --output packages
```

## Targeted tests

Run either test project:

```sh
dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj -c Release
dotnet test test/MinimalKafka.RocksDB.Tests/MinimalKafka.RocksDB.Tests.csproj -c Release
```

Use `--filter` to run a test or test class:

```sh
dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj -c Release --filter "FullyQualifiedName~MinimalKafka.Tests.TopicBuilderTests.Use_ShouldAddDelegateMiddleware"
dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj -c Release --filter "FullyQualifiedName~KafkaProjectorGeneratorRuntimeTests"
```

The real-Kafka partition-task integration test is skipped by default. To opt in with a rootless
Podman socket, run this from the repository root:

```sh
MINIMALKAFKA_KAFKA_INTEGRATION=1 DOCKER_HOST="unix://$XDG_RUNTIME_DIR/podman/podman.sock" \
  dotnet test test/MinimalKafka.Tests/MinimalKafka.Tests.csproj -c Release \
  --filter "FullyQualifiedName~StreamTaskKafkaIntegrationTests"
```

The test uses a uniquely named Kafka container, topic, and consumer group and removes its container
when the test completes.

There is no separate lint command. The build is the lint gate: source projects treat warnings as errors and include SonarAnalyzer. `.editorconfig` is the formatting authority.

Package versions belong in the root `Directory.Packages.props`; project files reference packages without setting versions. `src/Directory.Build.props` applies source-project metadata, nullable and implicit-using settings, XML docs, and SBOM settings. `test/Directory.Build.props` configures test projects and their shared test packages.
