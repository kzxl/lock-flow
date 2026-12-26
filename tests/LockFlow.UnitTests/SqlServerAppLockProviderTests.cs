using System.Data;
using LockFlow.Abstractions;
using LockFlow.SqlServer;
using LockFlow.UnitTests.Fakes;

namespace LockFlow.UnitTests;

public sealed class SqlServerAppLockSessionTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private static (FakeServer Server, SqlServerAppLockProvider Provider) Create()
    {
        var server = new FakeServer();
        return (server, new SqlServerAppLockProvider(server.Options));
    }

    [Fact]
    public async Task Acquire_UsesSessionOwnerAndKeepsDedicatedConnectionOpen()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireAsync("jobs:nightly", Lease, TimeSpan.FromSeconds(2));

        Assert.NotNull(handle);
        Assert.True(handle!.IsHeld);
        Assert.Equal(0, handle.FencingToken);
        ExecutedCommand command = Assert.Single(server.CommandsFor(SqlServerLockStatements.GetAppLock));
        Assert.Equal("Session", command["LockOwner"]);
        Assert.Equal("Exclusive", command["LockMode"]);
        Assert.Equal(2000, command["LockTimeout"]);
        Assert.Equal(ConnectionState.Open, Assert.Single(server.Connections).State);
        handle.Dispose();
    }

    [Fact]
    public async Task Contention_SecondCallerTimesOutWithNull()
    {
        var (server, provider) = Create();
        using IDistributedLockHandle? first = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        IDistributedLockHandle? second = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);

        Assert.NotNull(first);
        Assert.Null(second);
        FakeDbConnection loser = server.Connections[1];
        Assert.True(loser.IsDisposed);
    }

    [Fact]
    public async Task Release_AllowsNextCallerAndReturnsConnectionCleanly()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? first = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        await first!.ReleaseAsync();

        Assert.False(first.IsHeld);
        Assert.True(first.LostToken.IsCancellationRequested);
        Assert.True(server.Connections[0].IsDisposed);
        Assert.False(server.IsAppLockHeld("r"));

        using IDistributedLockHandle? second = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task SharedMode_AllowsConcurrentReadersButBlocksWriter()
    {
        var (_, provider) = Create();
        using IDistributedLockHandle? reader1 = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero, LockMode.Shared);
        using IDistributedLockHandle? reader2 = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero, LockMode.Shared);
        IDistributedLockHandle? writer = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero, LockMode.Exclusive);

        Assert.NotNull(reader1);
        Assert.NotNull(reader2);
        Assert.Null(writer);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-3)]
    [InlineData(-999)]
    public async Task NegativeReturnCodes_ThrowDescriptiveException(int code)
    {
        var (server, provider) = Create();
        server.Interceptor = c => c.Sql == SqlServerLockStatements.GetAppLock ? code : FakeServer.NotHandled;

        SqlServerAppLockException ex = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => provider.TryAcquireAsync("r", Lease, TimeSpan.Zero));

        Assert.Equal(code, ex.ReturnCode);
        Assert.Equal("r", ex.Resource);
        Assert.Contains(code.ToString(System.Globalization.CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
        Assert.True(server.Connections[0].IsDisposed);
    }

    [Fact]
    public async Task TimeoutReturnCode_ReturnsNull()
    {
        var (server, provider) = Create();
        server.Interceptor = c => c.Sql == SqlServerLockStatements.GetAppLock ? -1 : FakeServer.NotHandled;
        Assert.Null(await provider.TryAcquireAsync("r", Lease, TimeSpan.FromMilliseconds(10)));
    }

    [Fact]
    public async Task PositiveReturnCodeAfterWait_IsGranted()
    {
        var (server, provider) = Create();
        server.Interceptor = c => c.Sql == SqlServerLockStatements.GetAppLock ? 1 : FakeServer.NotHandled;
        IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", Lease, TimeSpan.FromSeconds(1));
        Assert.NotNull(handle);
    }

    [Fact]
    public async Task FailedReleaseReturnCode_InvalidatesConnectionInsteadOfPooling()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        server.Interceptor = c => c.Sql == SqlServerLockStatements.ReleaseAppLock ? -999 : FakeServer.NotHandled;

        await handle!.ReleaseAsync();

        FakeDbConnection connection = server.Connections[0];
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.True(connection.IsDisposed);
        Assert.False(handle.IsHeld);
        Assert.True(handle.LostToken.IsCancellationRequested);
        // Closing the session terminated the orphaned session lock.
        Assert.False(server.IsAppLockHeld("r"));
    }

    [Fact]
    public async Task ThrowingRelease_InvalidatesConnectionAndDoesNotThrow()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        server.Interceptor = c => c.Sql == SqlServerLockStatements.ReleaseAppLock ? throw new FakeSqlException(10054, "transport error") : FakeServer.NotHandled;

        await handle!.ReleaseAsync();

        Assert.True(server.Connections[0].IsDisposed);
        Assert.False(server.IsAppLockHeld("r"));
        server.Interceptor = null;
        using IDistributedLockHandle? next = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        Assert.NotNull(next);
        Assert.Equal(2, server.Connections.Count);
    }

    [Fact]
    public async Task ThrowingDispose_InvalidatesConnection()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        server.Interceptor = c => c.Sql == SqlServerLockStatements.ReleaseAppLock ? throw new FakeSqlException(233) : FakeServer.NotHandled;

        handle!.Dispose();

        Assert.True(server.Connections[0].IsDisposed);
        Assert.False(server.IsAppLockHeld("r"));
    }

    [Fact]
    public async Task ExceptionDuringAcquire_InvalidatesConnectionAndPropagates()
    {
        var (server, provider) = Create();
        server.Interceptor = c => c.Sql == SqlServerLockStatements.GetAppLock ? throw new FakeSqlException(-2, "timeout") : FakeServer.NotHandled;

        await Assert.ThrowsAsync<FakeSqlException>(() => provider.TryAcquireAsync("r", Lease, TimeSpan.Zero));
        Assert.True(server.Connections[0].IsDisposed);
    }

    [Fact]
    public async Task Release_IsIdempotent()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", Lease, TimeSpan.Zero);
        await handle!.ReleaseAsync();
        await handle.ReleaseAsync();
        handle.Dispose();
        Assert.Single(server.CommandsFor(SqlServerLockStatements.ReleaseAppLock));
    }

    [Fact]
    public async Task LongResourceName_IsHashedBeforeCallingSqlServer()
    {
        var (server, provider) = Create();
        string resource = "tenant:" + new string('x', 400);
        using IDistributedLockHandle? handle = await provider.TryAcquireAsync(resource, Lease, TimeSpan.Zero);

        Assert.NotNull(handle);
        Assert.Equal(resource, handle!.Resource);
        string sent = (string)Assert.Single(server.CommandsFor(SqlServerLockStatements.GetAppLock))["Resource"]!;
        Assert.Equal(LockResourceName.Normalize(resource), sent);
        Assert.True(sent.Length <= 255);
    }

    [Fact]
    public async Task CommandTimeout_IncludesWaitTimeout()
    {
        var (server, provider) = Create();
        using IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", Lease, TimeSpan.FromSeconds(12));
        Assert.Equal(42, Assert.Single(server.CommandsFor(SqlServerLockStatements.GetAppLock)).CommandTimeout);
    }

    [Fact]
    public async Task OpenFailure_PropagatesWithoutLeakingConnection()
    {
        var (server, provider) = Create();
        server.FailNextOpen = true;
        await Assert.ThrowsAsync<FakeSqlException>(() => provider.TryAcquireAsync("r", Lease, TimeSpan.Zero));
        Assert.True(server.Connections[0].IsDisposed);
    }
}

