CREATE SCHEMA IF NOT EXISTS minimal_kafka;
CREATE TABLE IF NOT EXISTS minimal_kafka.schema_version (
    id integer PRIMARY KEY CHECK (id = 1),
    version integer NOT NULL
);
INSERT INTO minimal_kafka.schema_version (id, version) VALUES (1, 1)
    ON CONFLICT (id) DO NOTHING;
