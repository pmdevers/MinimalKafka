# Code and test conventions

## C# and project structure

- Public extension APIs use C# 14 extension blocks (for example, `extension(IApplicationBuilder builder)`).
- Follow the root `.editorconfig`: four-space indentation, CRLF in C# files, file-scoped namespaces, and its explicit-type preferences.
- Preserve cancellation through consumer and producer operations. Propagate correlation IDs across consume/produce flows.
- Register consumer and producer middleware through their existing pipeline abstractions; do not bypass scoped DI resolution.
- Use `TopicNamingOptions`/`ITopicNamingConvention` for physical topic naming instead of applying name transformations at individual call sites.

## Handler binding

`MapTopic` handlers return `Task` or `void`. `KafkaContext` and `CancellationToken` parameters bind directly. Use `[FromKey]`, `[FromValue]`, `[FromHeader]`, or `[FromServices]` for explicit parameter binding; a parameter named `key` or `value` can use the corresponding implicit binding when no explicit binding of that kind is declared. Other parameters are resolved from the message scope's services.

## Aggregate projectors and source generation

- Projectors use `[AggregateProjector<TKey, TState>]` and must be top-level, non-generic, partial classes with exactly one projector attribute.
- `Apply` handlers return `ApplyResults<TState>`, handle a distinct event type, and take either `(TState current, TEvent event)` or `(TKey key, TState current, TEvent event)`. A handler may also take one `KafkaContext` parameter in any position. The generator validates these shapes; update its diagnostics and tests if changing them.
- `MapProjector` requires `EventsTopic`, `StateTopic`, and `ErrorTopic`. A projector is created from the message scope per message and disposed when it implements `IDisposable` or `IAsyncDisposable`.
- Generator diagnostics `MKP001` through `MKP008` document enforced constraints. Changes to generator signatures, diagnostics, templates, or dispatch should be covered by generator/runtime tests.

## Tests

Tests use xUnit facts/theories, AwesomeAssertions, and NSubstitute; test-project global usings provide those namespaces. Keep new tests with the relevant existing test area. Generator runtime tests instantiate generated projectors and cover dispatch, serialization, headers, DI construction, and disposal behavior.
