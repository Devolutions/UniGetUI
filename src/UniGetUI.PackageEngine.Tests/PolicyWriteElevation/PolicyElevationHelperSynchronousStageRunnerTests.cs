#if WINDOWS
using UniGetUI.AgentPolicy.ElevatedHelper;

namespace UniGetUI.PackageEngine.Tests.PolicyWriteElevation;

public class PolicyElevationHelperSynchronousStageRunnerTests
{
    [Theory]
    [InlineData("protected-layout verifier")]
    [InlineData("pipe authenticator")]
    [InlineData("initiating-user resolver")]
    public async Task BlockingSecurityStage_DeadlineReturnsWithoutStartingNextStage(string stage)
    {
        using var release = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int nextStageInvocations = 0;

        try
        {
            Task<PolicyElevationHelperSynchronousStageResult<string>> pending =
                PolicyElevationHelperSynchronousStageRunner.RunAsync(
                    () =>
                    {
                        entered.TrySetResult();
                        release.Wait(CancellationToken.None);
                        return stage;
                    },
                    timeout.Token,
                    cleanupAfterAbandonedWork: () => cleanup.TrySetResult());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            timeout.Cancel();
            PolicyElevationHelperSynchronousStageResult<string> result =
                await pending.WaitAsync(TimeSpan.FromSeconds(30));

            if (result.Completed)
                Interlocked.Increment(ref nextStageInvocations);

            Assert.False(result.Completed);
            Assert.Equal(0, Volatile.Read(ref nextStageInvocations));
        }
        finally
        {
            release.Set();
        }

        await cleanup.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task TimedOutStage_DisposesLateResult()
    {
        using var release = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            Task<PolicyElevationHelperSynchronousStageResult<IDisposable>> pending =
                PolicyElevationHelperSynchronousStageRunner.RunAsync(
                    () =>
                    {
                        entered.TrySetResult();
                        release.Wait(CancellationToken.None);
                        return (IDisposable)new CallbackDisposable(() => disposed.TrySetResult());
                    },
                    timeout.Token,
                    static abandoned => abandoned.Dispose());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            timeout.Cancel();
            PolicyElevationHelperSynchronousStageResult<IDisposable> result =
                await pending.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(result.Completed);
        }
        finally
        {
            release.Set();
        }

        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task NormalStage_CompletesWithoutAbandonmentCleanup()
    {
        bool cleanedUp = false;

        PolicyElevationHelperSynchronousStageResult<int> result =
            await PolicyElevationHelperSynchronousStageRunner.RunAsync(
                () => 42,
                CancellationToken.None,
                cleanupAfterAbandonedWork: () => cleanedUp = true);

        Assert.True(result.Completed);
        Assert.Equal(42, result.Value);
        Assert.False(cleanedUp);
    }

    private sealed class CallbackDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
#endif
