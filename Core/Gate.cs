namespace WinPub;

/// <summary>Limits simultaneous requests. API calls go ahead of queued posters.</summary>
public class Gate(int max)
{
    readonly Queue<TaskCompletionSource> high = new(), low = new();
    int running;

    public int Max
    {
        get => max;
        set { lock (high) { max = value; Pump(); } }
    }

    public async Task<T> Run<T>(bool urgent, Func<Task<T>> work, CancellationToken ct = default)
    {
        var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (high)
        {
            (urgent ? high : low).Enqueue(turn);
            Pump();
        }
        using (ct.Register(() => turn.TrySetCanceled(ct))) await turn.Task;
        try
        {
            return await work();
        }
        finally
        {
            lock (high) { running--; Pump(); }
        }
    }

    void Pump()
    {
        while (running < max && (high.TryDequeue(out var turn) || low.TryDequeue(out turn)))
            if (turn.TrySetResult()) running++;
    }
}
