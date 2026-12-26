using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using LockFlow.Abstractions;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Distributed lock provider backed by SQL Server application locks (<c>sp_getapplock</c> / <c>sp_releaseapplock</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Session mode (<see cref="TryAcquireAsync"/>) opens a dedicated connection that stays open while the lock is held.
    /// The lease duration is not enforced: the lock lives until it is released or the session ends.
    /// If the release fails for any reason, the connection is destroyed and its pool cleared so that a physical
    /// connection still owning a session lock is never reused.
    /// </para>
    /// <para>
    /// Transaction mode (<see cref="TryAcquireInTransactionAsync"/>) binds the lock to a caller-owned transaction.
    /// The provider never commits, rolls back, closes, or disposes the caller's connection or transaction.
    /// </para>
    /// Application locks do not provide fencing tokens; <see cref="IDistributedLockHandle.FencingToken"/> is always 0.
    /// </remarks>
    public sealed class SqlServerAppLockProvider : IDistributedLockProvider
    {
        internal const string SessionOwner = "Session";
        internal const string TransactionOwner = "Transaction";

        private readonly SqlServerLockOptions _options;

        /// <summary>Initializes a new provider.</summary>
        public SqlServerAppLockProvider(SqlServerLockOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _options.Validate();
        }

        /// <inheritdoc />
        public async Task<IDistributedLockHandle?> TryAcquireAsync(
            string resource,
            TimeSpan leaseDuration,
            TimeSpan waitTimeout,
            LockMode mode = LockMode.Exclusive,
            CancellationToken cancellationToken = default)
        {
            string sqlMode = ToSqlMode(mode);
            string storedResource = LockResourceName.Normalize(resource);
            int timeoutMs = SqlExecution.ToMilliseconds(waitTimeout, nameof(waitTimeout));
            cancellationToken.ThrowIfCancellationRequested();

            DbConnection connection = await SqlExecution.OpenAsync(_options, cancellationToken).ConfigureAwait(false);
            int returnCode;
            try
            {
                returnCode = await SqlExecution.ScalarAsync<int>(
                    connection,
                    SqlServerLockStatements.GetAppLock,
                    new { Resource = storedResource, LockMode = sqlMode, LockOwner = SessionOwner, LockTimeout = timeoutMs },
                    null,
                    SqlExecution.ToCommandTimeout(_options.CommandTimeoutSeconds, waitTimeout),
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Unknown outcome (cancellation, timeout, network): the lock may have been granted. Never pool this connection.
                SqlExecution.Invalidate(connection);
                throw;
            }

            if (returnCode >= 0)
            {
                return new SessionHandle(resource, storedResource, connection, _options.CommandTimeoutSeconds);
            }

            // The lock was definitely not granted, so the session holds no lock and may safely return to the pool.
            connection.Dispose();
            if (returnCode == -1)
            {
                return null;
            }

            throw SqlServerAppLockException.ForAcquire(returnCode, resource);
        }

        /// <summary>
        /// Attempts to acquire an application lock owned by the caller's <paramref name="transaction"/>.
        /// Returns <see langword="null"/> when the lock could not be acquired before <paramref name="waitTimeout"/>.
        /// </summary>
        /// <remarks>
        /// The lock is released automatically when the caller commits or rolls back. Disposing the returned handle does not
        /// touch the database; <see cref="IDistributedLockHandle.ReleaseAsync"/> releases the lock early through the same transaction.
        /// </remarks>
        public async Task<IDistributedLockHandle?> TryAcquireInTransactionAsync(
            string resource,
            IDbConnection connection,
            IDbTransaction transaction,
            TimeSpan waitTimeout,
            LockMode mode = LockMode.Exclusive,
            CancellationToken cancellationToken = default)
        {
            if (connection is null)
            {
                throw new ArgumentNullException(nameof(connection));
            }

            if (transaction is null)
            {
                throw new ArgumentNullException(nameof(transaction));
            }

            if (transaction.Connection is not null && !ReferenceEquals(transaction.Connection, connection))
            {
                throw new ArgumentException("The transaction does not belong to the supplied connection.", nameof(transaction));
            }

            if (connection.State != ConnectionState.Open)
            {
                throw new InvalidOperationException("The connection must be open and enlisted in an active transaction.");
            }

            string storedResource = LockResourceName.Normalize(resource);
            int timeoutMs = SqlExecution.ToMilliseconds(waitTimeout, nameof(waitTimeout));

            int returnCode = await SqlExecution.ScalarAsync<int>(
                connection,
                SqlServerLockStatements.GetAppLock,
                new { Resource = storedResource, LockMode = ToSqlMode(mode), LockOwner = TransactionOwner, LockTimeout = timeoutMs },
                transaction,
                SqlExecution.ToCommandTimeout(_options.CommandTimeoutSeconds, waitTimeout),
                cancellationToken).ConfigureAwait(false);

            if (returnCode >= 0)
            {
                return new TransactionHandle(resource, storedResource, connection, transaction, _options.CommandTimeoutSeconds);
            }

            if (returnCode == -1)
            {
                return null;
            }

            throw SqlServerAppLockException.ForAcquire(returnCode, resource);
        }

        internal static string ToSqlMode(LockMode mode)
        {
            switch (mode)
            {
                case LockMode.Exclusive:
                    return "Exclusive";
                case LockMode.Shared:
                    return "Shared";
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        private static string NewOwnerId()
        {
            string machine = Environment.MachineName;
            if (machine.Length > 95) machine = machine.Substring(0, 95);
            return machine + "-" + Guid.NewGuid().ToString("N");
        }

        private sealed class SessionHandle : IDistributedLockHandle
        {
            private readonly string _storedResource;
            private readonly DbConnection _connection;
            private readonly int _commandTimeoutSeconds;
            private readonly CancellationTokenSource _lostCts = new CancellationTokenSource();
            private int _released;

            public SessionHandle(string resource, string storedResource, DbConnection connection, int commandTimeoutSeconds)
            {
                Resource = resource;
                OwnerId = NewOwnerId();
                _storedResource = storedResource;
                _connection = connection;
                _commandTimeoutSeconds = commandTimeoutSeconds;
            }

            public string Resource { get; }
            public string OwnerId { get; }
            public long FencingToken => 0;
            public CancellationToken LostToken => _lostCts.Token;
            public bool IsHeld => Volatile.Read(ref _released) == 0 && _connection.State == ConnectionState.Open;

            public async Task ReleaseAsync(CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                {
                    return;
                }

                bool released = false;
                try
                {
                    int returnCode = await SqlExecution.ScalarAsync<int>(
                        _connection,
                        SqlServerLockStatements.ReleaseAppLock,
                        new { Resource = _storedResource, LockOwner = SessionOwner },
                        null,
                        _commandTimeoutSeconds,
                        cancellationToken).ConfigureAwait(false);
                    released = returnCode >= 0;
                }
                catch
                {
                    // Swallowed: invalidating the connection below terminates the session and therefore the lock.
                }
                finally
                {
                    Complete(released);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                {
                    return;
                }

                bool released = false;
                try
                {
                    int returnCode = SqlExecution.Scalar<int>(
                        _connection,
                        SqlServerLockStatements.ReleaseAppLock,
                        new { Resource = _storedResource, LockOwner = SessionOwner },
                        _commandTimeoutSeconds);
                    released = returnCode >= 0;
                }
                catch
                {
                    // Swallowed: invalidating the connection below terminates the session and therefore the lock.
                }
                finally
                {
                    Complete(released);
                }
            }

            private void Complete(bool released)
            {
                if (released)
                {
                    _connection.Dispose();
                }
                else
                {
                    SqlExecution.Invalidate(_connection);
                }

                _lostCts.Cancel();
            }
        }

        private sealed class TransactionHandle : IDistributedLockHandle
        {
            private readonly string _storedResource;
            private readonly IDbConnection _connection;
            private readonly IDbTransaction _transaction;
            private readonly int _commandTimeoutSeconds;
            private readonly CancellationTokenSource _lostCts = new CancellationTokenSource();
            private int _released;

            public TransactionHandle(string resource, string storedResource, IDbConnection connection, IDbTransaction transaction, int commandTimeoutSeconds)
            {
                Resource = resource;
                OwnerId = NewOwnerId();
                _storedResource = storedResource;
                _connection = connection;
                _transaction = transaction;
                _commandTimeoutSeconds = commandTimeoutSeconds;
            }

            public string Resource { get; }
            public string OwnerId { get; }
            public long FencingToken => 0;
            public CancellationToken LostToken => _lostCts.Token;
            public bool IsHeld => Volatile.Read(ref _released) == 0 && _transaction.Connection is not null;

            public async Task ReleaseAsync(CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                {
                    return;
                }

                try
                {
                    if (_transaction.Connection is null || _connection.State != ConnectionState.Open)
                    {
                        // The transaction already ended, which released the lock.
                        return;
                    }

                    int returnCode = await SqlExecution.ScalarAsync<int>(
                        _connection,
                        SqlServerLockStatements.ReleaseAppLock,
                        new { Resource = _storedResource, LockOwner = TransactionOwner },
                        _transaction,
                        _commandTimeoutSeconds,
                        cancellationToken).ConfigureAwait(false);

                    if (returnCode < 0)
                    {
                        throw SqlServerAppLockException.ForRelease(returnCode, Resource);
                    }
                }
                finally
                {
                    _lostCts.Cancel();
                }
            }

            public void Dispose()
            {
                // The lock is owned by the caller's transaction and ends with it; never touch the caller's objects here.
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    _lostCts.Cancel();
                }
            }
        }
    }
}
