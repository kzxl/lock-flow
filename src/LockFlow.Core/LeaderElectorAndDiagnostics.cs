using System;
using System.Threading;
using System.Threading.Tasks;
using LockFlow.Abstractions;

namespace LockFlow.Core
{
    /// <summary>
    /// Runs a distributed leader election loop backed by an <see cref="IDistributedLockProvider"/>.
    /// </summary>
    public sealed class LeaderElector : ILeaderElector
    {
        private readonly IDistributedLockProvider _lockProvider;
        private readonly string _resource;
        private readonly TimeSpan _leaseDuration;
        private readonly TimeSpan _retryInterval;
        private int _isLeader;
        private int _running;
        private long _fencingToken;
        private readonly object _tokenGate = new object();
        private CancellationToken _lostToken = CancellationToken.None;

        public LeaderElector(
            IDistributedLockProvider lockProvider,
            string resource,
            TimeSpan? leaseDuration = null,
            TimeSpan? retryInterval = null)
        {
            _lockProvider = lockProvider ?? throw new ArgumentNullException(nameof(lockProvider));
            if (string.IsNullOrWhiteSpace(resource)) throw new ArgumentException("Resource must not be empty.", nameof(resource));
            _resource = resource;
            _leaseDuration = leaseDuration ?? TimeSpan.FromSeconds(30);
            _retryInterval = retryInterval ?? TimeSpan.FromSeconds(3);
            if (_leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
            if (_retryInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retryInterval));
        }

        public bool IsLeader => Volatile.Read(ref _isLeader) == 1;
        public long FencingToken => Interlocked.Read(ref _fencingToken);
        public CancellationToken LeadershipLostToken
        {
            get
            {
                lock (_tokenGate)
                {
                    return _lostToken;
                }
            }
        }

        public async Task RunAsync(Func<CancellationToken, long, Task> onBecameLeader, CancellationToken cancellationToken = default)
        {
            if (onBecameLeader is null) throw new ArgumentNullException(nameof(onBecameLeader));
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                throw new InvalidOperationException("LeaderElector.RunAsync is already running.");
            }

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    IDistributedLockHandle? handle = null;
                    try
                    {
                        handle = await _lockProvider
                            .TryAcquireAsync(_resource, _leaseDuration, TimeSpan.Zero, LockMode.Exclusive, cancellationToken)
                            .ConfigureAwait(false);

                        if (handle is null)
                        {
                            await Task.Delay(_retryInterval, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        using (handle)
                        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handle.LostToken))
                        {
                            lock (_tokenGate)
                            {
                                _lostToken = linked.Token;
                            }
                            Interlocked.Exchange(ref _fencingToken, handle.FencingToken);
                            Volatile.Write(ref _isLeader, 1);
                            try
                            {
                                await onBecameLeader(linked.Token, handle.FencingToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                Volatile.Write(ref _isLeader, 0);
                                Interlocked.Exchange(ref _fencingToken, 0);
                                lock (_tokenGate)
                                {
                                    _lostToken = CancellationToken.None;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch
                    {
                        try
                        {
                            await Task.Delay(_retryInterval, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        }
    }

    /// <summary>
    /// Lightweight OpenTelemetry diagnostics for LockFlow (active on .NET 8+, no-op on netstandard2.0).
    /// </summary>
    public static class LockDiagnostics
    {
        public const string ActivitySourceName = "LockFlow";
        public const string MeterName = "LockFlow";

#if NET8_0_OR_GREATER
        private static readonly System.Diagnostics.Metrics.Meter Meter = new System.Diagnostics.Metrics.Meter(MeterName);
        private static readonly System.Diagnostics.Metrics.Counter<long> AcquireCounter =
            Meter.CreateCounter<long>("lockflow.acquires");
        private static readonly System.Diagnostics.Metrics.Counter<long> SequenceCounter =
            Meter.CreateCounter<long>("lockflow.sequences.allocated");
#endif

        internal static void RecordAcquire(string outcome)
        {
#if NET8_0_OR_GREATER
            AcquireCounter.Add(1, new System.Collections.Generic.KeyValuePair<string, object?>("lockflow.outcome", outcome));
#endif
        }

        internal static void RecordSequenceAllocated()
        {
#if NET8_0_OR_GREATER
            SequenceCounter.Add(1);
#endif
        }
    }
}
