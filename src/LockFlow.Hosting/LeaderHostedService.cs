using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LockFlow.Abstractions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LockFlow.Hosting
{
    /// <summary>
    /// Background service that runs an <see cref="ILeaderElector"/> for the lifetime of the host.
    /// </summary>
    public sealed class LeaderHostedService : BackgroundService
    {
        private static readonly Action<ILogger, long, Exception?> LogBecameLeader =
            LoggerMessage.Define<long>(LogLevel.Information, new EventId(1, "LeadershipAcquired"), "Leadership acquired with fencing token {FencingToken}.");

        private static readonly Action<ILogger, long, Exception?> LogLostLeader =
            LoggerMessage.Define<long>(LogLevel.Information, new EventId(2, "LeadershipReleased"), "Leadership with fencing token {FencingToken} ended.");

        private static readonly Action<ILogger, Exception?> LogLeaderWorkFailed =
            LoggerMessage.Define(LogLevel.Error, new EventId(3, "LeaderWorkFailed"), "Leader work failed; leadership is relinquished and will be retried.");

        private readonly Func<CancellationToken, long, Task> _onBecameLeader;
        private readonly ILogger _logger;

        /// <summary>Initializes a new instance.</summary>
        public LeaderHostedService(ILeaderElector elector, Func<CancellationToken, long, Task> onBecameLeader, ILogger<LeaderHostedService>? logger = null)
        {
            Elector = elector ?? throw new ArgumentNullException(nameof(elector));
            _onBecameLeader = onBecameLeader ?? throw new ArgumentNullException(nameof(onBecameLeader));
            _logger = (ILogger?)logger ?? NullLogger.Instance;
        }

        /// <summary>Gets the elector driven by this service.</summary>
        public ILeaderElector Elector { get; }

        /// <inheritdoc />
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Elector.RunAsync(RunAsLeaderAsync, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown.
            }
        }

        private async Task RunAsLeaderAsync(CancellationToken leadershipToken, long fencingToken)
        {
            LogBecameLeader(_logger, fencingToken, null);
            try
            {
                await _onBecameLeader(leadershipToken, fencingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (leadershipToken.IsCancellationRequested)
            {
                // Leadership lost or host stopping.
            }
            catch (Exception ex)
            {
                LogLeaderWorkFailed(_logger, ex);
                throw;
            }
            finally
            {
                LogLostLeader(_logger, fencingToken, null);
            }
        }
    }

    /// <summary>
    /// Health check that acquires and releases a probe lock through the registered <see cref="IDistributedLockProvider"/>.
    /// </summary>
    /// <remarks>
    /// Healthy when the probe lock is acquired, Degraded when it is contended past the wait timeout, Unhealthy when the provider fails.
    /// Register it with <c>services.AddHealthChecks().AddCheck&lt;LockHealthCheck&gt;("lockflow")</c>.
    /// </remarks>
    public sealed class LockHealthCheck : IHealthCheck
    {
        /// <summary>Prefix of the probe resource; the machine name is appended.</summary>
        public const string ResourcePrefix = "lockflow:health:";

        private readonly IDistributedLockProvider _provider;
        private readonly TimeSpan _leaseDuration;
        private readonly TimeSpan _waitTimeout;

        /// <summary>Initializes a new instance.</summary>
        public LockHealthCheck(IDistributedLockProvider provider, string? resource = null, TimeSpan? leaseDuration = null, TimeSpan? waitTimeout = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            Resource = string.IsNullOrWhiteSpace(resource) ? ResourcePrefix + Environment.MachineName : resource!;
            _leaseDuration = leaseDuration ?? TimeSpan.FromSeconds(15);
            _waitTimeout = waitTimeout ?? TimeSpan.FromSeconds(2);
        }

        /// <summary>Gets the probe resource.</summary>
        public string Resource { get; }

        /// <inheritdoc />
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            try
            {
                IDistributedLockHandle? handle = await _provider
                    .TryAcquireAsync(Resource, _leaseDuration, _waitTimeout, LockMode.Exclusive, cancellationToken)
                    .ConfigureAwait(false);

                if (handle is null)
                {
                    return HealthCheckResult.Degraded("Probe lock '" + Resource + "' is contended.");
                }

                using (handle)
                {
                    long token = handle.FencingToken;
                    await handle.ReleaseAsync(cancellationToken).ConfigureAwait(false);
                    var data = new Dictionary<string, object> { ["fencingToken"] = token };
                    return HealthCheckResult.Healthy("Probe lock acquired and released.", data);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new HealthCheckResult(context?.Registration?.FailureStatus ?? HealthStatus.Unhealthy, "Lock provider failed.", ex);
            }
        }
    }
}
