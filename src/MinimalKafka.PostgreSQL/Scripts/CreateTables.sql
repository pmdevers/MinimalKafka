CREATE TABLE IF NOT EXISTS minimal_kafka.streams (
    store_namespace text NOT NULL,
    topic text NOT NULL,
    key bytea NOT NULL,
    value bytea NOT NULL,
    PRIMARY KEY (store_namespace, topic, key)
);
CREATE TABLE IF NOT EXISTS minimal_kafka.task_streams (
    store_namespace text NOT NULL,
    store_name text NOT NULL,
    topology_id text NOT NULL,
    partition integer NOT NULL,
    key bytea NOT NULL,
    value bytea NOT NULL,
    PRIMARY KEY (store_namespace, store_name, topology_id, partition, key)
);
CREATE TABLE IF NOT EXISTS minimal_kafka.aggregates (
    store_id text NOT NULL,
    key bytea NOT NULL,
    state bytea NOT NULL,
    offsets bytea NOT NULL,
    revision bigint NOT NULL,
    PRIMARY KEY (store_id, key)
);
CREATE TABLE IF NOT EXISTS minimal_kafka.outbox (
    id uuid PRIMARY KEY,
    store_id text NOT NULL,
    sequence bigint GENERATED ALWAYS AS IDENTITY UNIQUE,
    message bytea NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_outbox_store_sequence
    ON minimal_kafka.outbox (store_id, sequence);
