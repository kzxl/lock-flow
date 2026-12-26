using LockFlow.Abstractions;
using LockFlow.SqlServer;
using LockFlow.UnitTests.Fakes;

namespace LockFlow.UnitTests;

public sealed class SqlServerLeaseLockProviderTests
{
    // Long lease so the background renewal loop never interferes unless a test wants it to.
    private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(10);

    private static (FakeServer Server, SqlServerLeaseLockProvider Provider) Create()
    {
        var server = new FakeServer();
        return (server, new SqlServerLeaseLockProvider(server.Options));
    }

    [Fact]
    public async Task Acquire_ReturnsHandleWithFirstFencingToken()
    {
        var (server, provider) = Create();
        using IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);

        Assert.NotNull(handle);
        Assert.Equal(1, handle!.FencingToken);
        Assert.True(handle.IsHeld);
        Assert.Equal(handle.OwnerId, server.LeaseOwner("r"));
        ExecutedCommand command = Assert.Single(server.CommandsFor(server.Statements.AcquireLease));
        Assert.Equal(600000, command["LeaseMilliseconds"]);
    }

    [Fact]
    public async Task Contention_SecondOwnerIsRejected()
    {
        var (_, provider) = Create();
        using IDistributedLockHandle? first = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);
        IDistributedLockHandle? second = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);

        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public async Task ConcurrentAcquire_GrantsExactlyOneOwner()
    {
        var (_, provider) = Create();
        IDistributedLockHandle?[] results = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => Task.Run(() => provider.TryAcquireAsync("hot", LongLease, TimeSpan.Zero))));

        IDistributedLockHandle winner = Assert.Single(results, r => r is not null)!;
        Assert.Equal(1, winner.FencingToken);
        winner.Dispose();
    }

    [Fact]
    public async Task FencingToken_IsMonotonicAcrossAcquireReleaseCycles()
    {
        var (server, provider) = Create();
        var tokens = new List<long>();
        for (int i = 0; i < 5; i++)
        {
            IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);
            tokens.Add(handle!.FencingToken);
            await handle.ReleaseAsync();
        }

        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, tokens);
        Assert.Equal(5, server.LeaseToken("r"));
        Assert.Null(server.LeaseOwner("r"));
    }

    [Fact]
    public async Task ExpiredLease_CanBeTakenOverWithHigherToken()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? stale = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);
        server.Clock.Advance(LongLease + TimeSpan.FromSeconds(1));

        using IDistributedLockHandle? fresh = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);

        Assert.NotNull(fresh);
        Assert.True(fresh!.FencingToken > stale!.FencingToken);
        Assert.False(stale.IsHeld);
        // The stale owner's release must not clear the new owner's lease.
        await stale.ReleaseAsync();
        Assert.Equal(fresh.OwnerId, server.LeaseOwner("r"));
    }

    [Fact]
    public async Task Renew_ExtendsLocalExpiry()
    {
        var (server, provider) = Create();
        var handle = (SqlServerLeaseLockHandle)(await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero))!;
        DateTime before = handle.LeaseExpiresAtUtc;
        server.Clock.Advance(TimeSpan.FromMinutes(1));

        Assert.True(await handle.RenewAsync());
        Assert.Equal(before + TimeSpan.FromMinutes(1), handle.LeaseExpiresAtUtc);
        handle.Dispose();
    }

    [Fact]
    public async Task Renew_AfterOwnershipLost_ReturnsFalseAndCancelsLostToken()
    {
        var (server, provider) = Create();
        var handle = (SqlServerLeaseLockHandle)(await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero))!;
        server.StealLease("r", "intruder");

        Assert.False(await handle.RenewAsync());
        Assert.True(handle.LostToken.IsCancellationRequested);
        Assert.False(handle.IsHeld);
        handle.Dispose();
        Assert.Equal("intruder", server.LeaseOwner("r"));
    }

    [Fact]
    public async Task BackgroundRenewal_CancelsLostTokenWhenLeaseStolen()
    {
        var (server, provider) = Create();
        using IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", TimeSpan.FromMilliseconds(60), TimeSpan.Zero);
        server.StealLease("r", "intruder");

        await TestHelpers.WaitForCancellation(handle!.LostToken);
        Assert.False(handle.IsHeld);
    }

    [Fact]
    public async Task BackgroundRenewal_KeepsLeaseAliveWhileHealthy()
    {
        var (server, provider) = Create();
        using IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", TimeSpan.FromMilliseconds(60), TimeSpan.Zero);

        // Wait for at least two successful renewals.
        await WaitUntil(() => server.CommandsFor(server.Statements.RenewLease).Count >= 2);
        Assert.False(handle!.LostToken.IsCancellationRequested);
        Assert.True(handle.IsHeld);
    }

    [Fact]
    public async Task BackgroundRenewal_TransientFailuresPastExpiry_MarkLeaseLost()
    {
        var (server, provider) = Create();
        server.Interceptor = c => c.Sql == server.Statements.RenewLease ? throw new FakeSqlException(10054, "transport") : FakeServer.NotHandled;
        using IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", TimeSpan.FromMilliseconds(60), TimeSpan.Zero);
        server.Clock.Advance(TimeSpan.FromSeconds(1));

        await TestHelpers.WaitForCancellation(handle!.LostToken);
        Assert.False(handle.IsHeld);
    }

    [Fact]
    public async Task Release_StopsRenewalAndCancelsLostToken()
    {
        var (server, provider) = Create();
        var handle = (SqlServerLeaseLockHandle)(await provider.TryAcquireAsync("r", TimeSpan.FromMilliseconds(60), TimeSpan.Zero))!;
        await handle.ReleaseAsync();
        await handle.RenewalTask.WithTimeout();

        Assert.True(handle.LostToken.IsCancellationRequested);
        Assert.False(await handle.RenewAsync());
        Assert.Null(server.LeaseOwner("r"));
        Assert.Single(server.CommandsFor(server.Statements.ReleaseLease));
    }

    [Fact]
    public async Task WaitTimeout_PollsUntilLeaseIsReleased()
    {
        var (_, provider) = Create();
        IDistributedLockHandle? first = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);
        Task<IDistributedLockHandle?> waiter = provider.TryAcquireAsync("r", LongLease, TimeSpan.FromSeconds(30));
        await first!.ReleaseAsync();

        using IDistributedLockHandle? second = await waiter.WithTimeout();
        Assert.NotNull(second);
        Assert.Equal(2, second!.FencingToken);
    }

    [Fact]
    public async Task SharedMode_IsNotSupported()
    {
        var (_, provider) = Create();
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero, LockMode.Shared));
    }

    [Fact]
    public async Task InvalidLeaseDuration_IsRejected()
    {
        var (_, provider) = Create();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => provider.TryAcquireAsync("r", TimeSpan.Zero, TimeSpan.Zero));
    }

    [Fact]
    public async Task LongResourceName_IsHashedInLeaseTable()
    {
        var (server, provider) = Create();
        string resource = new string('q', 500);
        using var handle = (SqlServerLeaseLockHandle)(await provider.TryAcquireAsync(resource, LongLease, TimeSpan.Zero))!;

        Assert.Equal(resource, handle.Resource);
        Assert.Equal(LockResourceName.Normalize(resource), handle.StoredResource);
        Assert.Equal(1, server.LeaseToken(handle.StoredResource));
    }

    [Fact]
    public async Task EnsureSchema_ExecutesSchemaAndLeaseTableDdl()
    {
        var (server, provider) = Create();
        await provider.EnsureSchemaAsync();

        Assert.Equal(new[] { server.Statements.EnsureSchema, server.Statements.EnsureLeaseTable }, server.Commands.Select(c => c.Sql));
        Assert.All(server.Connections, c => Assert.True(c.IsDisposed));
    }

    [Fact]
    public async Task EveryOperation_ReturnsConnectionsToPool()
    {
        var (server, provider) = Create();
        IDistributedLockHandle? handle = await provider.TryAcquireAsync("r", LongLease, TimeSpan.Zero);
        await ((SqlServerLeaseLockHandle)handle!).RenewAsync();
        await handle.ReleaseAsync();

        Assert.Equal(3, server.Connections.Count);
        Assert.All(server.Connections, c => Assert.True(c.IsDisposed));
    }

    [Fact]
    public void RenewalInterval_IsOneThirdOfLeaseWithFloor()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), SqlServerLeaseLockProvider.ComputeRenewalInterval(TimeSpan.FromSeconds(30)));
        Assert.Equal(TimeSpan.FromMilliseconds(10), SqlServerLeaseLockProvider.ComputeRenewalInterval(TimeSpan.FromMilliseconds(3)));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TestHelpers.Generous;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(10);
        }
    }
}
