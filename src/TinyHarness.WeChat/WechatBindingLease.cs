namespace TinyHarness.WeChat;

/// <summary>切断旧绑定的新请求，并取消其尚在进行的请求。</summary>
internal sealed class WechatBindingLease
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private bool retired;

    internal WechatBindingLease(WechatBinding binding)
    {
        Binding = binding;
        Token = stop.Token;
    }

    internal WechatBinding Binding { get; }
    internal CancellationToken Token { get; }

    internal T Start<T>(Func<T> action)
    {
        lock (gate)
        {
            if (retired) throw new OperationCanceledException("微信绑定已变化。", Token);
            return action();
        }
    }

    internal void Retire()
    {
        Task cancellation;
        lock (gate)
        {
            if (retired) return;
            retired = true;
            cancellation = stop.CancelAsync();
        }
        // 取消登记由请求或宿主持有，不在绑定锁内执行。
        _ = cancellation.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
