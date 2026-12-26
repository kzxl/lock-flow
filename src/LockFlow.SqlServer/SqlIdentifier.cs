using System;

namespace LockFlow.SqlServer
{
    /// <summary>
    /// Validates and bracket-quotes SQL Server identifiers used for schema, table, and constraint names.
    /// </summary>
    /// <remarks>
    /// Only ASCII letters, digits, and underscores are accepted, and the first character must be a letter or an underscore.
    /// This strict whitelist makes injection through configuration impossible, independently of bracket quoting.
    /// </remarks>
    public static class SqlIdentifier
    {
        /// <summary>Maximum identifier length supported by SQL Server (<c>sysname</c>).</summary>
        public const int MaxLength = 128;

        /// <summary>
        /// Returns <see langword="true"/> when <paramref name="name"/> is a valid identifier that still fits within
        /// <see cref="MaxLength"/> after <paramref name="reservedPrefixLength"/> characters are prepended (for example <c>PK_</c>).
        /// </summary>
        public static bool IsValid(string? name, int reservedPrefixLength = 0)
        {
            if (reservedPrefixLength < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(reservedPrefixLength));
            }

            if (name is null || name.Length == 0 || name.Length + reservedPrefixLength > MaxLength)
            {
                return false;
            }

            if (!IsLetterOrUnderscore(name[0]))
            {
                return false;
            }

            for (int i = 1; i < name.Length; i++)
            {
                char c = name[i];
                if (!IsLetterOrUnderscore(c) && !(c >= '0' && c <= '9'))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Validates <paramref name="name"/> and returns it unchanged; throws <see cref="ArgumentException"/> when invalid.
        /// </summary>
        public static string Validate(string? name, string parameterName, int reservedPrefixLength = 0)
        {
            if (!IsValid(name, reservedPrefixLength))
            {
                throw new ArgumentException(
                    "Invalid SQL identifier '" + (name ?? "<null>") + "'. Identifiers must start with a letter or underscore, " +
                    "contain only ASCII letters, digits, or underscores, and be at most " +
                    (MaxLength - reservedPrefixLength).ToString(System.Globalization.CultureInfo.InvariantCulture) + " characters long.",
                    parameterName);
            }

            return name!;
        }

        /// <summary>Validates <paramref name="name"/> and returns it wrapped in square brackets.</summary>
        public static string Quote(string name)
        {
            return "[" + Validate(name, nameof(name)) + "]";
        }

        private static bool IsLetterOrUnderscore(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
        }
    }
}
