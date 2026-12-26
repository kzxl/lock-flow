using System;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Configuration shared by the SQL Server lock providers and the sequence generator.
    /// </summary>
    public sealed class SqlServerLockOptions
    {
        /// <summary>Longest constraint prefix prepended to table names (<c>PK_</c>).</summary>
        internal const int ConstraintPrefixLength = 3;

        /// <summary>Gets or sets the SQL Server connection string (required unless <see cref="ConnectionFactory"/> is set).</summary>
        public string ConnectionString { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets an optional factory creating unopened connections. When set, it takes precedence over <see cref="ConnectionString"/>.
        /// </summary>
        public Func<DbConnection>? ConnectionFactory { get; set; }

        /// <summary>Gets or sets the schema that owns the LockFlow tables.</summary>
        public string SchemaName { get; set; } = "dbo";

        /// <summary>Gets or sets an optional prefix prepended to every LockFlow table name.</summary>
        public string TablePrefix { get; set; } = string.Empty;

        /// <summary>Gets or sets the lease table name (without prefix).</summary>
        public string LeaseTableName { get; set; } = "LockLeases";

        /// <summary>Gets or sets the sequence counter table name (without prefix).</summary>
        public string SequenceTableName { get; set; } = "LockSequences";

        /// <summary>Gets or sets the command timeout, in seconds, applied to every statement.</summary>
        public int CommandTimeoutSeconds { get; set; } = 30;

        /// <summary>Gets or sets an optional UTC clock used for local lease tracking and sequence bucket selection.</summary>
        public Func<DateTime>? UtcNowProvider { get; set; }

        /// <summary>Gets the effective lease table name including <see cref="TablePrefix"/>.</summary>
        public string EffectiveLeaseTableName => (TablePrefix ?? string.Empty) + LeaseTableName;

        /// <summary>Gets the effective sequence table name including <see cref="TablePrefix"/>.</summary>
        public string EffectiveSequenceTableName => (TablePrefix ?? string.Empty) + SequenceTableName;

        /// <summary>Validates option invariants and throws on the first violation.</summary>
        public void Validate()
        {
            if (ConnectionFactory is null && string.IsNullOrWhiteSpace(ConnectionString))
            {
                throw new ArgumentException("Either ConnectionString or ConnectionFactory must be configured.", nameof(ConnectionString));
            }

            SqlIdentifier.Validate(SchemaName, nameof(SchemaName));

            if (!string.IsNullOrEmpty(TablePrefix))
            {
                SqlIdentifier.Validate(TablePrefix, nameof(TablePrefix), ConstraintPrefixLength);
            }

            if (string.IsNullOrEmpty(LeaseTableName))
            {
                throw new ArgumentException("LeaseTableName must not be empty.", nameof(LeaseTableName));
            }

            if (string.IsNullOrEmpty(SequenceTableName))
            {
                throw new ArgumentException("SequenceTableName must not be empty.", nameof(SequenceTableName));
            }

            SqlIdentifier.Validate(EffectiveLeaseTableName, nameof(LeaseTableName), ConstraintPrefixLength);
            SqlIdentifier.Validate(EffectiveSequenceTableName, nameof(SequenceTableName), ConstraintPrefixLength);

            if (string.Equals(EffectiveLeaseTableName, EffectiveSequenceTableName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("LeaseTableName and SequenceTableName must differ.", nameof(SequenceTableName));
            }

            if (CommandTimeoutSeconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(CommandTimeoutSeconds), "CommandTimeoutSeconds must be positive.");
            }
        }

        internal DbConnection CreateConnection()
        {
            if (ConnectionFactory is not null)
            {
                return ConnectionFactory() ?? throw new InvalidOperationException("ConnectionFactory returned null.");
            }

            return new SqlConnection(ConnectionString);
        }

        internal DateTime GetUtcNow()
        {
            return UtcNowProvider?.Invoke() ?? DateTime.UtcNow;
        }
    }
}
