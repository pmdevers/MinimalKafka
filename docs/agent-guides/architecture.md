# Architecture

## Consumer and producer flow

`src/MinimalKafka` contains the core library. `AddMinimalKafka` registers consumer/producer services, serialization, middleware, topic registration, and the default in-memory stream store. `MapTopic` and `MapStream` are the application-builder entry points.

`KafkaConsumerBackgroundService` subscribes to registrations in `TopicRegistry`. For each consumed message it creates an async DI scope, constructs a `KafkaContext`, composes the consumer middleware pipeline, invokes the handler, and commits the offset only after successful processing. `IConsumerRuntimeControl` exposes runtime start/stop control.

`HandlerAdapter` converts `MapTopic` delegates into `ConsumerDelegate`s. `KafkaContext` carries message metadata, headers, the topic format, cancellation token, scoped services, and producer.

Consumer middleware (`IConsumerMiddleware`) wraps a `ConsumerDelegate`. Producer middleware (`IProducerMiddleware`) wraps `ProducerContext`. In both pipelines, registration order determines execution order: the first middleware wraps the later middleware and handler.

`KafkaMessageProducer` applies topic naming, correlation ID propagation, event-type headers, serialization, and producer middleware before publishing through Confluent.Kafka.

## Serialization and topics

`IKafkaSerializerRegistry` selects serializers by format. `HandlerAdapter` deserializes key/value bindings through the registry; `byte[]` and `string` bindings bypass configured serializers. `MapTopic`, `MapStream`, and producer calls use logical topic names, converted by `ITopicNamingConvention` before Kafka operations. Schema Registry subjects derive from the physical topic name.

## Streams and aggregates

`StreamSourceBuilder` provides terminal processing, joins, branches, and table materialization using the configured `IKafkaStoreFactory`. `src/MinimalKafka.RocksDB` replaces the default in-memory store with RocksDB-backed storage.

`src/MinimalKafka.Generators` is a Roslyn incremental generator that creates typed projector implementations from `[AggregateProjector<TKey, TState>]` partial classes. `src/MinimalKafka` consumes it as an analyzer; generated templates live in `src/MinimalKafka.Generators/Templates`. Keep generated templates, generator validation/diagnostics, and runtime behavior aligned.

`src/MinimalKafka.Dashboard` is the optional dashboard library. It registers dashboard services and maps endpoints for consumer status/control, group members, offsets, and topic messages.
