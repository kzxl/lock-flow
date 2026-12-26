using LockFlow.Abstractions;
using LockFlow.Core;
using LockFlow.Hosting;
using LockFlow.SqlServer;
using LockFlow.UnitTests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace LockFlow.UnitTests;

public sealed class LeaderElectionTests
{
    private static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task OnlyOneElectorBecomesLeader_AndFailoverRaisesFencingToken()
    {
        var provider = new InMemoryDistributedLockProvider();
        var a = new LeaderElector(provider, "leader", TimeSpan.FromSeconds(30), Retry);
        var b = new LeaderElector(provider, "leader", TimeSpan.FromSeconds(30), Retry);
        var aLeader = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLeader = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopA = new CancellationTokenSource();
        using var stopB = new CancellationTokenSource();

        Task runA = a.RunAsync(async (ct, token) => { aLeader.TrySetResult(token); await Task.Delay(Timeout.Infinite, ct); }, stopA.Token);
        long aToken = await aLeader.Task.WithTimeout();
        Task runB = b.RunAsync(async (ct, token) => { bLeader.TrySetResult(token); await Task.Delay(Timeout.Infinite, ct); }, stopB.Token);

        await Task.Delay(100);
        Assert.True(a.IsLeader);
        Assert.False(b.IsLeader);
        Assert.False(bLeader.Task.IsCompleted);

        stopA.Cancel();
        await IgnoreCancellation(runA);
        long bToken = await bLeader.Task.WithTimeout();

        Assert.False(a.IsLeader);
        Assert.True(bToken > aToken);
        Assert.Equal(bToken, b.FencingToken);

        stopB.Cancel();
        await IgnoreCancellation(runB);
    }

    [Fact]
    public async Task LeaseProvider_LeaderLosesLeadershipWhenLeaseStolen()
    {
        var server = new FakeServer();
        var provider = new SqlServerLeaseLockProvider(server.Options);
        var elector = new LeaderElector(provider, "leader", TimeSpan.FromMilliseconds(60), Retry);
        var lost = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var became = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();

        Task run = elector.RunAsync(
            async (ct, token) =>
            {
                became.TrySetResult(token);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { lost.TrySetResult(token); }
            },
            stop.Token);

        long token = await became.Task.WithTimeout();
        Assert.Equal(1, token);
        server.StealLease("leader", "other-node");

        Assert.Equal(1, await lost.Task.WithTimeout());
        stop.Cancel();
        await IgnoreCancellation(run);
        Assert.False(elector.IsLeader);
        Assert.Equal(0, elector.FencingToken);
    }

    [Fact]
    public async Task LeaseProvider_FailoverAfterExpiryIssuesHigherToken()
    {
        var server = new FakeServer();
        var provider = new SqlServerLeaseLockProvider(server.Options);
        IDistributedLockHandle? crashedLeader = await provider.TryAcquireAsync("leader", TimeSpan.FromMinutes(1), TimeSpan.Zero);
        var elector = new LeaderElector(provider, "leader", TimeSpan.FromMinutes(1), Retry);
        var became = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();

        Task run = elector.RunAsync(async (ct, token) => { became.TrySetResult(token); await Task.Delay(Timeout.Infinite, ct); }, stop.Token);
        await Task.Delay(100);
        Assert.False(became.Task.IsCompleted);

        server.Clock.Advance(TimeSpan.FromMinutes(2));
        long token = await became.Task.WithTimeout();

        Assert.True(token > crashedLeader!.FencingToken);
        stop.Cancel();
        await IgnoreCancellation(run);
        crashedLeader.Dispose();
    }

    internal static async Task IgnoreCancellation(Task task)
    {
        try
        {
            await task.WithTimeout();
        }
        catch (OperationCanceledException)
        {
        }
    }
}

public sealed class HostingTests
{
    [Fact]
    public void UseInMemory_RegistersProviderSequenceAndHealthCheck()
    {
        using ServiceProvider sp = new ServiceCollection().AddLockFlow(b => b.UseInMemory()).BuildServiceProvider();

        Assert.IsType<InMemoryDistributedLockProvider>(sp.GetRequiredService<IDistributedLockProvider>());
        Assert.IsType<InMemorySequenceGenerator>(sp.GetRequiredService<ISequenceGenerator>());
        Assert.NotNull(sp.GetRequiredService<LockHealthCheck>());
    }

    [Fact]
    public void UseSqlServer_DefaultsToLeaseProvider()
    {
        var server = new FakeServer();
        using ServiceProvider sp = new ServiceCollection()
            .AddLockFlow(b => b.UseSqlServer(o => o.ConnectionFactory = server.CreateConnection))
            .BuildServiceProvider();

        Assert.IsType<SqlServerLeaseLockProvider>(sp.GetRequiredService<IDistributedLockProvider>());
        Assert.IsType<SqlServerSequenceGenerator>(sp.GetRequiredService<ISequenceGenerator>());
        Assert.Equal(2, sp.GetServices<ILockFlowSchemaInitializer>().Count());
    }

    [Fact]
    public void UseSqlServer_AppLockStrategy()
    {
        using ServiceProvider sp = new ServiceCollection()
            .AddLockFlow(b => b.UseSqlServer("Server=.;Database=x;", SqlServerLockStrategy.AppLock))
            .BuildServiceProvider();

        Assert.IsType<SqlServerAppLockProvider>(sp.GetRequiredService<IDistributedLockProvider>());
    }

