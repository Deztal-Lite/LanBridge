namespace LanBridge;

internal sealed class TransferJob
{
    private readonly object gate = new();
    private TaskCompletionSource? resume;
    private long done;
    private long size;
    private string result = "正在连接";
    private long activeSince = Environment.TickCount64;
    private long elapsed;
    private bool finished;
    public string Name { get; }
    public string Direction { get; }
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;
    public CancellationTokenSource Stop { get; } = new();
    public TransferJob(string name, bool upload)
    {
        Name = name;
        Direction = upload ? "上传" : "下载";
    }
    public void Start(long total)
    {
        lock (gate) { size = total; result = "传输中"; }
    }
    public void Report(long bytes) { Interlocked.Exchange(ref done, bytes); }
    public void Finish(string state)
    {
        lock (gate)
        {
            result = state;
            if (resume is null) elapsed += Environment.TickCount64 - activeSince;
            finished = true;
            resume?.TrySetResult();
            resume = null;
        }
    }
    public bool Toggle()
    {
        lock (gate)
        {
            if (finished || result == "正在连接") return false;
            if (resume is null)
            {
                elapsed += Environment.TickCount64 - activeSince;
                resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            else
            {
                activeSince = Environment.TickCount64;
                resume.TrySetResult();
                resume = null;
            }
            return true;
        }
    }
    public ValueTask PausePoint(CancellationToken token)
    {
        lock (gate) return resume is null ? ValueTask.CompletedTask : new(resume.Task.WaitAsync(token));
    }
    public (long Done, long Size, string Status, double Speed, bool Finished, bool Paused) Status()
    {
        lock (gate)
        {
            long bytes = Interlocked.Read(ref done);
            long ms = elapsed + (!finished && resume is null ? Environment.TickCount64 - activeSince : 0);
            return (bytes, size, resume is null ? result : "已暂停", bytes * 1000d / Math.Max(ms, 1), finished, resume is not null);
        }
    }
}

internal sealed class Transfers(LanService service, State state) : IAsyncDisposable
{
    private readonly List<(TransferJob Job, Task Task)> tasks = [];
    public TransferJob[] Jobs => tasks.Select(x => x.Job).ToArray();
    private int active;
    public int Active => Volatile.Read(ref active);
    private bool stopping;

    public TransferJob Start(Device device, string share, string remotePath, string localPath, bool upload)
    {
        if (stopping) throw new InvalidOperationException(Lang.T("程序正在退出。"));
        if (Active >= 4) throw new InvalidOperationException(Lang.T("最多同时传输 4 个文件。"));
        while (tasks.Count >= 30)
        {
            int old = tasks.FindIndex(x => x.Task.IsCompleted);
            if (old < 0) break;
            tasks[old].Job.Stop.Dispose();
            tasks.RemoveAt(old);
        }
        var job = new TransferJob(Path.GetFileName(localPath), upload);
        Interlocked.Increment(ref active);
        tasks.Add((job, Task.Run(() => Run(job, device, share, remotePath, localPath, upload))));
        return job;
    }

    private async Task Run(TransferJob job, Device device, string share, string remotePath, string localPath, bool upload)
    {
        var token = job.Stop.Token;
        string outcome = "完成";
        string? temporary = null;
        try
        {
            using var command = CancellationTokenSource.CreateLinkedTokenSource(token);
            command.CancelAfter(TimeSpan.FromSeconds(15));
            using var channel = await service.Client.Connect(device, true, command.Token).ConfigureAwait(false);
            using var stopSocket = token.Register(channel.Dispose);
            if (upload)
            {
                using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    Wire.BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long size = file.Length;
                await Wire.Send(channel.Stream, new Request("upload", share, remotePath, Size: size), command.Token).ConfigureAwait(false);
                await Wire.GetReply(channel.Stream, command.Token).ConfigureAwait(false);
                command.CancelAfter(Timeout.InfiniteTimeSpan);
                job.Start(size);
                await Wire.Copy(file, channel.Stream, size, token, job.PausePoint, job.Report).ConfigureAwait(false);
                command.CancelAfter(TimeSpan.FromSeconds(15));
                await Wire.GetReply(channel.Stream, command.Token).ConfigureAwait(false);
            }
            else
            {
                if (File.Exists(localPath)) throw new IOException(Lang.T("目标文件已存在。请选择不同的文件名。"));
                await Wire.Send(channel.Stream, new Request("download", share, remotePath), command.Token).ConfigureAwait(false);
                var ready = await Wire.GetReply(channel.Stream, command.Token).ConfigureAwait(false);
                command.CancelAfter(Timeout.InfiniteTimeSpan);
                if (ready.Size < 0) throw new IOException(Lang.T("远程文件大小无效。"));
                job.Start(ready.Size);
                temporary = Path.Combine(Path.GetDirectoryName(localPath)!, $"{ShareFiles.TemporaryPrefix}{Guid.NewGuid():N}.part");
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    Wire.BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await Wire.Copy(channel.Stream, file, ready.Size, token, job.PausePoint, job.Report).ConfigureAwait(false);
                    await file.FlushAsync(token).ConfigureAwait(false);
                }
                command.CancelAfter(TimeSpan.FromSeconds(15));
                await Wire.GetReply(channel.Stream, command.Token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, localPath);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            outcome = token.IsCancellationRequested ? "已取消" : $"失败：{Wire.PublicMessage(e)}";
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { state.Log($"清理下载临时文件：{e.Message}"); }
            }
            job.Finish(outcome);
            Interlocked.Decrement(ref active);
            try { state.Record(new(DateTimeOffset.Now, job.Name, job.Direction, job.Status().Done, outcome)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { state.Log($"记录传输：{e.Message}"); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stopping = true;
        foreach (var item in tasks.Where(item => !item.Task.IsCompleted)) item.Job.Stop.Cancel();
        await Task.WhenAll(tasks.Select(x => x.Task)).ConfigureAwait(false);
        foreach (var item in tasks) item.Job.Stop.Dispose();
    }
}
