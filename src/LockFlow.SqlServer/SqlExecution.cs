using System;
using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.SqlClient;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Creates database tables required by a LockFlow SQL Server component.
    /// </summary>
    public interface ILockFlowSchemaInitializer
    {
        /// <summary>Creates the schema and tables when missing. Idempotent and safe to run concurrently.</summary>
        Task EnsureSchemaAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Thrown when <c>sp_getapplock</c> or <c>sp_releaseapplock</c> reports a failure return code.
    /// </summary>
    public sealed class SqlServerAppLockException : Exception
    {
        /// <summary>Initializes a new instance.</summary>
        public SqlServerAppLockException(string message, int returnCode, string resource)
            : base(message)
        {
            ReturnCode = returnCode;
            Resource = resource;
        }

        /// <summary>Gets the stored procedure return code.</summary>
        public int ReturnCode { get; }

        /// <summary>Gets the logical resource name.</summary>
        public string Resource { get; }

        internal static SqlServerAppLockException ForAcquire(int returnCode, string resource)
        {
            string reason;
            switch (returnCode)
            {
                case -2:
                    reason = "the lock request was canceled";
                    break;
                case -3:
                    reason = "the lock request was chosen as a deadlock victim";
                    break;
                case -999:
                    reason = "a parameter validation or other call error occurred";
                    break;
                default:
                    reason = "an unexpected return code was reported";
                    break;
            }

            return new SqlServerAppLockException(
                "sp_getapplock failed for resource '" + resource + "' with return code " +
                returnCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ": " + reason + ".",
                returnCode,
                resource);
        }

        internal static SqlServerAppLockException ForRelease(int returnCode, string resource)
        {
            return new SqlServerAppLockException(
                "sp_releaseapplock failed for resource '" + resource + "' with return code " +
                returnCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".",
                returnCode,
                resource);
        }
    }

    /// <summary>
    /// Shared ADO.NET helpers (Dapper execution, connection hygiene, error classification).
    /// </summary>
    internal static class SqlExecution
    {
        public const int UniqueConstraintViolation = 2627;
        public const int UniqueIndexViolation = 2601;

        public static Task<T?> ScalarAsync<T>(
            IDbConnection connection,
            string sql,
            object parameters,
            IDbTransaction? transaction,
            int commandTimeoutSeconds,
            CancellationToken cancellationToken)
        {
            var command = new CommandDefinition(
                sql,
                parameters,
                transaction,
                commandTimeoutSeconds,
                CommandType.Text,
                CommandFlags.None,
                cancellationToken);
            return connection.ExecuteScalarAsync<T>(command);
        }

        public static T? Scalar<T>(IDbConnection connection, string sql, object parameters, int commandTimeoutSeconds)
        {
            return connection.ExecuteScalar<T>(sql, parameters, null, commandTimeoutSeconds, CommandType.Text);
        }

        public static Task<int> ExecuteAsync(IDbConnection connection, string sql, int commandTimeoutSeconds, CancellationToken cancellationToken)
        {
            var command = new CommandDefinition(sql, null, null, commandTimeoutSeconds, CommandType.Text, CommandFlags.None, cancellationToken);
            return connection.ExecuteAsync(command);
        }

        public static async Task<DbConnection> OpenAsync(SqlServerLockOptions options, CancellationToken cancellationToken)
        {
            DbConnection connection = options.CreateConnection();
            try
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                Invalidate(connection);
                throw;
            }
        }

        /// <summary>
        /// Destroys a connection whose server-side session state is unknown (for example a session lock that could not be released),
        /// guaranteeing the physical connection is never handed back out by the connection pool.
        /// </summary>
        public static void Invalidate(DbConnection connection)
        {
            try
            {
                if (connection is SqlConnection sqlConnection)
                {
                    // Marks pooled connections so this one is discarded on Close instead of being returned to the pool.
                    SqlConnection.ClearPool(sqlConnection);
                }
            }
            catch
            {
                // Best effort: closing below still terminates the session for non-pooled connections.
            }

            try
            {
                connection.Close();
            }
            catch
            {
                // Ignore: the connection is being discarded.
            }

            try
            {
                connection.Dispose();
            }
            catch
            {
                // Ignore: the connection is being discarded.
            }
        }

        /// <summary>Returns <see langword="true"/> when <paramref name="exception"/> is a duplicate-key error (2627 or 2601).</summary>
        public static bool IsDuplicateKey(Exception exception)
        {
            for (Exception? current = exception; current is not null; current = current.InnerException)
            {
                if (current is SqlException sqlException)
                {
                    foreach (SqlError error in sqlException.Errors)
                    {
                        if (error.Number == UniqueConstraintViolation || error.Number == UniqueIndexViolation)
                        {
                            return true;
                        }
                    }

                    if (sqlException.Number == UniqueConstraintViolation || sqlException.Number == UniqueIndexViolation)
                    {
                        return true;
                    }

                    continue;
                }

                if (current is DbException)
                {
                    // Provider-agnostic fallback: any DbException exposing an integer Number property.
                    PropertyInfo? numberProperty = current.GetType().GetProperty("Number", BindingFlags.Public | BindingFlags.Instance);
                    if (numberProperty is not null && numberProperty.PropertyType == typeof(int))
                    {
                        object? value = numberProperty.GetValue(current);
                        if (value is int number && (number == UniqueConstraintViolation || number == UniqueIndexViolation))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public static int ToCommandTimeout(int baseSeconds, TimeSpan waitTimeout)
        {
            if (waitTimeout == Timeout.InfiniteTimeSpan)
            {
                return 0;
            }

            double total = baseSeconds + Math.Ceiling(waitTimeout.TotalSeconds);
            return total >= int.MaxValue ? 0 : (int)total;
        }

        public static int ToMilliseconds(TimeSpan value, string parameterName)
        {
            if (value == Timeout.InfiniteTimeSpan)
            {
                return -1;
            }

            if (value < TimeSpan.Zero || value.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(parameterName);
            }

            return (int)Math.Ceiling(value.TotalMilliseconds);
        }
    }
}
