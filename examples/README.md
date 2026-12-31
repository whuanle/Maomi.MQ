# Maomi.MQ Examples (Refactored)

This folder contains the rebuilt sample projects for `Maomi.MQ`.

## Structure

- `00-ScenarioHub/Maomi.MQ.Examples.ScenarioHub.Api` (**recommended**)
  - One project with multiple controllers and runtime status APIs.
  - Covers quickstart/eventbus/dynamic/retry-deadletter/protobuf/batch scenarios.
  - Best choice for API-triggered end-to-end verification.
- `01-QuickStart/Maomi.MQ.Examples.QuickStart.Api`
  - Minimal API + `IMessagePublisher.AutoPublishAsync` + fixed consumer.
- `02-EventBus/Maomi.MQ.Examples.EventBus.Api`
  - EventBus middleware + ordered handlers (`[EventOrder]`).
- `03-DynamicConsumer/Maomi.MQ.Examples.DynamicConsumer.Api`
  - Start/stop dynamic consumers at runtime via `IDynamicConsumer`.
- `04-RetryDeadLetter/Maomi.MQ.Examples.RetryDeadLetter.Api`
  - Retry + fallback + explicit dead-letter forwarding sample.
- `05-ProtobufWorker/Maomi.MQ.Examples.Protobuf.Worker`
  - `protobuf-net` serializer sample with producer + consumer.
- `06-BatchPublisher/Maomi.MQ.Examples.BatchPublisher.Worker`
  - New batch publishing worker sample (high-frequency producer scenario).
- `07-Transaction/Maomi.MQ.Examples.Transaction.Api`
  - Outbox + inbox barrier sample based on `Maomi.MQ.Transaction`.
  - Includes API controller for manual outbox registration in DB transaction, then publish after commit.
- `07-Transaction/Maomi.MQ.Examples.Transaction.EFCore.Api`
  - On `net11.0`, use PostgreSQL with EF Core 11. Set `ConnectionStrings__TransactionPostgres` or `MQ_TRANSACTION_POSTGRES` to your connection string.
  - On `net9.0`, use MySQL with Pomelo and set `ConnectionStrings__TransactionDb`.
- `08-LoadTest/Maomi.MQ.Examples.LoadTest.Api`
  - Pressure test API sample with one publish endpoint.
  - `QueueNo` selects target queue (1=json, 2=protobuf-net, 3=messagepack, 4=raw-binary).
  - Sends 1,000,000 messages in a loop by default.

- [09-Kafka](09-Kafka/Maomi.MQ.Examples.Kafka.Worker/Program.cs) sends 300 log records and consumes batches across partitions. Set `MAOMI_KAFKA_BOOTSTRAP_SERVERS` and `MAOMI_KAFKA_TOPIC` to an existing test topic.
- [10-Pulsar](10-Pulsar/Program.cs) sends three state changes per order for four orders. Four KeyShared workers preserve per-key processing order and acknowledge each delivery. Set `MAOMI_PULSAR_URL` and `MAOMI_PULSAR_TOPIC` for a test instance.
- [11-PulsarTransaction](11-PulsarTransaction/Program.cs) commits one PostgreSQL order and its outbox row, consumes the event with KeyShared, and checks the order counter. Set `MAOMI_PULSAR_TX_POSTGRES` to a dedicated writable test database and use a dedicated persistent topic. The sample creates and retains its tables and subscription.

## Run a streaming worker

Run one command with its corresponding broker available. Each worker keeps consuming until Ctrl+C.

```powershell
dotnet run --project examples/09-Kafka/Maomi.MQ.Examples.Kafka.Worker -f net10.0
dotnet run --project examples/10-Pulsar -f net10.0
dotnet run --project examples/11-PulsarTransaction -f net10.0
```

## Run the RabbitMQ examples

1. Ensure RabbitMQ is available.
2. Set env var (optional): `RABBITMQ=127.0.0.1`
3. Build all samples:

```bash
dotnet build examples/Maomi.MQ.Examples.sln
```

4. Run one sample:

```bash
dotnet run -f net11.0 --project examples/00-ScenarioHub/Maomi.MQ.Examples.ScenarioHub.Api
```

## ScenarioHub APIs

- Status and health
  - `GET /api/scenario/status`
  - `POST /api/scenario/status/reset`
- QuickStart
  - `POST /api/scenario/quickstart/publish`
- EventBus
  - `POST /api/scenario/eventbus/publish`
- Broadcast
  - `POST /api/scenario/broadcast/publish`
- Dynamic consumer
  - `POST /api/scenario/dynamic/start`
  - `DELETE /api/scenario/dynamic/stop/{queue}`
  - `POST /api/scenario/dynamic/publish`
- Retry + dead letter
  - `POST /api/scenario/retry/publish`
- Protobuf
  - `POST /api/scenario/protobuf/publish`
- Batch publisher
  - `POST /api/scenario/batch/publish-once`
  - `POST /api/scenario/batch/worker/start`
  - `POST /api/scenario/batch/worker/stop`

## Transaction APIs

- Register outbox row in DB transaction, commit, then publish message
  - `POST /api/transaction/publish`
- Query business table rows
  - `GET /api/transaction/orders?take=20`
- Query service status
  - `GET /api/transaction/status`

## LoadTest APIs

- Queue-based pressure publish
  - `POST /api/loadtest/publish`

## Notes

- Sample project names are unified under `Maomi.MQ.Examples.*`.
- Each sample targets `net11.0` and its original framework. Build with the .NET 11 SDK and select the framework with `-f` when running a sample.
- Scalar API reference is enabled for API samples in Development environment.
