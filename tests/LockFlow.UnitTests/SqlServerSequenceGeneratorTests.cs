using LockFlow.Abstractions;
using LockFlow.SqlServer;
using LockFlow.UnitTests.Fakes;

namespace LockFlow.UnitTests;

public sealed class SqlServerSequenceGeneratorTests
{
    private static readonly DateTime March15 = new(2026, 3, 15, 10, 0, 0, DateTimeKind.Utc);

    private static (FakeServer Server, SqlServerSequenceGenerator Generator) Create()
    {
        var server = new FakeServer(new FakeClock(March15));
        return (server, new SqlServerSequenceGenerator(server.Options));
    }

    private static SequenceOptions Options(SequenceResetPolicy policy = SequenceResetPolicy.Monthly, string template = "{PREFIX}-{YYYY}{MM}-{SEQ:4}") => new()
    {
        Name = "shipment",
        Scope = "tenant-a",
        Prefix = "SHP",
        Template = template,
        ResetPolicy = policy
    };

    [Fact]
    public async Task Next_StartsAtStartAtAndFormatsTemplate()
    {
        var (_, generator) = Create();
        SequenceAllocation first = await generator.NextAsync(Options());

        Assert.Equal(1, first.Value);
        Assert.Equal("SHP-202603-0001", first.Formatted);
        Assert.Equal("shipment|tenant-a|202603", first.BucketKey);
    }

    [Fact]
    public async Task Next_IncrementsWithinBucket()
    {
        var (_, generator) = Create();
        await generator.NextAsync(Options());
        SequenceAllocation second = await generator.NextAsync(Options());
        Assert.Equal(2, second.Value);
        Assert.Equal("SHP-202603-0002", second.Formatted);
    }

    [Fact]
    public async Task Next_HonorsStartAtAndIncrementBy()
    {
        var (server, generator) = Create();
        SequenceOptions options = Options();
        options.StartAt = 100;
        options.IncrementBy = 10;

        Assert.Equal(100, (await generator.NextAsync(options)).Value);
        Assert.Equal(110, (await generator.NextAsync(options)).Value);
        ExecutedCommand last = server.CommandsFor(server.Statements.NextSequenceValue)[^1];
        Assert.Equal(100L, last["StartAt"]);
        Assert.Equal(10L, last["IncrementBy"]);
    }

    [Fact]
    public async Task MonthlyPolicy_ResetsInNewMonth()
    {
        var (server, generator) = Create();
        await generator.NextAsync(Options());
        await generator.NextAsync(Options());
        server.Clock.Set(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc));

