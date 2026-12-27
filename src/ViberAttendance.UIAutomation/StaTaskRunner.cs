namespace ViberAttendance.UIAutomation;

internal static class StaTaskRunner
{
    internal static Task<T> RunAsync<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(action());
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true,
            Name = "ViberAttendance.UIA"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
}

/// <summary>
/// 一次只跑一个读取。Viber 卡住时调用方按自己的超时返回，下一轮接着等同一个读取，
/// 不再叠加新线程；同一个读取卡太久就放弃它重新开始，监控不会一直停住。
/// </summary>
internal sealed class StaSingleFlight<T>(TimeSpan abandonAfter)
{
    private readonly object _gate = new();
    private Task<T>? _running;
    private DateTimeOffset _startedAt;

    internal Task<T> RunAsync(Func<T> action, CancellationToken cancellationToken)
    {
        Task<T> running;
        lock (_gate)
        {
            if (_running is null || _running.IsCompleted || DateTimeOffset.UtcNow - _startedAt >= abandonAfter)
            {
                _running = StaTaskRunner.RunAsync(action);
                _startedAt = DateTimeOffset.UtcNow;
            }

            running = _running;
        }

        return running.WaitAsync(cancellationToken);
    }
}