public sealed class SqlServerAppLockTransactionTests
{
    private static (FakeServer Server, SqlServerAppLockProvider Provider, FakeDbConnection Connection, FakeDbTransaction Transaction) Create()
    {
        var server = new FakeServer();
        var connection = (FakeDbConnection)server.CreateConnection();
        connection.Open();
        var transaction = (FakeDbTransaction)connection.BeginTransaction();
        return (server, new SqlServerAppLockProvider(server.Options), connection, transaction);
    }

    [Fact]
    public async Task Acquire_UsesTransactionOwnerAndCallerTransaction()
    {
        var (server, provider, connection, transaction) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero);

        Assert.NotNull(handle);
        ExecutedCommand command = Assert.Single(server.CommandsFor(SqlServerLockStatements.GetAppLock));
        Assert.Equal("Transaction", command["LockOwner"]);
        Assert.Same(transaction, command.Transaction);
        Assert.Same(connection, command.Connection);
    }

    [Fact]
    public async Task NeverCommitsRollsBackClosesOrDisposesCallerObjects()
    {
        var (_, provider, connection, transaction) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero);
        await handle!.ReleaseAsync();
        handle.Dispose();

        Assert.Equal(0, transaction.CommitCount);
        Assert.Equal(0, transaction.RollbackCount);
        Assert.False(transaction.IsDisposed);
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(0, connection.CloseCount);
        Assert.False(connection.IsDisposed);
    }

    [Fact]
    public async Task Dispose_DoesNotTouchDatabase()
    {
        var (server, provider, connection, transaction) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero);
        handle!.Dispose();

        Assert.Empty(server.CommandsFor(SqlServerLockStatements.ReleaseAppLock));
        Assert.True(server.IsAppLockHeld("r"));
        Assert.False(handle.IsHeld);
    }

    [Fact]
    public async Task CallerCommit_ReleasesLockForOtherTransactions()
    {
        var (server, provider, connection, transaction) = Create();
        await provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero);

        var otherConnection = (FakeDbConnection)server.CreateConnection();
        otherConnection.Open();
        var otherTransaction = (FakeDbTransaction)otherConnection.BeginTransaction();
        Assert.Null(await provider.TryAcquireInTransactionAsync("r", otherConnection, otherTransaction, TimeSpan.Zero));

        transaction.Commit();
        Assert.NotNull(await provider.TryAcquireInTransactionAsync("r", otherConnection, otherTransaction, TimeSpan.Zero));
    }

    [Fact]
    public async Task ExplicitRelease_UsesCallerTransaction()
    {
        var (server, provider, connection, transaction) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero);
        await handle!.ReleaseAsync();

        ExecutedCommand release = Assert.Single(server.CommandsFor(SqlServerLockStatements.ReleaseAppLock));
        Assert.Equal("Transaction", release["LockOwner"]);
        Assert.Same(transaction, release.Transaction);
        Assert.False(server.IsAppLockHeld("r"));
    }

    [Fact]
    public async Task ReleaseAfterCommit_SkipsDatabase()
    {
        var (server, provider, connection, transaction) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero);
        transaction.Commit();
        await handle!.ReleaseAsync();
        Assert.Empty(server.CommandsFor(SqlServerLockStatements.ReleaseAppLock));
    }

    [Fact]
    public async Task NegativeReturnCode_ThrowsAndLeavesCallerObjectsUntouched()
    {
        var (server, provider, connection, transaction) = Create();
        server.Interceptor = c => c.Sql == SqlServerLockStatements.GetAppLock ? -3 : FakeServer.NotHandled;

        SqlServerAppLockException ex = await Assert.ThrowsAsync<SqlServerAppLockException>(
            () => provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero));

        Assert.Equal(-3, ex.ReturnCode);
        Assert.Contains("deadlock", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, transaction.RollbackCount);
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task ClosedConnection_IsRejected()
    {
        var server = new FakeServer();
        var provider = new SqlServerAppLockProvider(server.Options);
        var connection = (FakeDbConnection)server.CreateConnection();
        connection.Open();
        var transaction = (FakeDbTransaction)connection.BeginTransaction();
        connection.Close();

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.TryAcquireInTransactionAsync("r", connection, transaction, TimeSpan.Zero));
        Assert.Equal(1, connection.OpenCount);
    }

    [Fact]
    public async Task MismatchedTransaction_IsRejected()
    {
        var (server, provider, _, transaction) = Create();
        var other = (FakeDbConnection)server.CreateConnection();
        other.Open();
        await Assert.ThrowsAsync<ArgumentException>(() => provider.TryAcquireInTransactionAsync("r", other, transaction, TimeSpan.Zero));
    }
}
