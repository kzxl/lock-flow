using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using LockFlow.Abstractions;

namespace LockFlow.Core
{
    /// <summary>
    /// Thread-safe in-memory <see cref="IDistributedLockProvider"/> for unit tests and single-node deployments.
    /// </summary>
    public sealed class InMemoryDistributedLockProvider : IDistributedLockProvider
    {
        private readonly ConcurrentDictionary<string, LockSlot> _slots = new ConcurrentDictionary<string, LockSlot>(StringComparer.Ordinal);
        private long _nextFencingToken;
        private readonly Func<DateTime> _clock;

        public InMemoryDistributedLockProvider(Func<DateTime>? utcNowProvider = null)
        {
            _clock = utcNowProvider ?? (() => DateTime.UtcNow);
        }

        public async Task<IDistributedLockHandle?> TryAcquireAsync(
            string resource,
            TimeSpan leaseDuration,
            TimeSpan waitTimeout,
            LockMode mode = LockMode.Exclusive,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(resource)) throw new ArgumentException("Resource must not be empty.", nameof(resource));
            if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
            if (waitTimeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(waitTimeout));

            LockSlot slot = _slots.GetOrAdd(resource, _ => new LockSlot());
            bool acquired = await slot.Semaphore.WaitAsync(waitTimeout, cancellationToken).ConfigureAwait(false);
            if (!acquired)
            {
                LockDiagnostics.RecordAcquire(outcome: "timeout");
                return null;
            }

            long token = Interlocked.Increment(ref _nextFencingToken);
            string ownerId = Environment.MachineName + "-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            LockDiagnostics.RecordAcquire(outcome: "acquired");
            return new InMemoryLockHandle(resource, ownerId, token, slot);
        }

        private sealed class LockSlot
        {
            public SemaphoreSlim Semaphore { get; } = new SemaphoreSlim(1, 1);
        }

        private sealed class InMemoryLockHandle : IDistributedLockHandle
        {
            private readonly LockSlot _slot;
            private readonly CancellationTokenSource _lostCts = new CancellationTokenSource();
            private int _released;

            public InMemoryLockHandle(string resource, string ownerId, long fencingToken, LockSlot slot)
            {
                Resource = resource;
                OwnerId = ownerId;
                FencingToken = fencingToken;
                _slot = slot;
            }

            public string Resource { get; }
            public string OwnerId { get; }
            public long FencingToken { get; }
            public CancellationToken LostToken => _lostCts.Token;
            public bool IsHeld => Volatile.Read(ref _released) == 0;

            public Task ReleaseAsync(CancellationToken cancellationToken = default)
            {
                ReleaseCore();
                return Task.CompletedTask;
            }

            public void Dispose()
            {
                ReleaseCore();
                _lostCts.Dispose();
            }

            private void ReleaseCore()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    _lostCts.Cancel();
                    _slot.Semaphore.Release();
                }
            }
        }
    }

    /// <summary>
    /// Thread-safe in-memory <see cref="ISequenceGenerator"/> for unit tests and single-node deployments.
    /// </summary>
    public sealed class InMemorySequenceGenerator : ISequenceGenerator
    {
        private readonly ConcurrentDictionary<string, Counter> _counters = new ConcurrentDictionary<string, Counter>(StringComparer.Ordinal);
        private readonly Func<DateTime> _clock;

        public InMemorySequenceGenerator(Func<DateTime>? utcNowProvider = null)
        {
            _clock = utcNowProvider ?? (() => DateTime.UtcNow);
        }

        public Task<SequenceAllocation> NextAsync(
            SequenceOptions options,
            DateTime? utcReference = null,
            CancellationToken cancellationToken = default)
        {
            if (options is null) throw new ArgumentNullException(nameof(options));
            options.Validate();
            cancellationToken.ThrowIfCancellationRequested();

            DateTime now = utcReference?.ToUniversalTime() ?? _clock();
            string bucket = SequenceTemplate.BuildBucketKey(options, now);
            Counter counter = _counters.GetOrAdd(bucket, _ => new Counter(options.StartAt - options.IncrementBy));

            long next;
            lock (counter.Gate)
            {
                counter.Value += options.IncrementBy;
                next = counter.Value;
            }

            LockDiagnostics.RecordSequenceAllocated();
            return Task.FromResult(new SequenceAllocation
            {
                Value = next,
                BucketKey = bucket,
                Formatted = SequenceTemplate.Format(options, next, now)
            });
        }

        private sealed class Counter
        {
            public readonly object Gate = new object();
            public long Value;

            public Counter(long initial) => Value = initial;
        }
    }
}
