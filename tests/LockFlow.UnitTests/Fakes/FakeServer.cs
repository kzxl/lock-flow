using System.Data.Common;
using LockFlow.SqlServer;

namespace LockFlow.UnitTests.Fakes;

/// <summary>
/// In-process simulation of the SQL Server behavior LockFlow relies on. Statements are routed by exact text
/// equality with <see cref="SqlServerLockStatements"/>, so any unexpected SQL fails loudly.
/// </summary>
public sealed class FakeServer
{
    /// <summary>Returned by <see cref="Interceptor"/> to fall through to the default simulation.</summary>
    public static readonly object NotHandled = new();

    private readonly object _gate = new();
    private readonly List<ExecutedCommand> _commands = new();
    private readonly List<FakeDbConnection> _connections = new();
    private readonly Dictionary<string, LeaseRow> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AppLockState> _appLocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sequences = new(StringComparer.Ordinal);
    private int _nextConnectionId;

    public FakeServer(FakeClock? clock = null, Action<SqlServerLockOptions>? configure = null)
    {
        Clock = clock ?? new FakeClock();
        Options = new SqlServerLockOptions
        {
            ConnectionFactory = CreateConnection,
            UtcNowProvider = Clock.AsProvider()
        };
        configure?.Invoke(Options);
        Statements = new SqlServerLockStatements(Options);
    }

    public FakeClock Clock { get; }
    public SqlServerLockOptions Options { get; }
    public SqlServerLockStatements Statements { get; }

    /// <summary>Optional hook invoked before the simulation; return <see cref="NotHandled"/> to continue.</summary>
    public Func<ExecutedCommand, object?>? Interceptor { get; set; }

    /// <summary>Number of upcoming sequence statements that fail with the given duplicate-key error number.</summary>
    public int PendingDuplicateKeyErrors { get; set; }
    public int DuplicateKeyErrorNumber { get; set; } = 2627;
    public bool FailNextOpen { get; set; }

    public IReadOnlyList<ExecutedCommand> Commands
    {
        get { lock (_gate) { return _commands.ToList(); } }
    }

    public IReadOnlyList<FakeDbConnection> Connections
    {
        get { lock (_gate) { return _connections.ToList(); } }
    }

    public IReadOnlyList<ExecutedCommand> CommandsFor(string sql) => Commands.Where(c => c.Sql == sql).ToList();

    public long? LeaseToken(string resource)
    {
        lock (_gate) { return _leases.TryGetValue(resource, out LeaseRow? row) ? row.FencingToken : null; }
    }

    public string? LeaseOwner(string resource)
    {
        lock (_gate) { return _leases.TryGetValue(resource, out LeaseRow? row) ? row.OwnerId : null; }
    }

    /// <summary>Simulates another node stealing the lease by overwriting the owner.</summary>
    public void StealLease(string resource, string newOwner)
    {
        lock (_gate)
        {
            LeaseRow row = _leases[resource];
            row.OwnerId = newOwner;
            row.FencingToken++;
        }
    }

    public bool IsAppLockHeld(string resource)
    {
        lock (_gate) { return _appLocks.TryGetValue(resource, out AppLockState? s) && s.Owners.Count > 0; }
    }

    public DbConnection CreateConnection()
    {
        lock (_gate)
        {
            var connection = new FakeDbConnection(this, ++_nextConnectionId);
            _connections.Add(connection);
            return connection;
        }
    }

    internal object? Execute(ExecutedCommand command)
    {
        lock (_gate) { _commands.Add(command); }

        Func<ExecutedCommand, object?>? interceptor = Interceptor;
        if (interceptor is not null)
        {
            object? intercepted = interceptor(command);
            if (!ReferenceEquals(intercepted, NotHandled))
            {
                return intercepted;
            }
        }

        lock (_gate)
        {
            string sql = command.Sql;
            if (sql == SqlServerLockStatements.GetAppLock) return GetAppLock(command);
            if (sql == SqlServerLockStatements.ReleaseAppLock) return ReleaseAppLock(command);
            if (sql == Statements.AcquireLease) return AcquireLease(command);
            if (sql == Statements.RenewLease) return RenewLease(command);
            if (sql == Statements.ReleaseLease) return ReleaseLease(command);
            if (sql == Statements.NextSequenceValue) return NextSequence(command);
            if (sql == Statements.EnsureSchema || sql == Statements.EnsureLeaseTable || sql == Statements.EnsureSequenceTable) return -1;
            throw new InvalidOperationException("Unexpected SQL: " + sql);
        }
    }