        SequenceAllocation april = await generator.NextAsync(Options());
        Assert.Equal(1, april.Value);
        Assert.Equal("SHP-202604-0001", april.Formatted);
    }

    [Fact]
    public async Task YearlyPolicy_KeepsCountingAcrossMonthsAndResetsInNewYear()
    {
        var (server, generator) = Create();
        SequenceOptions options = Options(SequenceResetPolicy.Yearly, "{PREFIX}{YY}-{SEQ:5}");
        await generator.NextAsync(options);
        server.Clock.Set(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(2, (await generator.NextAsync(options)).Value);
        server.Clock.Set(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        SequenceAllocation next = await generator.NextAsync(options);
        Assert.Equal(1, next.Value);
        Assert.Equal("SHP27-00001", next.Formatted);
    }

    [Fact]
    public async Task DailyPolicy_ResetsEachDay()
    {
        var (server, generator) = Create();
        SequenceOptions options = Options(SequenceResetPolicy.Daily, "{YYYY}{MM}{DD}-{SEQ:3}");
        await generator.NextAsync(options);
        server.Clock.Advance(TimeSpan.FromDays(1));

        SequenceAllocation next = await generator.NextAsync(options);
        Assert.Equal(1, next.Value);
        Assert.Equal("20260316-001", next.Formatted);
        Assert.Equal("shipment|tenant-a|20260316", next.BucketKey);
    }

    [Fact]
    public async Task NeverPolicy_NeverResets()
    {
        var (server, generator) = Create();
        SequenceOptions options = Options(SequenceResetPolicy.Never, "{PREFIX}{SEQ}");
        await generator.NextAsync(options);
        server.Clock.Advance(TimeSpan.FromDays(800));

        SequenceAllocation next = await generator.NextAsync(options);
        Assert.Equal(2, next.Value);
        Assert.Equal("SHP2", next.Formatted);
        Assert.Equal("shipment|tenant-a|ALL", next.BucketKey);
    }

    [Fact]
    public async Task Scopes_AreIsolated()
    {
        var (_, generator) = Create();
        SequenceOptions a = Options();
        SequenceOptions b = Options();
        b.Scope = "tenant-b";
        await generator.NextAsync(a);
        await generator.NextAsync(a);

        Assert.Equal(1, (await generator.NextAsync(b)).Value);
    }

    [Fact]
    public async Task UtcReference_OverridesClock()
    {
        var (_, generator) = Create();
        SequenceAllocation allocation = await generator.NextAsync(Options(), new DateTime(2025, 12, 31, 23, 0, 0, DateTimeKind.Utc));
        Assert.Equal("SHP-202512-0001", allocation.Formatted);
    }

    [Theory]
    [InlineData(2627)]
    [InlineData(2601)]
    public async Task DuplicateKeyOnBucketCreation_IsRetried(int errorNumber)
    {
        var (server, generator) = Create();
        server.DuplicateKeyErrorNumber = errorNumber;
        server.PendingDuplicateKeyErrors = 2;

        SequenceAllocation allocation = await generator.NextAsync(Options());

        Assert.Equal(1, allocation.Value);
        Assert.Equal(3, server.CommandsFor(server.Statements.NextSequenceValue).Count);
    }

    [Fact]
    public async Task DuplicateKey_BeyondRetryBudget_Throws()
    {
        var (server, generator) = Create();
        server.PendingDuplicateKeyErrors = SqlServerSequenceGenerator.MaxDuplicateKeyRetries + 1;

        FakeSqlException ex = await Assert.ThrowsAsync<FakeSqlException>(() => generator.NextAsync(Options()));
        Assert.Equal(2627, ex.Number);
    }

    [Fact]
    public async Task OtherSqlErrors_AreNotRetried()
    {
        var (server, generator) = Create();
        server.Interceptor = c => c.Sql == server.Statements.NextSequenceValue ? throw new FakeSqlException(1205, "deadlock") : FakeServer.NotHandled;

        await Assert.ThrowsAsync<FakeSqlException>(() => generator.NextAsync(Options()));
        Assert.Single(server.CommandsFor(server.Statements.NextSequenceValue));
    }

    [Fact]
    public async Task InvalidTemplate_FailsBeforeAllocating()
    {
        var (server, generator) = Create();
        await Assert.ThrowsAsync<ArgumentException>(() => generator.NextAsync(Options(template: "{PREFIX}-no-sequence")));
        Assert.Empty(server.Commands);
    }

    [Fact]
    public async Task OversizedBucketKey_IsRejected()
    {
        var (server, generator) = Create();
        SequenceOptions options = Options();
        options.Scope = new string('s', 500);

        await Assert.ThrowsAsync<ArgumentException>(() => generator.NextAsync(options));
        Assert.Empty(server.Commands);
    }

    [Fact]
    public async Task ConcurrentAllocations_AreUnique()
    {
        var (_, generator) = Create();
        SequenceAllocation[] results = await Task.WhenAll(
            Enumerable.Range(0, 50).Select(_ => Task.Run(() => generator.NextAsync(Options()))));

        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), results.Select(r => r.Value).OrderBy(v => v));
    }

    [Fact]
    public async Task EnsureSchema_ExecutesSchemaAndSequenceTableDdl()
    {
        var (server, generator) = Create();
        await generator.EnsureSchemaAsync();
        Assert.Equal(new[] { server.Statements.EnsureSchema, server.Statements.EnsureSequenceTable }, server.Commands.Select(c => c.Sql));
    }
}
