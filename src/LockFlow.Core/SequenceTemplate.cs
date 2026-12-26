using System;
using System.Globalization;
using System.Text.RegularExpressions;
using LockFlow.Abstractions;

namespace LockFlow.Core
{
    /// <summary>
    /// Formats sequence bucket keys and human-readable document identifiers from <see cref="SequenceOptions"/>.
    /// </summary>
    public static class SequenceTemplate
    {
        private static readonly Regex SeqPlaceholder = new Regex(@"\{SEQ(?::(\d+))?\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Computes the storage bucket key for the given options and UTC timestamp.</summary>
        public static string BuildBucketKey(SequenceOptions options, DateTime utcNow)
        {
            if (options is null) throw new ArgumentNullException(nameof(options));
            options.Validate();

            string utcPeriod;
            switch (options.ResetPolicy)
            {
                case SequenceResetPolicy.Yearly:
                    utcPeriod = utcNow.ToString("yyyy", CultureInfo.InvariantCulture);
                    break;
                case SequenceResetPolicy.Monthly:
                    utcPeriod = utcNow.ToString("yyyyMM", CultureInfo.InvariantCulture);
                    break;
                case SequenceResetPolicy.Daily:
                    utcPeriod = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                    break;
                default:
                    utcPeriod = "ALL";
                    break;
            }

            string scopePart = string.IsNullOrWhiteSpace(options.Scope) ? "_" : options.Scope!.Trim();
            return string.Concat(options.Name.Trim(), "|", scopePart, "|", utcPeriod);
        }

        /// <summary>Formats a sequence value using the configured template tokens.</summary>
        public static string Format(SequenceOptions options, long value, DateTime utcNow)
        {
            if (options is null) throw new ArgumentNullException(nameof(options));
            options.Validate();

            MatchCollection matches = SeqPlaceholder.Matches(options.Template);
            if (matches.Count != 1)
            {
                throw new ArgumentException("Template must contain exactly one {SEQ} or {SEQ:n} placeholder.", nameof(options));
            }

            Match seqMatch = matches[0];
            int width = 1;
            if (seqMatch.Groups[1].Success)
            {
                width = Math.Max(1, Math.Min(18, int.Parse(seqMatch.Groups[1].Value, CultureInfo.InvariantCulture)));
            }

            string formattedSeq = value.ToString("D" + width.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

            string result = options.Template
                .Replace(seqMatch.Value, formattedSeq)
                .Replace("{PREFIX}", options.Prefix ?? string.Empty)
                .Replace("{YYYY}", utcNow.ToString("yyyy", CultureInfo.InvariantCulture))
                .Replace("{YY}", utcNow.ToString("yy", CultureInfo.InvariantCulture))
                .Replace("{MM}", utcNow.ToString("MM", CultureInfo.InvariantCulture))
                .Replace("{DD}", utcNow.ToString("dd", CultureInfo.InvariantCulture));

            return result;
        }
    }
}
