# LockFlow

[![CI](https://github.com/kzxl/lock-flow/actions/workflows/ci.yml/badge.svg)](https://github.com/kzxl/lock-flow/actions/workflows/ci.yml)
[![Release](https://github.com/kzxl/lock-flow/actions/workflows/release.yml/badge.svg)](https://github.com/kzxl/lock-flow/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-netstandard2.0%20%7C%20net8.0%20%7C%20net9.0-512BD4.svg)](#compatibility)

Distributed locking, monotonic fencing tokens, leader election, and atomic sequence generation for .NET and SQL Server 2012+.

## Compatibility

| Package | Target frameworks | Dependencies | Notes |
| :--- | :--- | :--- | :--- |
| `LockFlow.Abstractions` | `netstandard2.0` | None (0 deps) | Contracts for locks, fencing tokens, leader election, and sequences. |
| `LockFlow.Core` | `netstandard2.0`; `net8.0`; `net9.0` | `LockFlow.Abstractions` | In-memory providers, `SequenceTemplate`, `LeaderElector`, `LockDiagnostics` (`net8.0+`). |
| `LockFlow.SqlServer` | `netstandard2.0`; `net8.0`; `net9.0` | `LockFlow.Core`, `Dapper`, `Microsoft.Data.SqlClient` | SQL Server 2012+ `sp_getapplock`, lease-table fencing locks, atomic sequence counter table. |
| `LockFlow.Hosting` | `net8.0`; `net9.0` | `LockFlow.Core`, `Microsoft.Extensions.*` | `AddLockFlow()`, `LockFlowBuilder`, `LeaderHostedService`, `LockHealthCheck`. |

## Quickstart

### 1. Distributed lock with fencing token

```csharp
var locks = new SqlServerLeaseLockProvider(new SqlServerLockOptions
{
    ConnectionString = connectionString,
    SchemaName = "dbo",
    TablePrefix = "App_"
});
await locks.EnsureSchemaAsync();

using var handle = await locks.TryAcquireAsync("batch:nightly-sync", TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
if (handle is not null)
{
    // Pass handle.FencingToken to downstream writes to guard against split-brain.
    await DoWorkAsync(handle.FencingToken, handle.LostToken);
}
```

### 2. SQL Server `sp_getapplock` (Session or Transaction mode)

```csharp
var appLocks = new SqlServerAppLockProvider(options);

// Transaction mode: borrows caller's connection/transaction and never commits/disposes them.
using var txLock = await appLocks.TryAcquireInTransactionAsync(
    "stock:item-42", connection, transaction, TimeSpan.FromSeconds(5));
```

Session-mode locks open a dedicated connection and automatically clear/invalidate the physical connection if `sp_releaseapplock` fails, preventing connection pool contamination.

### 3. Atomic document/code sequences

```csharp
var seq = new SqlServerSequenceGenerator(options);
await seq.EnsureSchemaAsync();

var allocation = await seq.NextAsync(new SequenceOptions
{
    Name = "invoice",
    Scope = "tenant-a",
    Prefix = "INV",
    Template = "{PREFIX}-{YYYY}{MM}-{SEQ:4}",
    ResetPolicy = SequenceResetPolicy.Monthly
});
// allocation.Formatted -> "INV-202612-0001"
```

### 4. Generic Host DI & Leader Election

```csharp
builder.Services.AddLockFlow(flow => flow
    .UseSqlServer(connectionString, SqlServerLockStrategy.Lease)
    .EnsureSchemaOnStartup()
    .AddLeaderElector("scheduler:primary", async (ct, fencingToken) =>
    {
        await RunLeaderLoopAsync(fencingToken, ct);
    }));
```

## Architecture

See [docs/architecture.md](docs/architecture.md) for sequence/lock state diagrams, `sp_getapplock` pool-safety guarantees, and SQL Server 2012+ invariants.

## Building from source

```bash
dotnet restore LockFlow.slnx
dotnet build LockFlow.slnx -c Release --no-restore
dotnet test LockFlow.slnx -c Release --no-build --verbosity minimal
dotnet pack LockFlow.slnx -c Release --no-build -o artifacts/packages
```

## License

[MIT](LICENSE) © 2026 kzxl
