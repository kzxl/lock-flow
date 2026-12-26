using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LockFlow.Abstractions;
using LockFlow.Core;
using LockFlow.SqlServer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LockFlow.Hosting
{
    /// <summary>
    /// Selects which SQL Server lock implementation backs <see cref="IDistributedLockProvider"/>.
    /// </summary>
    public enum SqlServerLockStrategy
    {
        /// <summary>Lease table with monotonic fencing tokens and background renewal (recommended).</summary>
        Lease = 0,

        /// <summary>Session-scoped <c>sp_getapplock</c> on a dedicated connection.</summary>
        AppLock = 1
    }

    /// <summary>
    /// Fluent configuration for LockFlow services. Registrations are applied in a fixed, safe order when
    /// <see cref="ServiceCollectionExtensions.AddLockFlow"/> completes: backend, schema initialization, health check, leader electors.
    /// </summary>
    public sealed class LockFlowBuilder
    {
        private readonly List<LeaderRegistration> _leaders = new List<LeaderRegistration>();
        private Action<IServiceCollection>? _backend;
        private bool _ensureSchemaOnStartup;

        internal LockFlowBuilder(IServiceCollection services)
        {
            Services = services;
        }

        /// <summary>Gets the underlying service collection.</summary>
        public IServiceCollection Services { get; }

        /// <summary>Uses the in-memory lock provider and sequence generator (single node or tests).</summary>
        public LockFlowBuilder UseInMemory(Func<DateTime>? utcNowProvider = null)
        {
            SetBackend(services =>
            {
                services.AddSingleton(_ => new InMemoryDistributedLockProvider(utcNowProvider));
                services.AddSingleton<IDistributedLockProvider>(sp => sp.GetRequiredService<InMemoryDistributedLockProvider>());
                services.AddSingleton(_ => new InMemorySequenceGenerator(utcNowProvider));
                services.AddSingleton<ISequenceGenerator>(sp => sp.GetRequiredService<InMemorySequenceGenerator>());
            });
            return this;
        }

        /// <summary>Uses SQL Server with the given connection string.</summary>
        public LockFlowBuilder UseSqlServer(string connectionString, SqlServerLockStrategy strategy = SqlServerLockStrategy.Lease)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ArgumentException("Connection string must not be empty.", nameof(connectionString));
            }

            return UseSqlServer(options => options.ConnectionString = connectionString, strategy);
        }

        /// <summary>Uses SQL Server configured by <paramref name="configure"/>. Options are validated immediately.</summary>
        public LockFlowBuilder UseSqlServer(Action<SqlServerLockOptions> configure, SqlServerLockStrategy strategy = SqlServerLockStrategy.Lease)
        {
            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            var options = new SqlServerLockOptions();
            configure(options);
            options.Validate();

            SetBackend(services =>
            {
                services.AddSingleton(options);
                services.AddSingleton(_ => new SqlServerLeaseLockProvider(options));
                services.AddSingleton(_ => new SqlServerAppLockProvider(options));
                services.AddSingleton(_ => new SqlServerSequenceGenerator(options));
                if (strategy == SqlServerLockStrategy.AppLock)
                {
                    services.AddSingleton<IDistributedLockProvider>(sp => sp.GetRequiredService<SqlServerAppLockProvider>());
                }
                else
                {
                    services.AddSingleton<IDistributedLockProvider>(sp => sp.GetRequiredService<SqlServerLeaseLockProvider>());
                }

                services.AddSingleton<ISequenceGenerator>(sp => sp.GetRequiredService<SqlServerSequenceGenerator>());
                services.AddSingleton<ILockFlowSchemaInitializer>(sp => sp.GetRequiredService<SqlServerLeaseLockProvider>());
                services.AddSingleton<ILockFlowSchemaInitializer>(sp => sp.GetRequiredService<SqlServerSequenceGenerator>());
            });
            return this;
        }

        /// <summary>
        /// Registers a leader elector for <paramref name="resource"/> plus a <see cref="LeaderHostedService"/> that runs it.
        /// The elector is also available as a keyed <see cref="ILeaderElector"/> (key = resource); the first one registered
        /// is additionally exposed as the unkeyed <see cref="ILeaderElector"/>.
        /// </summary>
        /// <param name="resource">Lock resource that represents leadership.</param>
        /// <param name="onBecameLeader">
        /// Work executed while leader. It should run until the supplied token is canceled; returning early relinquishes leadership.
        /// </param>
        /// <param name="leaseDuration">Leadership lease duration (default 30 seconds).</param>
        /// <param name="retryInterval">Delay between acquisition attempts (default 3 seconds).</param>
        public LockFlowBuilder AddLeaderElector(
            string resource,
            Func<IServiceProvider, CancellationToken, long, Task> onBecameLeader,
            TimeSpan? leaseDuration = null,
            TimeSpan? retryInterval = null)
        {
            if (string.IsNullOrWhiteSpace(resource))
            {
                throw new ArgumentException("Resource must not be empty.", nameof(resource));
            }

            if (onBecameLeader is null)
            {
                throw new ArgumentNullException(nameof(onBecameLeader));
            }

            foreach (LeaderRegistration existing in _leaders)
            {
                if (string.Equals(existing.Resource, resource, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("A leader elector for resource '" + resource + "' is already registered.");
                }
            }

            _leaders.Add(new LeaderRegistration(resource, onBecameLeader, leaseDuration, retryInterval));
            return this;
        }

        /// <summary>Creates the SQL Server schema and tables during host startup, before leader electors start.</summary>
        public LockFlowBuilder EnsureSchemaOnStartup()
        {
            _ensureSchemaOnStartup = true;
            return this;
        }

        internal void Apply()
        {
            if (_backend is null)
            {
                throw new InvalidOperationException("No LockFlow backend configured. Call UseInMemory() or UseSqlServer(...).");
            }

            _backend(Services);

            if (_ensureSchemaOnStartup)
            {
                Services.AddSingleton<IHostedService>(sp => new SchemaInitializerHostedService(sp.GetServices<ILockFlowSchemaInitializer>()));
            }

            Services.TryAddSingleton(sp => new LockHealthCheck(sp.GetRequiredService<IDistributedLockProvider>()));

            foreach (LeaderRegistration leader in _leaders)
            {
                LeaderRegistration registration = leader;
                Services.AddKeyedSingleton<ILeaderElector>(
                    registration.Resource,
                    (sp, _) => new LeaderElector(
                        sp.GetRequiredService<IDistributedLockProvider>(),
                        registration.Resource,
                        registration.LeaseDuration,
                        registration.RetryInterval));
                Services.TryAddSingleton<ILeaderElector>(sp => sp.GetRequiredKeyedService<ILeaderElector>(registration.Resource));
                Services.AddSingleton<IHostedService>(sp => new LeaderHostedService(
                    sp.GetRequiredKeyedService<ILeaderElector>(registration.Resource),
                    (ct, token) => registration.OnBecameLeader(sp, ct, token),
                    sp.GetService<ILoggerFactory>()?.CreateLogger<LeaderHostedService>() ?? NullLogger<LeaderHostedService>.Instance));
            }
        }

        private void SetBackend(Action<IServiceCollection> backend)
        {
            if (_backend is not null)
            {
                throw new InvalidOperationException("A LockFlow backend is already configured.");
            }

            _backend = backend;
        }

        private sealed class LeaderRegistration
        {
            public LeaderRegistration(string resource, Func<IServiceProvider, CancellationToken, long, Task> onBecameLeader, TimeSpan? leaseDuration, TimeSpan? retryInterval)
            {
                Resource = resource;
                OnBecameLeader = onBecameLeader;
                LeaseDuration = leaseDuration;
                RetryInterval = retryInterval;
            }

            public string Resource { get; }
            public Func<IServiceProvider, CancellationToken, long, Task> OnBecameLeader { get; }
            public TimeSpan? LeaseDuration { get; }
            public TimeSpan? RetryInterval { get; }
        }
    }

    /// <summary>
    /// Dependency injection entry points for LockFlow.
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>Registers LockFlow services configured by <paramref name="configure"/>.</summary>
        public static IServiceCollection AddLockFlow(this IServiceCollection services, Action<LockFlowBuilder> configure)
        {
            if (services is null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            if (configure is null)
            {
                throw new ArgumentNullException(nameof(configure));
            }

            var builder = new LockFlowBuilder(services);
            configure(builder);
            builder.Apply();
            return services;
        }
    }

    /// <summary>
    /// Runs every registered <see cref="ILockFlowSchemaInitializer"/> when the host starts.
    /// </summary>
    public sealed class SchemaInitializerHostedService : IHostedService
    {
        private readonly IEnumerable<ILockFlowSchemaInitializer> _initializers;

        /// <summary>Initializes a new instance.</summary>
        public SchemaInitializerHostedService(IEnumerable<ILockFlowSchemaInitializer> initializers)
        {
            _initializers = initializers ?? throw new ArgumentNullException(nameof(initializers));
        }

        /// <inheritdoc />
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            foreach (ILockFlowSchemaInitializer initializer in _initializers)
            {
                await initializer.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
