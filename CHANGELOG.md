# Changelog

All notable changes to this project are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.1.0] - 2026-12-26

Initial public release.

### Added

- `LockFlow.Abstractions` (`netstandard2.0`, zero dependencies): `IDistributedLockProvider`, `IDistributedLockHandle` (fencing token + `LostToken`), `LockMode`, `ILeaderElector`, `ISequenceGenerator`, `SequenceOptions`, `SequenceResetPolicy`, `SequenceAllocation`.
- `LockFlow.Core` (`netstandard2.0`; `net8.0`; `net9.0`): `InMemoryDistributedLockProvider`, `InMemorySequenceGenerator`, `SequenceTemplate`, `LeaderElector`, `LockDiagnostics` (`ActivitySource`/`Meter` named `"LockFlow"` on `net8.0+`).
- `LockFlow.SqlServer` (`netstandard2.0`; `net8.0`; `net9.0`): SQL Server 2012+ `SqlServerAppLockProvider` (session & transaction modes with pool-contamination protection and resource name SHA-256 hashing >255 chars), `SqlServerLeaseLockProvider` (monotonic `BIGINT` fencing tokens + renewal), `SqlServerSequenceGenerator` (atomic counter table with `UPDLOCK, HOLDLOCK`), `SqlServerLockStatements`, `SqlIdentifier`.
- `LockFlow.Hosting` (`net8.0`; `net9.0`): `AddLockFlow()`, `LockFlowBuilder`, `LeaderHostedService`, `LockHealthCheck`.
- Offline deterministic unit test suite (`LockFlow.UnitTests`), runnable `LockFlow.Sample`, MIT license, CPM, SourceLink `.snupkg`, and GitHub Actions CI/release workflows.
