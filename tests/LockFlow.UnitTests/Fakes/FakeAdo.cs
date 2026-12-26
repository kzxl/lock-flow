using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace LockFlow.UnitTests.Fakes;

/// <summary>Deterministic, thread-safe UTC clock.</summary>
public sealed class FakeClock
{
    private readonly object _gate = new();
    private DateTime _now;

    public FakeClock(DateTime? start = null) => _now = start ?? new DateTime(2026, 3, 15, 10, 0, 0, DateTimeKind.Utc);

    public DateTime UtcNow
    {
        get { lock (_gate) { return _now; } }
    }

    public void Advance(TimeSpan delta)
    {
        lock (_gate) { _now += delta; }
    }

    public void Set(DateTime value)
    {
        lock (_gate) { _now = value; }
    }

    public Func<DateTime> AsProvider() => () => UtcNow;
}

/// <summary>Exception that mimics a provider error exposing an integer <c>Number</c>.</summary>
public sealed class FakeSqlException : DbException
{
    public FakeSqlException(int number, string message = "fake sql error")
        : base(message) => Number = number;

    public int Number { get; }
}

/// <summary>A single command as observed by the fake server.</summary>
public sealed class ExecutedCommand
{
    public required string Sql { get; init; }
    public required IReadOnlyDictionary<string, object?> Parameters { get; init; }
    public required FakeDbConnection Connection { get; init; }
    public FakeDbTransaction? Transaction { get; init; }
    public int CommandTimeout { get; init; }

    public object? this[string name] => Parameters.TryGetValue(name, out object? v) ? v : null;
}

public sealed class FakeDbConnection : DbConnection
{
    private readonly FakeServer _server;
    private ConnectionState _state = ConnectionState.Closed;

    public FakeDbConnection(FakeServer server, int id)
    {
        _server = server;
        Id = id;
    }

    public int Id { get; }
    public int OpenCount { get; private set; }
    public int CloseCount { get; private set; }
    public bool IsDisposed { get; private set; }
    public bool FailOnOpen { get; set; }

    [AllowNull]
    public override string ConnectionString { get; set; } = "Server=fake";
    public override string Database => "fake";
    public override string DataSource => "fake";
    public override string ServerVersion => "11.0.0";
    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName) { }

    public override void Open()
    {
        if (IsDisposed) throw new ObjectDisposedException(nameof(FakeDbConnection));
        if (FailOnOpen || _server.FailNextOpen) { _server.FailNextOpen = false; throw new FakeSqlException(53, "network error"); }
        _state = ConnectionState.Open;
        OpenCount++;
    }

    public override void Close()
    {
        if (_state == ConnectionState.Open)
        {
            CloseCount++;
            _server.OnSessionEnded(this);
        }

        _state = ConnectionState.Closed;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            Close();
            IsDisposed = true;
        }

        base.Dispose(disposing);
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        if (_state != ConnectionState.Open) throw new InvalidOperationException("Connection is not open.");
        return new FakeDbTransaction(this, _server, isolationLevel);
    }

    protected override DbCommand CreateDbCommand() => new FakeDbCommand(_server) { Connection = this };
}

public sealed class FakeDbTransaction : DbTransaction
{
    private readonly FakeServer _server;
    private FakeDbConnection? _connection;

    public FakeDbTransaction(FakeDbConnection connection, FakeServer server, IsolationLevel level)
    {
        _connection = connection;
        _server = server;
        IsolationLevel = level;
    }

    public int CommitCount { get; private set; }
    public int RollbackCount { get; private set; }
    public bool IsDisposed { get; private set; }

    public override IsolationLevel IsolationLevel { get; }
    protected override DbConnection? DbConnection => _connection;

    public override void Commit()
    {
        CommitCount++;
        End();
    }

    public override void Rollback()
    {
        RollbackCount++;
        End();
    }

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }

    private void End()
    {
        _server.OnTransactionEnded(this);
        _connection = null;
    }
}

