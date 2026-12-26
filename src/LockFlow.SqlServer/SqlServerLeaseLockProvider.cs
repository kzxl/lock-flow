using System;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LockFlow.Abstractions;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Distributed lock provider backed by a lease table with monotonic <c>BIGINT</c> fencing tokens.
    /// </summary>
    /// <remarks>
    /// Each acquisition atomically increments the resource's fencing token. Rows are never deleted, so tokens never move backwards.
    /// No connection is held while the lease is active; a background loop renews the lease and cancels
    /// <see cref="IDistributedLockHandle.LostToken"/> as soon as ownership is lost. Only <see cref="LockMode.Exclusive"/> is supported.
    /// </remarks>
    public sealed class SqlServerLeaseLockProvider : IDistributedLockProvider, ILockFlowSchemaInitializer
    {
        private static readonly TimeSpan InitialPollDelay = TimeSpan.FromMilliseconds(25);
        private static readonly TimeSpan MaxPollDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan MinRenewalInterval = TimeSpan.FromMilliseconds(10);

        private readonly SqlServerLockOptions _options;

        /// <summary>Initializes a new provider.</summary>
        public SqlServerLeaseLockProvider(SqlServerLockOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            Statements = new SqlServerLockStatements(options);
        }

        /// <summary>Gets the statements issued by this provider.</summary>
        public SqlServerLockStatements Statements { get; }

        /// <inheritdoc />
        public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
        {
            using (DbConnection connection = await SqlExecution.OpenAsync(_options, cancellationToken).ConfigureAwait(false))
            {
                await SqlExecution.ExecuteAsync(connection, Statements.EnsureSchema, _options.CommandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
                await SqlExecution.ExecuteAsync(connection, Statements.EnsureLeaseTable, _options.CommandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public async Task<IDistributedLockHandle?> TryAcquireAsync(
            string resource,
            TimeSpan leaseDuration,
            TimeSpan waitTimeout,
            LockMode mode = LockMode.Exclusive,
            CancellationToken cancellationToken = default)
        {
            string storedResource = LockResourceName.Normalize(resource);
            if (leaseDuration <= TimeSpan.Zero || leaseDuration.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(leaseDuration));
            }

            if (waitTimeout < TimeSpan.Zero && waitTimeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(waitTimeout));
            }

            if (mode != LockMode.Exclusive)
            {
                throw new NotSupportedException("SqlServerLeaseLockProvider supports only LockMode.Exclusive.");
            }

            int leaseMs = (int)Math.Ceiling(leaseDuration.TotalMilliseconds);
            string machine = Environment.MachineName;
            if (machine.Length > 95) machine = machine.Substring(0, 95);
            string ownerId = machine + "-" + Guid.NewGuid().ToString("N");
            Stopwatch elapsed = Stopwatch.StartNew();
            TimeSpan delay = InitialPollDelay;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DateTime attemptStartedUtc = _options.GetUtcNow();
                long? token = await TryAcquireOnceAsync(storedResource, ownerId, leaseMs, cancellationToken).ConfigureAwait(false);
                if (token.HasValue && token.Value > 0)
                {
                    var handle = new SqlServerLeaseLockHandle(this, resource, storedResource, ownerId, token.Value, leaseDuration, attemptStartedUtc);
                    handle.StartRenewal(ComputeRenewalInterval(leaseDuration));
                    return handle;
                }

                if (waitTimeout != Timeout.InfiniteTimeSpan)
                {
                    TimeSpan remaining = waitTimeout - elapsed.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        return null;
                    }

                    if (delay > remaining)
                    {
                        delay = remaining;
                    }
                }

                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxPollDelay.Ticks));
            }
        }

        internal SqlServerLockOptions Options => _options;

        internal static TimeSpan ComputeRenewalInterval(TimeSpan leaseDuration)
        {
            TimeSpan interval = TimeSpan.FromTicks(leaseDuration.Ticks / 3);
            return interval < MinRenewalInterval ? MinRenewalInterval : interval;
        }

        internal async Task<long?> TryAcquireOnceAsync(string storedResource, string ownerId, int leaseMs, CancellationToken cancellationToken)
        {
            using (DbConnection connection = await SqlExecution.OpenAsync(_options, cancellationToken).ConfigureAwait(false))
            {
                return await SqlExecution.ScalarAsync<long?>(
                    connection,
                    Statements.AcquireLease,
                    new { Resource = storedResource, OwnerId = ownerId, LeaseMilliseconds = leaseMs },
                    null,
                    _options.CommandTimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        internal async Task<bool> RenewOnceAsync(string storedResource, string ownerId, long fencingToken, int leaseMs, CancellationToken cancellationToken)
        {
            using (DbConnection connection = await SqlExecution.OpenAsync(_options, cancellationToken).ConfigureAwait(false))
            {
                int rows = await SqlExecution.ScalarAsync<int>(
                    connection,
                    Statements.RenewLease,
                    new { Resource = storedResource, OwnerId = ownerId, FencingToken = fencingToken, LeaseMilliseconds = leaseMs },
                    null,
                    _options.CommandTimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                return rows > 0;
            }
        }

        internal async Task<bool> ReleaseOnceAsync(string storedResource, string ownerId, long fencingToken, CancellationToken cancellationToken)
        {
            using (DbConnection connection = await SqlExecution.OpenAsync(_options, cancellationToken).ConfigureAwait(false))
            {
                int rows = await SqlExecution.ScalarAsync<int>(
                    connection,
                    Statements.ReleaseLease,
                    new { Resource = storedResource, OwnerId = ownerId, FencingToken = fencingToken },
                    null,
                    _options.CommandTimeoutSeconds,
                    cancellationToken).ConfigureAwait(false);
                return rows > 0;
            }
        }

        internal bool ReleaseOnce(string storedResource, string ownerId, long fencingToken)
        {
            using (DbConnection connection = _options.CreateConnection())
            {
                connection.Open();
                int rows = SqlExecution.Scalar<int>(
                    connection,
                    Statements.ReleaseLease,
                    new { Resource = storedResource, OwnerId = ownerId, FencingToken = fencingToken },
                    _options.CommandTimeoutSeconds);
                return rows > 0;
            }
        }
    }

    /// <summary>
    /// Handle of a lease acquired through <see cref="SqlServerLeaseLockProvider"/>.
    /// </summary>
    public sealed class SqlServerLeaseLockHandle : IDistributedLockHandle
    {
        private readonly SqlServerLeaseLockProvider _provider;
        private readonly TimeSpan _leaseDuration;
        private readonly int _leaseMs;
        private readonly CancellationTokenSource _lostCts = new CancellationTokenSource();
        private readonly CancellationTokenSource _stopCts = new CancellationTokenSource();
        private long _localExpiryTicks;
        private int _released;
        private int _lost;
        private Task _renewalTask = Task.CompletedTask;

        internal SqlServerLeaseLockHandle(
            SqlServerLeaseLockProvider provider,
            string resource,
            string storedResource,
            string ownerId,
            long fencingToken,
            TimeSpan leaseDuration,
            DateTime acquiredAtUtc)
        {
            _provider = provider;
            Resource = resource;
            StoredResource = storedResource;
            OwnerId = ownerId;
            FencingToken = fencingToken;
            _leaseDuration = leaseDuration;
            _leaseMs = (int)Math.Ceiling(leaseDuration.TotalMilliseconds);
            _localExpiryTicks = (acquiredAtUtc + leaseDuration).Ticks;
        }

        /// <inheritdoc />
        public string Resource { get; }

        /// <summary>Gets the resource name stored in the lease table (hashed when longer than 255 characters).</summary>
        public string StoredResource { get; }

        /// <inheritdoc />
        public string OwnerId { get; }

        /// <inheritdoc />
        public long FencingToken { get; }

        /// <inheritdoc />
        public CancellationToken LostToken => _lostCts.Token;

        /// <summary>Gets the locally estimated lease expiry (UTC), measured from the start of the last successful acquire or renew.</summary>
        public DateTime LeaseExpiresAtUtc => new DateTime(Interlocked.Read(ref _localExpiryTicks), DateTimeKind.Utc);

        /// <inheritdoc />
        public bool IsHeld =>
            Volatile.Read(ref _released) == 0 &&
            Volatile.Read(ref _lost) == 0 &&
            _provider.Options.GetUtcNow() < LeaseExpiresAtUtc;

        /// <summary>
        /// Renews the lease once. Returns <see langword="false"/> and cancels <see cref="LostToken"/> when ownership has been lost.
        /// Exceptions from the database propagate without marking the lease as lost.
        /// </summary>
        public async Task<bool> RenewAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _released) != 0 || Volatile.Read(ref _lost) != 0)
            {
                return false;
            }

            DateTime attemptStartedUtc = _provider.Options.GetUtcNow();
            bool renewed = await _provider.RenewOnceAsync(StoredResource, OwnerId, FencingToken, _leaseMs, cancellationToken).ConfigureAwait(false);
            if (renewed)
            {
                Interlocked.Exchange(ref _localExpiryTicks, (attemptStartedUtc + _leaseDuration).Ticks);
                return true;
            }

            MarkLost();
            return false;
        }

        /// <inheritdoc />
        public async Task ReleaseAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            _stopCts.Cancel();
            try
            {
                if (Volatile.Read(ref _lost) == 0)
                {
                    await _provider.ReleaseOnceAsync(StoredResource, OwnerId, FencingToken, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                CancelLost();
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            _stopCts.Cancel();
            try
            {
                if (Volatile.Read(ref _lost) == 0)
                {
                    _provider.ReleaseOnce(StoredResource, OwnerId, FencingToken);
                }
            }
            catch
            {
                // Swallowed: the lease expires on its own and its fencing token is already superseded on the next acquisition.
            }
            finally
            {
                CancelLost();
            }
        }

        internal Task RenewalTask => _renewalTask;

        internal void StartRenewal(TimeSpan interval)
        {
            _renewalTask = Task.Run(() => RenewLoopAsync(interval));
        }

        private async Task RenewLoopAsync(TimeSpan interval)
        {
            CancellationToken stop = _stopCts.Token;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(interval, stop).ConfigureAwait(false);
                    TimeSpan remaining = LeaseExpiresAtUtc - _provider.Options.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        MarkLost();
                        return;
                    }

                    using (CancellationTokenSource renewCts = CancellationTokenSource.CreateLinkedTokenSource(stop))
                    {
                        renewCts.CancelAfter(remaining);
                        if (!await RenewAsync(renewCts.Token).ConfigureAwait(false))
                        {
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    // Transient failure or renewal timed out past lease expiry.
                    if (_provider.Options.GetUtcNow() >= LeaseExpiresAtUtc)
                    {
                        MarkLost();
                        return;
                    }
                }
            }
        }

        private void MarkLost()
        {
            if (Interlocked.Exchange(ref _lost, 1) == 0)
            {
                CancelLost();
            }
        }

        private void CancelLost()
        {
            try
            {
                _lostCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Not expected: the source is never disposed.
            }
        }
    }
}
