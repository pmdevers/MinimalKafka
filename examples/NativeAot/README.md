# NativeAOT example

Publish and run the broker-free self-test:

```sh
dotnet publish examples/NativeAot/NativeAot.csproj -c Release
examples/NativeAot/bin/Release/net10.0/linux-x64/publish/NativeAot --self-test
```

The output path depends on the platform and runtime identifier. The self-test checks
topic registration and exercises constructor-injected projector activation, JSON
serialization and deserialization, and aggregate processing without starting a
Kafka consumer. It does not test delivery through Kafka or invoke the registered
topic handlers. The direct activation in this test can preserve projector
constructors that might otherwise be trimmed; it does not prove that the mapped
projector handler is safe after trimming.

To run the consumer, start a Kafka broker at `localhost:9092` (or set
`KAFKA_BOOTSTRAP_SERVERS`) and run the published executable without `--self-test`.
It subscribes to `aot-messages`, `aot-stream`, and `aot-counter-events`.
Set `NATIVE_AOT_TOPIC_PREFIX` to isolate the topics and consumer group.
The projector expects a UTF-8 string key, a JSON value such as `{"Amount":3}`,
and the Kafka header `x-event-type: Increment`. It publishes the resulting
integer to `aot-counter-state`. Its aggregate store is in-memory and is not
suitable for production.

For example, with `kcat` installed:

```sh
printf 'key:hello\n' | kcat -b localhost:9092 -t aot-messages -P -K:
printf 'key:hello\n' | kcat -b localhost:9092 -t aot-stream -P -K:
printf 'counter-1:{"Amount":3}\n' | kcat -b localhost:9092 -t aot-counter-events -P -K: -H x-event-type=Increment
```

The JSON context is explicitly registered because NativeAOT does not support
the default reflection-based JSON serialization. The example roots
`Confluent.Kafka` to preserve interop metadata needed at startup and preserves
the default consumer middleware constructor. These are example-level workarounds;
publish warnings from MinimalKafka and its dependencies indicate additional AOT
compatibility work.