public sealed class FakeDbCommand : DbCommand
{
    private readonly FakeServer _server;
    private readonly FakeDbParameterCollection _parameters = new();

    public FakeDbCommand(FakeServer server) => _server = server;

    [AllowNull]
    public override string CommandText { get; set; } = string.Empty;
    public override int CommandTimeout { get; set; } = 30;
    public override CommandType CommandType { get; set; } = CommandType.Text;
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection? DbConnection { get; set; }
    protected override DbParameterCollection DbParameterCollection => _parameters;
    protected override DbTransaction? DbTransaction { get; set; }

    public override void Cancel() { }
    public override void Prepare() { }
    protected override DbParameter CreateDbParameter() => new FakeDbParameter();

    public override int ExecuteNonQuery()
    {
        object? result = Run();
        return result is int i ? i : -1;
    }

    public override object? ExecuteScalar() => Run();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        object? result = Run();
        var table = new DataTable();
        table.Columns.Add("Value", result is null or DBNull ? typeof(object) : result.GetType());
        table.Rows.Add(result ?? DBNull.Value);
        return table.CreateDataReader();
    }

    private object? Run()
    {
        var connection = DbConnection as FakeDbConnection ?? throw new InvalidOperationException("No connection.");
        if (connection.State != ConnectionState.Open) throw new InvalidOperationException("Connection is not open.");
        var parameters = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (FakeDbParameter p in _parameters.Items)
        {
            parameters[p.ParameterName.TrimStart('@')] = p.Value is DBNull ? null : p.Value;
        }

        var executed = new ExecutedCommand
        {
            Sql = CommandText,
            Parameters = parameters,
            Connection = connection,
            Transaction = DbTransaction as FakeDbTransaction,
            CommandTimeout = CommandTimeout
        };
        return _server.Execute(executed);
    }
}

public sealed class FakeDbParameter : DbParameter
{
    public override DbType DbType { get; set; } = DbType.Object;
    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
    public override bool IsNullable { get; set; }
    [AllowNull]
    public override string ParameterName { get; set; } = string.Empty;
    public override int Size { get; set; }
    [AllowNull]
    public override string SourceColumn { get; set; } = string.Empty;
    public override bool SourceColumnNullMapping { get; set; }
    public override object? Value { get; set; }
    public override void ResetDbType() => DbType = DbType.Object;
}

public sealed class FakeDbParameterCollection : DbParameterCollection
{
    public List<FakeDbParameter> Items { get; } = new();

    public override int Count => Items.Count;
    public override object SyncRoot => Items;

    public override int Add(object value)
    {
        Items.Add((FakeDbParameter)value);
        return Items.Count - 1;
    }

    public override void AddRange(Array values)
    {
        foreach (object v in values) Add(v);
    }

    public override void Clear() => Items.Clear();
    public override bool Contains(object value) => Items.Contains((FakeDbParameter)value);
    public override bool Contains(string value) => IndexOf(value) >= 0;
    public override void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);
    public override IEnumerator GetEnumerator() => Items.GetEnumerator();
    public override int IndexOf(object value) => Items.IndexOf((FakeDbParameter)value);
    public override int IndexOf(string parameterName) => Items.FindIndex(p => string.Equals(p.ParameterName, parameterName, StringComparison.OrdinalIgnoreCase));
    public override void Insert(int index, object value) => Items.Insert(index, (FakeDbParameter)value);
    public override void Remove(object value) => Items.Remove((FakeDbParameter)value);
    public override void RemoveAt(int index) => Items.RemoveAt(index);
    public override void RemoveAt(string parameterName) => RemoveAt(IndexOf(parameterName));
    protected override DbParameter GetParameter(int index) => Items[index];
    protected override DbParameter GetParameter(string parameterName) => Items[IndexOf(parameterName)];
    protected override void SetParameter(int index, DbParameter value) => Items[index] = (FakeDbParameter)value;
    protected override void SetParameter(string parameterName, DbParameter value) => Items[IndexOf(parameterName)] = (FakeDbParameter)value;
}
