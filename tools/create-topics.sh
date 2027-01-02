#!/bin/bash

echo "Waiting for Redpanda..."

until rpk cluster info --brokers redpanda:9092 > /dev/null 2>&1; do
  sleep 2
done

echo "Creating topics..."

topics=(
  # Examples: basic, retry and claim check
  "my-topic"
  "other-topic"
  "retry"
  "retry-dlq"
  "upload-file"

  # Examples: movies, branched by genre (topic names are case-sensitive)
  "movies"
  "Comedy-movies"
  "Horror-movies"
  "Thriller-movies"
  "comedy-movies"
  "drama-movies"
  "fantasy-movies"
  "horror-movies"
  "thriller-movies"
  "unknown-movies"

  # Examples: streams
  "orders"
  "payments"
  "payed-orders"
  "low-risk-orders"
  "medium-risk-orders"
  "high-risk-orders"

  # Examples: user aggregate
  "user-events"
  "users"
  "user-errors"

  # PostgreSQLExample
  "postgres-counter-events"
  "postgres-counter-states"
  "postgres-counter-errors"

  # KafkaAdventure (suffixed with the environment name)
  "game-commands-development"
  "game-echo-development"
  "game-go-development"
  "game-help-development"
  "game-inventory-development"
  "game-locations-development"
  "game-look-development"
  "game-player-location-development"
  "game-player-position-development"
  "game-response-development"
)

for topic in "${topics[@]}"; do
  rpk topic create "$topic" --brokers redpanda:9092 || true
done

rpk topic create "game-world-development" --partitions 1 --brokers redpanda:9092 || true

echo "Done"