using System;
using System.Security.Cryptography;
using System.Text;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Maps logical resource names to the stored form accepted by <c>sp_getapplock</c> and the lease table.
    /// </summary>
    public static class LockResourceName
    {
        /// <summary>Prefix of hashed resource names.</summary>
        public const string HashPrefix = "lockflow:sha256:";

        /// <summary>
        /// Returns <paramref name="resource"/> unchanged when it fits within <see cref="SqlServerLockStatements.MaxResourceLength"/>
        /// characters; otherwise returns <c>lockflow:sha256:&lt;64 lowercase hex characters&gt;</c> of its UTF-8 bytes.
        /// </summary>
        public static string Normalize(string resource)
        {
            if (string.IsNullOrWhiteSpace(resource))
            {
                throw new ArgumentException("Resource must not be empty.", nameof(resource));
            }

            if (resource.Length <= SqlServerLockStatements.MaxResourceLength)
            {
                return resource;
            }

            byte[] hash;
            using (SHA256 sha = SHA256.Create())
            {
                hash = sha.ComputeHash(Encoding.UTF8.GetBytes(resource));
            }

            var builder = new StringBuilder(HashPrefix.Length + (hash.Length * 2));
            builder.Append(HashPrefix);
            foreach (byte b in hash)
            {
                builder.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }
    }
}
