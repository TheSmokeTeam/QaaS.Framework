# project_specs.md — QaaS.Framework.Protocols

Protocol abstractions and 15+ reference implementations. Consumed by
Runner (sessions/actions) and Mocker (servers and stub I/O).

## Abstractions

- `IConnectable` — `Connect()` / `Disconnect()`.
- `IReader` — single-message consume with timeout.
- `ISender` — single-message publish.
- `ITransactor` — sync request → response.
- `IFetcher` — historical / range collection.
- `IChunkReader`, `IChunkSender` — batch variants.

## Implementations

`Kafka`, `RabbitMq`, `Http`, `Grpc`, `Temporal`, `MsSql`, `PostgreSql`, `Oracle`,
`Trino`, `Redis`, `MongoDb`, `Elastic`, `Prometheus`, `S3`, `Sftp`,
`Socket`, `IbmMq`, plus the `Mocker` proxy that the Runner uses to talk
to a paired mocker control plane.

## Factories

`ReaderFactory`, `SenderFactory`, `TransactorFactory`, `FetcherFactory`,
chunk variants. `TransactorFactory` selects HTTP, gRPC or Temporal from the concrete `ITransactorConfig` type.

## Forbidden in this project

- Tight coupling to specific YAML shapes — let Configurations + DataAnnotations
  do the validation.
- Holding clients across executions. A Temporal transactor shares its clients across one action and releases its owned S3 client on disposal.
- Blocking inside the asynchronous Temporal implementation. The single synchronous boundary is the existing `ITransactor.Transact` entry point.

## Tests

`QaaS.Framework.Protocols.Tests` covers factory selection, lifecycle, and protocol round trips. Its [Temporal fixture](../QaaS.Framework.Protocols.Tests/ProtocolsTests/TemporalProtocolTests.cs) covers argument and result types, correlation, signing configuration, and local and remote failures.
