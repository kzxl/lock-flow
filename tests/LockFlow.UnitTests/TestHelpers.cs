namespace LockFlow.UnitTests;

internal static class TestHelpers
{
    public static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    /// <summary>Awaits <paramref name="task"/> and fails if it does not complete within <see cref="Generous"/>.</summary>
    public static async Task<T> WithTimeout<T>(this Task<T> task)
    {
        Task winner = await Task.WhenAny(task, Task.Delay(Generous));
        Assert.True(ReferenceEquals(winner, task), "Operation did not complete in time.");
        return await task;
    }

    public static async Task WithTimeout(this Task task)
    {
        Task winner = await Task.WhenAny(task, Task.Delay(Generous));
        Assert.True(ReferenceEquals(winner, task), "Operation did not complete in time.");
        await task;
    }

    /// <summary>Completes when <paramref name="token"/> is canceled; fails after <see cref="Generous"/>.</summary>
    public static Task WaitForCancellation(CancellationToken token)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => tcs.TrySetResult());
        return tcs.Task.WithTimeout();
    }
}
