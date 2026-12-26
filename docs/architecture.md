# LockFlow Architecture

LockFlow provides three orthogonal concurrency primitives for .NET and SQL Server 2012+: distributed locks (`sp_getapplock` and lease-table with fencing tokens), cluster leader election, and atomic sequence generation.

## 1. Lease-table lock lifecycle

```mermaid
sequenceDiagram
    participant NodeA as Node A
    participant DB as SQL Server (LockLeases)
    participant NodeB as Node B

    NodeA->>DB: UPDATE/INSERT with UPDLOCK, HOLDLOCK
    DB-->>NodeA: Granted (FencingToken = 1, ExpiresUtc = T+30s)
    NodeB->>DB: TryAcquire (same resource)
    DB-->>NodeB: Not expired -> null
    loop Every LeaseDuration / 3
        NodeA->>DB: Renew (WHERE Resource, OwnerId, FencingToken=1, ExpiresUtc > now)
        DB-->>NodeA: Extended (ExpiresUtc = T'+30s)
    end
    NodeA->>DB: Release (DELETE/expire where OwnerId & FencingToken=1)
    NodeB->>DB: TryAcquire
    DB-->>NodeB: Granted (FencingToken = 2)
```

## 2. `sp_getapplock` safety invariants

- **Session mode:** opens a dedicated connection kept alive for the handle's lifetime. If `sp_getapplock` throws (e.g., timeout/cancellation) or `sp_releaseapplock` fails, the physical connection is invalidated and cleared from the pool so no leaked lock contaminates pooled connections.
- **Transaction mode:** borrows the caller's `IDbConnection` and `IDbTransaction` without ever committing, rolling back, closing, or disposing them.
- **Resource names > 255 chars:** deterministically hashed with SHA-256 (`lockflow:sha256:<64-hex>`) to fit SQL Server's 255-character limit.

## 3. Atomic sequence generation

Each `(Name, Scope, Period)` bucket maps to a single counter row in `LockSequences`. Increments execute via `UPDATE ... WITH (UPDLOCK, HOLDLOCK)` falling back to `INSERT` with duplicate-key (`2627`/`2601`) retry — eliminating `MAX(Code)` table scans and race conditions.

## 4. SQL Server 2012+ compliance

All DDL/DML exposed by `SqlServerLockStatements` avoids SQL Server 2016+ syntax (`CREATE OR ALTER`, `TRIM(`, `STRING_AGG`, `OPENJSON`, `DROP TABLE IF EXISTS`).
