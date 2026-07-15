// Verifies: polling wait helpers work correctly for async test conditions
namespace Traffic.Integration.Tests.Helpers;

public static class AsyncAssert
{
    public static async Task WaitAsync(
        Func<bool> condition,
        string failureMessage,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        timeout ??= TimeSpan.FromSeconds(15);
        pollInterval ??= TimeSpan.FromMilliseconds(200);

        var deadline = DateTime.UtcNow.Add(timeout.Value);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(pollInterval.Value);
        }

        if (condition())
            return;

        throw new TimeoutException($"{failureMessage} (timed out after {timeout.Value.TotalSeconds}s)");
    }

    public static async Task WaitAsync(
        Func<Task<bool>> condition,
        string failureMessage,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null)
    {
        timeout ??= TimeSpan.FromSeconds(15);
        pollInterval ??= TimeSpan.FromMilliseconds(200);

        var deadline = DateTime.UtcNow.Add(timeout.Value);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(pollInterval.Value);
        }

        if (await condition())
            return;

        throw new TimeoutException($"{failureMessage} (timed out after {timeout.Value.TotalSeconds}s)");
    }
}