    internal void OnSessionEnded(FakeDbConnection connection)
    {
        lock (_gate)
        {
            foreach (AppLockState state in _appLocks.Values)
            {
                state.Owners.RemoveAll(o => ReferenceEquals(o.Key, connection));
            }
        }
    }

    internal void OnTransactionEnded(FakeDbTransaction transaction)
    {
        lock (_gate)
        {
            foreach (AppLockState state in _appLocks.Values)
            {
                state.Owners.RemoveAll(o => ReferenceEquals(o.Key, transaction));
            }
        }
    }

    private object GetAppLock(ExecutedCommand c)
    {
        string resource = (string)c["Resource"]!;
        string mode = (string)c["LockMode"]!;
        string owner = (string)c["LockOwner"]!;
        object? key = owner == "Transaction" ? (object?)c.Transaction : c.Connection;
        if (key is null || resource.Length > 255)
        {
            return -999;
        }

        if (!_appLocks.TryGetValue(resource, out AppLockState? state))
        {
            state = new AppLockState();
            _appLocks[resource] = state;
        }

        bool compatible = state.Owners.All(o => ReferenceEquals(o.Key, key) || (mode == "Shared" && o.Value == "Shared"));
        if (!compatible)
        {
            return -1;
        }

        state.Owners.Add(new KeyValuePair<object, string>(key, mode));
        return 0;
    }

    private object ReleaseAppLock(ExecutedCommand c)
    {
        string resource = (string)c["Resource"]!;
        string owner = (string)c["LockOwner"]!;
        object? key = owner == "Transaction" ? (object?)c.Transaction : c.Connection;
        if (key is not null && _appLocks.TryGetValue(resource, out AppLockState? state))
        {
            int index = state.Owners.FindIndex(o => ReferenceEquals(o.Key, key));
            if (index >= 0)
            {
                state.Owners.RemoveAt(index);
                return 0;
            }
        }

        throw new FakeSqlException(1223, "Cannot release the application lock because it is not currently held.");
    }

    private object AcquireLease(ExecutedCommand c)
    {
        string resource = (string)c["Resource"]!;
        string ownerId = (string)c["OwnerId"]!;
        int leaseMs = Convert.ToInt32(c["LeaseMilliseconds"]);
        DateTime now = Clock.UtcNow;
        if (!_leases.TryGetValue(resource, out LeaseRow? row))
        {
            row = new LeaseRow { ExpiresAtUtc = now };
            _leases[resource] = row;
        }

        if (row.OwnerId is not null && row.ExpiresAtUtc > now)
        {
            return DBNull.Value;
        }

        row.FencingToken++;
        row.OwnerId = ownerId;
        row.ExpiresAtUtc = now.AddMilliseconds(leaseMs);
        return row.FencingToken;
    }

    private object RenewLease(ExecutedCommand c)
    {
        string resource = (string)c["Resource"]!;
        DateTime now = Clock.UtcNow;
        if (_leases.TryGetValue(resource, out LeaseRow? row) &&
            row.OwnerId == (string)c["OwnerId"]! &&
            row.FencingToken == Convert.ToInt64(c["FencingToken"]) &&
            row.ExpiresAtUtc > now)
        {
            row.ExpiresAtUtc = now.AddMilliseconds(Convert.ToInt32(c["LeaseMilliseconds"]));
            return 1;
        }

        return 0;
    }

    private object ReleaseLease(ExecutedCommand c)
    {
        string resource = (string)c["Resource"]!;
        if (_leases.TryGetValue(resource, out LeaseRow? row) &&
            row.OwnerId == (string)c["OwnerId"]! &&
            row.FencingToken == Convert.ToInt64(c["FencingToken"]))
        {
            row.OwnerId = null;
            row.ExpiresAtUtc = Clock.UtcNow;
            return 1;
        }

        return 0;
    }

    private object NextSequence(ExecutedCommand c)
    {
        if (PendingDuplicateKeyErrors > 0)
        {
            PendingDuplicateKeyErrors--;
            throw new FakeSqlException(DuplicateKeyErrorNumber, "Violation of PRIMARY KEY constraint.");
        }

        string bucket = (string)c["BucketKey"]!;
        long startAt = Convert.ToInt64(c["StartAt"]);
        long incrementBy = Convert.ToInt64(c["IncrementBy"]);
        long value = _sequences.TryGetValue(bucket, out long current) ? current + incrementBy : startAt;
        _sequences[bucket] = value;
        return value;
    }

    private sealed class LeaseRow
    {
        public string? OwnerId { get; set; }
        public long FencingToken { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }

    private sealed class AppLockState
    {
        public List<KeyValuePair<object, string>> Owners { get; } = new();
    }
}
