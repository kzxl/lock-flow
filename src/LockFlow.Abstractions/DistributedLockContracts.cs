using System;
using System.Threading;

namespace LockFlow.Abstractions
{
    /// <summary>
    /// Mode used by session-based or transaction-based distributed locks.
    /// </summary>
    public enum LockMode
    {
        /// <summary>Exclusive lock held until released or lease expiry.</summary>
        Exclusive = 0,

        /// <summary>Shared lock allowing concurrent readers.</summary>
        Shared = 1
    }

    /// <summary>
    /// Represents an acquired distributed lock with an optional monotonic fencing token.
    /// </summary>
    public interface IDistributedLockHandle : IDisposable
    {
        /// <summary>Gets the logical resource name that is locked.</summary>
        string Resource { get; }

        /// <summary>Gets the unique identifier of the lock owner.</summary>
        string OwnerId { get; }

        /// <summary>
        /// Gets the monotonically increasing fencing token assigned on acquisition (0 when unsupported by provider).
        /// </summary>
        long FencingToken { get; }

        /// <summary>
        /// Gets a cancellation token signaled when the lock lease is lost or fails to renew.
        /// </summary>
        CancellationToken LostToken { get; }

        /// <summary>Gets a value indicating whether the lock is still believed to be held.</summary>
        bool IsHeld { get; }

        /// <summary>Explicitly releases the lock.</summary>
        System.Threading.Tasks.Task ReleaseAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Provides distributed mutual exclusion locks across threads and nodes.
    /// </summary>
    public interface IDistributedLockProvider
    {
        /// <summary>
        /// Attempts to acquire a lock on <paramref name="resource"/> within <paramref name="waitTimeout"/>.
        /// Returns <see langword="null"/> when the lock could not be acquired before the timeout elapsed.
        /// </summary>
        System.Threading.Tasks.Task<IDistributedLockHandle?> TryAcquireAsync(
            string resource,
            TimeSpan leaseDuration,
            TimeSpan waitTimeout,
            LockMode mode = LockMode.Exclusive,
            CancellationToken cancellationToken = default);
    }
}
