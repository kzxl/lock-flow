using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using LockFlow.Abstractions;
using LockFlow.Core;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Atomic, concurrency-safe <see cref="ISequenceGenerator"/> backed by a single-row-per-bucket counter table.
    /// </summary>
    /// <remarks>
    /// Each allocation runs <c>UPDATE ... WITH (UPDLOCK, HOLDLOCK)</c> followed by an <c>INSERT</c> only for a new bucket.
    /// Business tables are never scanned (no <c>MAX(...)</c> lookups). A concurrent first insert that hits
    /// a duplicate-key error (2627 or 2601) is retried transparently.
    /// </remarks>
    public sealed class SqlServerSequenceGenerator : ISequenceGenerator, ILockFlowSchemaInitializer
    {
        /// <summary>Maximum number of retries after a duplicate-key error on bucket creation.</summary>
        public const int MaxDuplicateKeyRetries = 3;

        private readonly SqlServerLockOptions _options;

        /// <summary>Initializes a new generator.</summary>
        public SqlServerSequenceGenerator(SqlServerLockOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            Statements = new SqlServerLockStatements(options);
        }

        /// <summary>Gets the statements issued by this generator.</summary>
        public SqlServerLockStatements Statements { get; }

        /// <inheritdoc />
        public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
        {
            using (DbConnection connection = await SqlExecution.OpenAsync(_options, cancellationToken).ConfigureAwait(false))
            {
                await SqlExecution.ExecuteAsync(connection, Statements.EnsureSchema, _options.CommandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
                await SqlExecution.ExecuteAsync(connection, Statements.EnsureSequenceTable, _options.CommandTimeoutSeconds, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public async Task<SequenceAllocation> NextAsync(
            SequenceOptions options,
            DateTime? utcReference = null,
            CancellationToken cancellationToken = default)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            options.Validate();
            cancellationToken.ThrowIfCancellationRequested();

            DateTime now = utcReference?.ToUniversalTime() ?? _options.GetUtcNow();
            string bucketKey = SequenceTemplate.BuildBucketKey(options, now);
            if (bucketKey.Length > SqlServerLockStatements.MaxBucketKeyLength)
            {
                throw new ArgumentException(
                    "The sequence bucket key exceeds " + SqlServerLockStatements.MaxBucketKeyLength.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " characters; shorten Name or Scope.",
                    nameof(options));
            }

            // Validate the template before allocating so an invalid template never burns a counter value.
            SequenceTemplate.Format(options, options.StartAt, now);

            long value = await AllocateAsync(bucketKey, options.StartAt, options.IncrementBy, cancellationToken).ConfigureAwait(false);
            return new SequenceAllocation
            {
                Value = value,
                BucketKey = bucketKey,
                Formatted = SequenceTemplate.Format(options, value, now)
            };
        }

        private async Task<long> AllocateAsync(string bucketKey, long startAt, long incrementBy, CancellationToken cancellationToken)
        {
            int attempt = 0;
            while (true)
            {
                try
                {
                    using (DbConnection connection = await SqlExecution.OpenAsync(_options, cancellationToken).ConfigureAwait(false))
                    {
                        long? value = await SqlExecution.ScalarAsync<long?>(
                            connection,
                            Statements.NextSequenceValue,
                            new { BucketKey = bucketKey, StartAt = startAt, IncrementBy = incrementBy },
                            null,
                            _options.CommandTimeoutSeconds,
                            cancellationToken).ConfigureAwait(false);

                        if (!value.HasValue)
                        {
                            throw new InvalidOperationException("The sequence statement returned no value for bucket '" + bucketKey + "'.");
                        }

                        return value.Value;
                    }
                }
                catch (Exception ex) when (attempt < MaxDuplicateKeyRetries && SqlExecution.IsDuplicateKey(ex))
                {
                    // A concurrent caller created the bucket first; the retry takes the UPDATE path.
                    attempt++;
                }
            }
        }
    }
}
