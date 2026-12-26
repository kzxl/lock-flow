using System;
using System.Threading;
using System.Threading.Tasks;

namespace LockFlow.Abstractions
{
    /// <summary>
    /// Reset period applied to an atomic sequence counter.
    /// </summary>
    public enum SequenceResetPolicy
    {
        /// <summary>Counter never resets automatically.</summary>
        Never = 0,

        /// <summary>Counter resets each calendar year (UTC).</summary>
        Yearly = 1,

        /// <summary>Counter resets each calendar month (UTC).</summary>
        Monthly = 2,

        /// <summary>Counter resets each calendar day (UTC).</summary>
        Daily = 3
    }

    /// <summary>
    /// Defines an atomic document/code sequence and formatting template.
    /// </summary>
    public sealed class SequenceOptions
    {
        /// <summary>Logical sequence name (e.g. <c>invoice</c>).</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Optional tenant or partition scope.</summary>
        public string? Scope { get; set; }

        /// <summary>Formatting template supporting <c>{PREFIX}</c>, <c>{YYYY}</c>, <c>{YY}</c>, <c>{MM}</c>, <c>{DD}</c>, and <c>{SEQ}</c> or <c>{SEQ:n}</c>.</summary>
        public string Template { get; set; } = "{PREFIX}-{YYYY}{MM}-{SEQ:4}";

        /// <summary>Optional prefix inserted for <c>{PREFIX}</c>.</summary>
        public string Prefix { get; set; } = "DOC";

        /// <summary>Reset cadence used to partition the sequence bucket.</summary>
        public SequenceResetPolicy ResetPolicy { get; set; } = SequenceResetPolicy.Monthly;

        /// <summary>Initial value returned on the first increment of a new bucket.</summary>
        public long StartAt { get; set; } = 1;

        /// <summary>Step added on each allocation.</summary>
        public long IncrementBy { get; set; } = 1;

        /// <summary>Validates option invariants.</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                throw new ArgumentException("Sequence Name must not be empty.", nameof(Name));
            }

            if (string.IsNullOrWhiteSpace(Template))
            {
                throw new ArgumentException("Sequence Template must not be empty.", nameof(Template));
            }

            if (StartAt < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(StartAt), "StartAt must not be negative.");
            }

            if (IncrementBy <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(IncrementBy), "IncrementBy must be positive.");
            }
        }
    }

    /// <summary>
    /// Result of allocating one value from an atomic sequence.
    /// </summary>
    public sealed class SequenceAllocation
    {
        /// <summary>Gets the numeric counter value.</summary>
        public long Value { get; set; }

        /// <summary>Gets the bucket key derived from the reset policy and scope.</summary>
        public string BucketKey { get; set; } = string.Empty;

        /// <summary>Gets the formatted identifier produced from the sequence template.</summary>
        public string Formatted { get; set; } = string.Empty;
    }

    /// <summary>
    /// Generates gap-minimal, concurrency-safe sequence numbers without scanning business tables.
    /// </summary>
    public interface ISequenceGenerator
    {
        /// <summary>Atomically allocates the next sequence value.</summary>
        Task<SequenceAllocation> NextAsync(
            SequenceOptions options,
            DateTime? utcReference = null,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Provides cluster leader election backed by a distributed lock lease.
    /// </summary>
    public interface ILeaderElector
    {
        /// <summary>Gets a value indicating whether this node currently holds leadership.</summary>
        bool IsLeader { get; }

        /// <summary>Gets the fencing token of the active leadership lease (0 when not leader).</summary>
        long FencingToken { get; }

        /// <summary>Gets the token canceled when leadership is lost.</summary>
        CancellationToken LeadershipLostToken { get; }

        /// <summary>Runs leadership acquisition and renewal until canceled.</summary>
        Task RunAsync(
            Func<CancellationToken, long, Task> onBecameLeader,
            CancellationToken cancellationToken = default);
    }
}