    [Fact]
    public void MissingBackend_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLockFlow(_ => { }));
    }

    [Fact]
    public void DuplicateBackend_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLockFlow(b => b.UseInMemory().UseSqlServer("Server=.")));
    }

    [Fact]
    public void InvalidSqlServerOptions_FailAtRegistration()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddLockFlow(b => b.UseSqlServer(o =>
        {
            o.ConnectionString = "Server=.";
            o.SchemaName = "bad;schema";
        })));
    }

    [Fact]
    public async Task EnsureSchemaOnStartup_RunsDdlBeforeOtherHostedServices()
    {
        var server = new FakeServer();
        using ServiceProvider sp = new ServiceCollection()
            .AddLockFlow(b => b
                .AddLeaderElector("leader", (_, ct, _) => Task.Delay(Timeout.Infinite, ct))
                .UseSqlServer(o => o.ConnectionFactory = server.CreateConnection)
                .EnsureSchemaOnStartup())
            .BuildServiceProvider();

        IHostedService[] hosted = sp.GetServices<IHostedService>().ToArray();
        Assert.IsType<SchemaInitializerHostedService>(hosted[0]);
        Assert.IsType<LeaderHostedService>(hosted[1]);

        await hosted[0].StartAsync(CancellationToken.None);
        string[] ddl = server.Commands.Select(c => c.Sql).ToArray();
        Assert.Contains(server.Statements.EnsureLeaseTable, ddl);
        Assert.Contains(server.Statements.EnsureSequenceTable, ddl);
    }

    [Fact]
    public void AddLeaderElector_RegistersKeyedAndDefaultElector()
    {
        using ServiceProvider sp = new ServiceCollection()
            .AddLockFlow(b => b
                .UseInMemory()
                .AddLeaderElector("alpha", (_, _, _) => Task.CompletedTask)
                .AddLeaderElector("beta", (_, _, _) => Task.CompletedTask))
            .BuildServiceProvider();

        ILeaderElector alpha = sp.GetRequiredKeyedService<ILeaderElector>("alpha");
        ILeaderElector beta = sp.GetRequiredKeyedService<ILeaderElector>("beta");
        Assert.NotSame(alpha, beta);
        Assert.Same(alpha, sp.GetRequiredService<ILeaderElector>());
        Assert.Equal(2, sp.GetServices<IHostedService>().OfType<LeaderHostedService>().Count());
    }

    [Fact]
    public void AddLeaderElector_DuplicateResourceThrows()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLockFlow(b => b
            .UseInMemory()
            .AddLeaderElector("alpha", (_, _, _) => Task.CompletedTask)
            .AddLeaderElector("alpha", (_, _, _) => Task.CompletedTask)));
    }

    [Fact]
    public async Task LeaderHostedService_RunsCallbackAndStopsCleanly()
    {
        var became = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        IServiceProvider? callbackServices = null;
        using ServiceProvider sp = new ServiceCollection()
            .AddLockFlow(b => b.UseInMemory().AddLeaderElector(
                "leader",
                async (services, ct, token) =>
                {
                    callbackServices = services;
                    became.TrySetResult(token);
                    await Task.Delay(Timeout.Infinite, ct);
                },
                retryInterval: TimeSpan.FromMilliseconds(20)))
            .BuildServiceProvider();

        var service = (LeaderHostedService)sp.GetServices<IHostedService>().Single();
        await service.StartAsync(CancellationToken.None);
        long token = await became.Task.WithTimeout();

        Assert.True(token > 0);
        Assert.True(service.Elector.IsLeader);
        Assert.NotNull(callbackServices);
        Assert.Same(sp.GetRequiredService<IDistributedLockProvider>(), callbackServices!.GetRequiredService<IDistributedLockProvider>());

        await service.StopAsync(CancellationToken.None).WithTimeout();
        Assert.False(service.Elector.IsLeader);
    }

    [Fact]
    public async Task HealthCheck_HealthyWhenProbeLockAcquired()
    {
        var check = new LockHealthCheck(new InMemoryDistributedLockProvider());
        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("fencingToken", result.Data.Keys);
    }

    [Fact]
    public async Task HealthCheck_DegradedWhenProbeLockContended()
    {
        var provider = new InMemoryDistributedLockProvider();
        var check = new LockHealthCheck(provider, "probe", waitTimeout: TimeSpan.Zero);
        using IDistributedLockHandle? holder = await provider.TryAcquireAsync("probe", TimeSpan.FromSeconds(30), TimeSpan.Zero);

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    [Fact]
    public async Task HealthCheck_UnhealthyWhenProviderFails()
    {
        var server = new FakeServer();
        server.Interceptor = _ => throw new FakeSqlException(4060, "cannot open database");
        var check = new LockHealthCheck(new SqlServerLeaseLockProvider(server.Options));

        HealthCheckResult result = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.IsType<FakeSqlException>(result.Exception);
    }

    [Fact]
    public async Task HealthCheck_ReleasesProbeLock()
    {
        var server = new FakeServer();
        var check = new LockHealthCheck(new SqlServerLeaseLockProvider(server.Options), "probe");

        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
        Assert.Null(server.LeaseOwner("probe"));
        Assert.Equal(2, server.LeaseToken("probe"));
    }
}
