# CLAUDE.md — QaaS.Framework.Protocols

## Purpose

Protocol abstractions and 15+ reference implementations covering
messaging, RDBMS, NoSQL, observability, and file-transfer back-ends.
Consumed by Runner (sessions/actions) and Mocker (servers + stub I/O).
Each protocol owns its clients. `IConnectable` provides explicit connect/disconnect for the reader and sender families. Runner disposes its Temporal transactor when the session ends.

## Key types / files

Abstractions (`Protocols/`):

- `IConnectable.cs` — `Connect()` / `Disconnect()`.
- `IReader.cs` — single-message consume with timeout.
- `ISender.cs` — single-message publish.
- `ITransactor.cs` — sync request → response.
- `IFetcher.cs` — historical / range collection.
- `IChunkReader.cs`, `IChunkSender.cs` — batch variants.

Implementations (`Protocols/`): `KafkaTopicProtocol`,
`RabbitMqProtocol`, `HttpProtocol`, `GrpcProtocol`, `TemporalProtocol`, `MsSqlProtocol`,
`PostgreSqlProtocol`, `OracleSqlProtocol`, `TrinoSqlProtocol`,
`RedisProtocol` / `RedisReaderProtocol`, `MongoDbProtocol`,
`ElasticProtocol`, `PrometheusProtocol`, `S3Protocol`, `SftpProtocol`,
`SocketProtocol`, `IbmMqProtocol`, plus `BaseSqlProtocol` shared base.

Factories (`Protocols/Factories/`): `ReaderFactory`, `SenderFactory`,
`TransactorFactory`, `FetcherFactory`. The transactor factory selects by the concrete configuration type.

Other: `ConfigurationObjects/`, `Extentions/`, `Utils/`.

## Conventions

- Each protocol implements only the abstraction(s) it can support.
- Connections are owned by the protocol instance and disposed at
  end-of-scope; `await using` for `IAsyncDisposable`.
- Use asynchronous SDK calls for Temporal starts and result polling. Bridge at `ITransactor.Transact`, the synchronous boundary shared by Runner transaction protocols.
- Validation is delegated to `Configurations` + DataAnnotations on the
  config DTOs; protocols don't re-validate YAML shapes.

## Forbidden

- Holding connections open across executions.
- Blocking an asynchronous call anywhere below the synchronous transactor entry point.
- `new HttpClient()` per call — use `IHttpClientFactory`.
- Tight coupling to specific YAML shapes inside protocol code.
- Implementing a second protocol selector alongside the existing typed factories.

## Tests

```bash
dotnet test QaaS.Framework.Protocols.Tests/QaaS.Framework.Protocols.Tests.csproj --nologo
```

For standalone activity lifecycle, payload, and timeout behavior, run `dotnet test QaaS.Framework.Protocols.Tests --filter FullyQualifiedName~TemporalProtocolTests` from the Framework solution root. See [protocol test guidance](../QaaS.Framework.Protocols.Tests/CLAUDE.md).
