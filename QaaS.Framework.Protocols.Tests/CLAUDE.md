# CLAUDE.md — QaaS.Framework.Protocols.Tests

## Purpose

Test project for `QaaS.Framework.Protocols`. Covers factory selection,
`IConnectable` lifecycle, and a representative subset of round-trips
across the protocol abstractions. [TemporalProtocolTests](ProtocolsTests/TemporalProtocolTests.cs) exercises the production adapter with SDK client doubles and real payload conversion. SQL Server and PostGIS fixtures run when their test connection strings are supplied.

## Layout

- `ProtocolsTests/` — per-protocol fixtures (factory, connect/disconnect,
  read/send/transact/fetch as applicable).
- `TimeZoneInfoResolverTests.cs` — covers the
  `QaaS.Framework.Infrastructure` resolver from a downstream consumer
  perspective (Infrastructure has no own test project today).
- `GlobalUsings.cs` — `global using NUnit.Framework;` plus a shared
  `Globals.Logger` Serilog sink writing to NUnit output.
- `TestResults/` — generated; ignored.

## Conventions

- **NUnit 4** + **Moq**. Constraint-model `Assert.That(...)`.
- External transports are mocked at the client-library level (Moq for
  abstractions, fakes for raw clients). Keep the default test run independent of external services.
- Each test owns its `IConnectable` instance; teardown disposes it.
- Factory selection tests assert on the concrete returned type per
  `SerializationType` and per protocol config.
- Use `Globals.Logger` for the `Context` logger — keeps NUnit output
  searchable.

## Forbidden

- Reaching out to external services in default test runs. Live database fixtures require explicit test connection settings.
- Leaking connections across tests.
- Asserting on protocol-internal field state via reflection — drive
  through the public abstractions.
- Suppressing flaky tests with `[Retry]` / `[Explicit]` instead of
  fixing the race.

## Run

```bash
dotnet test QaaS.Framework.Protocols.Tests/QaaS.Framework.Protocols.Tests.csproj --nologo
```
