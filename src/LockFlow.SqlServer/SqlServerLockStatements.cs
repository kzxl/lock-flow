using System;
using System.Collections.Generic;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Builds every DDL and DML statement issued by LockFlow against SQL Server.
    /// </summary>
    /// <remarks>
    /// All statements target SQL Server 2012 (compatibility level 110) or later. They deliberately avoid
    /// syntax introduced in later versions (see <see cref="ForbiddenSyntax"/>) so that compliance can be asserted by unit tests.
    /// Every identifier is validated by <see cref="SqlIdentifier"/>; every value is passed as a parameter.
    /// </remarks>
    public sealed class SqlServerLockStatements
    {
        /// <summary>Maximum stored resource length for <c>sp_getapplock</c> and lease rows.</summary>
        public const int MaxResourceLength = 255;

        /// <summary>Maximum bucket key length (450 Unicode characters = 900-byte index key limit on SQL Server 2012).</summary>
        public const int MaxBucketKeyLength = 450;

        /// <summary>Maximum owner identifier length stored in the lease table.</summary>
        public const int MaxOwnerIdLength = 128;

        /// <summary>
        /// Syntax fragments unavailable on SQL Server 2012 that must never appear in a LockFlow statement.
        /// </summary>
        public static readonly IReadOnlyList<string> ForbiddenSyntax = new[]
        {
            "CREATE OR ALTER",
            "TRIM(",
            "STRING_AGG",
            "STRING_SPLIT",
            "OPENJSON",
            "JSON_VALUE",
            "CONCAT_WS",
            "TRANSLATE(",
            "DROP TABLE IF EXISTS",
            "DROP PROCEDURE IF EXISTS",
            "DROP VIEW IF EXISTS",
            "DROP INDEX IF EXISTS",
            "GREATEST(",
            "LEAST("
        };

        /// <summary>
        /// Acquires an application lock and returns the <c>sp_getapplock</c> return code as a scalar.
        /// Parameters: <c>@Resource</c>, <c>@LockMode</c>, <c>@LockOwner</c>, <c>@LockTimeout</c>.
        /// </summary>
        public const string GetAppLock =
            "SET NOCOUNT ON;\n" +
            "DECLARE @ReturnCode INT;\n" +
            "EXEC @ReturnCode = sys.sp_getapplock @Resource = @Resource, @LockMode = @LockMode, @LockOwner = @LockOwner, @LockTimeout = @LockTimeout, @DbPrincipal = N'public';\n" +
            "SELECT @ReturnCode;";

        /// <summary>
        /// Releases an application lock and returns the <c>sp_releaseapplock</c> return code as a scalar.
        /// Parameters: <c>@Resource</c>, <c>@LockOwner</c>.
        /// </summary>
        public const string ReleaseAppLock =
            "SET NOCOUNT ON;\n" +
            "DECLARE @ReturnCode INT;\n" +
            "EXEC @ReturnCode = sys.sp_releaseapplock @Resource = @Resource, @LockOwner = @LockOwner, @DbPrincipal = N'public';\n" +
            "SELECT @ReturnCode;";

        /// <summary>Initializes the statements from validated <paramref name="options"/>.</summary>
        public SqlServerLockStatements(SqlServerLockOptions options)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            options.Validate();

            string schema = options.SchemaName;
            string leaseName = options.EffectiveLeaseTableName;
            string sequenceName = options.EffectiveSequenceTableName;

            QualifiedLeaseTable = SqlIdentifier.Quote(schema) + "." + SqlIdentifier.Quote(leaseName);
            QualifiedSequenceTable = SqlIdentifier.Quote(schema) + "." + SqlIdentifier.Quote(sequenceName);

            EnsureSchema =
                "IF SCHEMA_ID(N'" + schema + "') IS NULL\n" +
                "BEGIN\n" +
                "    EXEC(N'CREATE SCHEMA " + SqlIdentifier.Quote(schema) + "');\n" +
                "END;";

            EnsureLeaseTable =
                "IF OBJECT_ID(N'" + QualifiedLeaseTable + "', N'U') IS NULL\n" +
                "BEGIN\n" +
                "    CREATE TABLE " + QualifiedLeaseTable + " (\n" +
                "        [Resource] NVARCHAR(" + Num(MaxResourceLength) + ") NOT NULL,\n" +
                "        [OwnerId] NVARCHAR(" + Num(MaxOwnerIdLength) + ") NULL,\n" +
                "        [FencingToken] BIGINT NOT NULL,\n" +
                "        [ExpiresAtUtc] DATETIME2(3) NOT NULL,\n" +
                "        [AcquiredAtUtc] DATETIME2(3) NULL,\n" +
                "        CONSTRAINT " + SqlIdentifier.Quote("PK_" + leaseName) + " PRIMARY KEY CLUSTERED ([Resource])\n" +
                "    );\n" +
                "END;";

            EnsureSequenceTable =
                "IF OBJECT_ID(N'" + QualifiedSequenceTable + "', N'U') IS NULL\n" +
                "BEGIN\n" +
                "    CREATE TABLE " + QualifiedSequenceTable + " (\n" +
                "        [BucketKey] NVARCHAR(" + Num(MaxBucketKeyLength) + ") NOT NULL,\n" +
                "        [CurrentValue] BIGINT NOT NULL,\n" +
                "        [UpdatedAtUtc] DATETIME2(3) NOT NULL,\n" +
                "        CONSTRAINT " + SqlIdentifier.Quote("PK_" + sequenceName) + " PRIMARY KEY CLUSTERED ([BucketKey])\n" +
                "    );\n" +
                "END;";

            // Seeds the row under a key-range lock, then increments the fencing token atomically
            // only when the lease is free or expired. Returns the new fencing token, or NULL when held by another owner.
            AcquireLease =
                "SET NOCOUNT ON;\n" +
                "SET XACT_ABORT ON;\n" +
                "DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();\n" +
                "DECLARE @Token BIGINT = NULL;\n" +
                "BEGIN TRANSACTION;\n" +
                "IF NOT EXISTS (SELECT 1 FROM " + QualifiedLeaseTable + " WITH (UPDLOCK, HOLDLOCK) WHERE [Resource] = @Resource)\n" +
                "BEGIN\n" +
                "    INSERT INTO " + QualifiedLeaseTable + " ([Resource], [OwnerId], [FencingToken], [ExpiresAtUtc], [AcquiredAtUtc])\n" +
                "    VALUES (@Resource, NULL, 0, @Now, NULL);\n" +
                "END;\n" +
                "UPDATE " + QualifiedLeaseTable + " WITH (UPDLOCK, HOLDLOCK, ROWLOCK)\n" +
                "SET @Token = [FencingToken] = [FencingToken] + 1,\n" +
                "    [OwnerId] = @OwnerId,\n" +
                "    [ExpiresAtUtc] = DATEADD(MILLISECOND, @LeaseMilliseconds, @Now),\n" +
                "    [AcquiredAtUtc] = @Now\n" +
                "WHERE [Resource] = @Resource\n" +
                "  AND ([OwnerId] IS NULL OR [ExpiresAtUtc] <= @Now);\n" +
                "COMMIT TRANSACTION;\n" +
                "SELECT @Token;";

            // Extends the lease only while the caller still owns the exact fencing token and the lease has not expired.
            RenewLease =
                "SET NOCOUNT ON;\n" +
                "DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();\n" +
                "UPDATE " + QualifiedLeaseTable + " WITH (UPDLOCK, ROWLOCK)\n" +
                "SET [ExpiresAtUtc] = DATEADD(MILLISECOND, @LeaseMilliseconds, @Now)\n" +
                "WHERE [Resource] = @Resource\n" +
                "  AND [OwnerId] = @OwnerId\n" +
                "  AND [FencingToken] = @FencingToken\n" +
                "  AND [ExpiresAtUtc] > @Now;\n" +
                "SELECT @@ROWCOUNT;";

            // Clears ownership but keeps the row so the fencing token never moves backwards.
            ReleaseLease =
                "SET NOCOUNT ON;\n" +
                "UPDATE " + QualifiedLeaseTable + " WITH (UPDLOCK, ROWLOCK)\n" +
                "SET [OwnerId] = NULL,\n" +
                "    [ExpiresAtUtc] = SYSUTCDATETIME()\n" +
                "WHERE [Resource] = @Resource\n" +
                "  AND [OwnerId] = @OwnerId\n" +
                "  AND [FencingToken] = @FencingToken;\n" +
                "SELECT @@ROWCOUNT;";

            // Single-row counter: UPDATE first, INSERT only for a new bucket. Never scans business tables.
            NextSequenceValue =
                "SET NOCOUNT ON;\n" +
                "SET XACT_ABORT ON;\n" +
                "DECLARE @Value BIGINT = NULL;\n" +
                "BEGIN TRANSACTION;\n" +
                "UPDATE " + QualifiedSequenceTable + " WITH (UPDLOCK, HOLDLOCK, ROWLOCK)\n" +
                "SET @Value = [CurrentValue] = [CurrentValue] + @IncrementBy,\n" +
                "    [UpdatedAtUtc] = SYSUTCDATETIME()\n" +
                "WHERE [BucketKey] = @BucketKey;\n" +
                "IF @@ROWCOUNT = 0\n" +
                "BEGIN\n" +
                "    SET @Value = @StartAt;\n" +
                "    INSERT INTO " + QualifiedSequenceTable + " ([BucketKey], [CurrentValue], [UpdatedAtUtc])\n" +
                "    VALUES (@BucketKey, @Value, SYSUTCDATETIME());\n" +
                "END;\n" +
                "COMMIT TRANSACTION;\n" +
                "SELECT @Value;";
        }

        /// <summary>Gets the bracket-quoted, schema-qualified lease table name.</summary>
        public string QualifiedLeaseTable { get; }

        /// <summary>Gets the bracket-quoted, schema-qualified sequence table name.</summary>
        public string QualifiedSequenceTable { get; }

        /// <summary>Creates the configured schema when missing.</summary>
        public string EnsureSchema { get; }

        /// <summary>Creates the lease table when missing.</summary>
        public string EnsureLeaseTable { get; }

        /// <summary>Creates the sequence table when missing.</summary>
        public string EnsureSequenceTable { get; }

        /// <summary>Acquires a lease. Parameters: <c>@Resource</c>, <c>@OwnerId</c>, <c>@LeaseMilliseconds</c>. Returns the fencing token or NULL.</summary>
        public string AcquireLease { get; }

        /// <summary>Renews a lease. Parameters: <c>@Resource</c>, <c>@OwnerId</c>, <c>@FencingToken</c>, <c>@LeaseMilliseconds</c>. Returns affected rows.</summary>
        public string RenewLease { get; }

        /// <summary>Releases a lease. Parameters: <c>@Resource</c>, <c>@OwnerId</c>, <c>@FencingToken</c>. Returns affected rows.</summary>
        public string ReleaseLease { get; }

        /// <summary>Allocates the next counter value. Parameters: <c>@BucketKey</c>, <c>@StartAt</c>, <c>@IncrementBy</c>. Returns the value.</summary>
        public string NextSequenceValue { get; }

        /// <summary>Returns every statement keyed by a descriptive name, for auditing and compliance tests.</summary>
        public IReadOnlyList<KeyValuePair<string, string>> GetAllStatements()
        {
            return new[]
            {
                new KeyValuePair<string, string>(nameof(EnsureSchema), EnsureSchema),
                new KeyValuePair<string, string>(nameof(EnsureLeaseTable), EnsureLeaseTable),
                new KeyValuePair<string, string>(nameof(EnsureSequenceTable), EnsureSequenceTable),
                new KeyValuePair<string, string>(nameof(AcquireLease), AcquireLease),
                new KeyValuePair<string, string>(nameof(RenewLease), RenewLease),
                new KeyValuePair<string, string>(nameof(ReleaseLease), ReleaseLease),
                new KeyValuePair<string, string>(nameof(NextSequenceValue), NextSequenceValue),
                new KeyValuePair<string, string>(nameof(GetAppLock), GetAppLock),
                new KeyValuePair<string, string>(nameof(ReleaseAppLock), ReleaseAppLock)
            };
        }

        /// <summary>Returns the forbidden fragments found in <paramref name="sql"/> (case-insensitive).</summary>
        public static IReadOnlyList<string> FindForbiddenSyntax(string sql)
        {
            if (sql is null)
            {
                throw new ArgumentNullException(nameof(sql));
            }

            var hits = new List<string>();
            foreach (string fragment in ForbiddenSyntax)
            {
                if (sql.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hits.Add(fragment);
                }
            }

            return hits;
        }

        private static string Num(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
