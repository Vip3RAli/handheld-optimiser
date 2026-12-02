using HandheldOptimiser.Services;
using Xunit;

namespace HandheldOptimiser.Tests;

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public async Task First_instance_acquires_and_second_instance_signals_show()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var showName = $@"Local\HandheldOptimiser.Test.Show.{suffix}";
        var updateName = $@"Local\HandheldOptimiser.Test.Update.{suffix}";

        using var first = SingleInstanceGuard.TryAcquire(installUpdate: false, showName, updateName);
        Assert.NotNull(first);

        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first!.Listen(() => shown.TrySetResult(), () => updated.TrySetResult());

        var second = SingleInstanceGuard.TryAcquire(installUpdate: false, showName, updateName);
        Assert.Null(second);

        await shown.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(updated.Task.IsCompleted);
    }

    [Fact]
    public async Task Second_instance_with_update_flag_signals_update_callback()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var showName = $@"Local\HandheldOptimiser.Test.Show.{suffix}";
        var updateName = $@"Local\HandheldOptimiser.Test.Update.{suffix}";

        using var first = SingleInstanceGuard.TryAcquire(installUpdate: false, showName, updateName);
        Assert.NotNull(first);

        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first!.Listen(() => shown.TrySetResult(), () => updated.TrySetResult());

        var second = SingleInstanceGuard.TryAcquire(installUpdate: true, showName, updateName);
        Assert.Null(second);

        await updated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(shown.Task.IsCompleted);
    }

    [Fact]
    public void Disposing_first_instance_allows_next_instance_to_acquire()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var showName = $@"Local\HandheldOptimiser.Test.Show.{suffix}";
        var updateName = $@"Local\HandheldOptimiser.Test.Update.{suffix}";

        var first = SingleInstanceGuard.TryAcquire(installUpdate: false, showName, updateName);
        Assert.NotNull(first);
        first!.Dispose();

        using var next = SingleInstanceGuard.TryAcquire(installUpdate: false, showName, updateName);
        Assert.NotNull(next);
    }
}
