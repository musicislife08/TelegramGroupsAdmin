using System.Diagnostics;

namespace TelegramGroupsAdmin.UnitTests.TestHelpers;

/// <summary>
/// Waits for state another task is about to reach, without a fixed sleep: re-checks the condition
/// after yielding, so the test proceeds the moment it holds and fails clearly if it never does.
/// </summary>
public static class AsyncWait
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout)
                throw new TimeoutException($"Condition not met within {timeout}.");
            await Task.Yield();
        }
    }
}
