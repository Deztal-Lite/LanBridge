namespace LanBridge;

internal sealed class TransferJob
{
    private readonly object gate = new();
    private TaskCompletionSource? resume;
    private long done;
    private long size;
    private string result = "排队中";
    private long activeSince;
    private long elapsed;
    private bool finished;
    public string Name { get; }
    public string Direction { get; }
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;
    public CancellationTokenSource Stop { get; } = new();
    public Task Completion { get; internal set; } = Task.CompletedTask;
    public TransferJob(string name, bool upload)
    {
        Name = name;
        Direction = upload ? "上传" : "下载";
    }
    public void Connecting()
    {
        lock (gate) result = "正在连接";
    }
    public void Start(long total)
    {
        lock (gate)
        {
            activeSince = Environment.TickCount64;
            size = total;
            result = "传输中";
        }
    }
    public void Report(long bytes) { Interlocked.Exchange(ref done, bytes); }
    public void Finish(string state)
    {
        lock (gate)
        {
            if (result == "传输中" && resume is null) elapsed += Environment.TickCount64 - activeSince;
            result = state;
            finished = true;
            resume?.TrySetResult();
            resume = null;
        }
    }
    public bool Toggle()
    {
        lock (gate)
        {
            if (finished || result != "传输中") return false;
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
            long ms = elapsed + (result == "传输中" && resume is null ? Environment.TickCount64 - activeSince : 0);
            return (bytes, size, resume is null ? result : "已暂停", bytes * 1000d / Math.Max(ms, 1), finished, resume is not null);
        }
    }
}

internal sealed class Transfers(LanService service, State state) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly SemaphoreSlim slots = new(4, 4);
    private readonly HashSet<string> targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TransferJob> jobs = [];
    private readonly Queue<TransferJob> recent = new();
    public TransferJob[] Jobs { get { lock (gate) return jobs.ToArray(); } }
    private int active;
    public int Active => Volatile.Read(ref active);
    private volatile bool stopping;

    public TransferJob Start(Device device, string share, string remotePath, string localPath, bool upload)
    {
        string target = upload ? $"{device.Notice.Id}/{share}/{remotePath}" : Path.GetFullPath(localPath);
        lock (gate)
        {
            if (stopping) throw new InvalidOperationException(Lang.T("程序正在退出。"));
            var job = new TransferJob(Path.GetFileName(localPath), upload);
            jobs.Add(job);
            Interlocked.Increment(ref active);
            // Reserve the destination and queue in selection order before dispatching any I/O.
            Task? slot = targets.Add(target) ? slots.WaitAsync(job.Stop.Token) : null;
            job.Completion = Task.Run(() => Run(job, device, share, remotePath, localPath, upload, target, slot));
            return job;
        }
    }

    private async Task Run(TransferJob job, Device device, string share, string remotePath, string localPath,
        bool upload, string target, Task? slot)
    {
        var token = job.Stop.Token;
        string outcome = "完成";
        string? temporary = null;
        try
        {
            if (slot is null) throw new IOException(Lang.T("已有任务正在写入同一目标。"));
            await slot.ConfigureAwait(false);
            if (stopping) job.Stop.Cancel();
            token.ThrowIfCancellationRequested();
            job.Connecting();
            if (!upload && (File.Exists(localPath) || Directory.Exists(localPath)))
                throw new IOException(Lang.T("目标文件已存在。请选择不同的文件名。"));
            using var source = upload ? new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                Wire.BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan) : null;
            var request = new Request(upload ? "upload" : "download", share, remotePath, Size: source?.Length ?? 0);
            using var command = CancellationTokenSource.CreateLinkedTokenSource(token);
            command.CancelAfter(TimeSpan.FromSeconds(15));
            var (connection, ready) = await Open(device, request, command.Token).ConfigureAwait(false);
            using var channel = connection;
            using var stopSocket = token.Register(channel.Dispose);
            command.CancelAfter(Timeout.InfiniteTimeSpan);
            if (source is not null)
            {
                job.Start(request.Size);
                await Wire.Copy(source, channel.Stream, request.Size, token, job.PausePoint, job.Report).ConfigureAwait(false);
            }
            else
            {
                if (ready.Size < 0) throw new IOException(Lang.T("远程文件大小无效。"));
                job.Start(ready.Size);
                string partial = Path.Combine(Path.GetDirectoryName(localPath)!, $"{ShareFiles.TemporaryPrefix}{Guid.NewGuid():N}.part");
                using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    Wire.BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    temporary = partial;
                    await Wire.Copy(channel.Stream, file, ready.Size, token, job.PausePoint, job.Report).ConfigureAwait(false);
                    await file.FlushAsync(token).ConfigureAwait(false);
                }
            }
            command.CancelAfter(TimeSpan.FromSeconds(15));
            await Wire.GetReply(channel.Stream, command.Token).ConfigureAwait(false);
            if (temporary is not null)
            {
                token.ThrowIfCancellationRequested();
                File.Move(temporary, localPath);
                temporary = null;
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
            if (slot?.IsCompletedSuccessfully == true) slots.Release();
            lock (gate)
            {
                if (slot is not null) targets.Remove(target);
                job.Finish(outcome);
            }
            try { state.Record(new(DateTimeOffset.Now, job.Name, job.Direction, job.Status().Done, outcome)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { state.Log($"记录传输：{e.Message}"); }
            finally
            {
                lock (gate)
                {
                    Interlocked.Decrement(ref active);
                    recent.Enqueue(job);
                    if (!stopping && recent.Count > 30)
                    {
                        var old = recent.Dequeue();
                        jobs.Remove(old);
                        old.Stop.Dispose();
                    }
                }
            }
        }
    }

    private async Task<(RemoteClient.Channel Channel, Reply Ready)> Open(Device device, Request request, CancellationToken token)
    {
        // A canceled socket can take a moment to release its peer slot. Retry only an explicit
        // busy rejection before the first file byte; a lost upload acknowledgment must never replay a write.
        for (int attempt = 0; ; attempt++)
        {
            var channel = await service.Client.Connect(device, true, token).ConfigureAwait(false);
            try
            {
                await Wire.Send(channel.Stream, request, token).ConfigureAwait(false);
                var ready = await Wire.GetReply(channel.Stream, token).ConfigureAwait(false);
                return (channel, ready);
            }
            catch (RemoteException e) when (e.Message == "副机传输任务已满，请稍后重试。" && attempt < 4)
            {
                channel.Dispose();
                await Task.Delay(150 * (attempt + 1), token).ConfigureAwait(false);
            }
            catch
            {
                channel.Dispose();
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        TransferJob[] snapshot;
        lock (gate)
        {
            if (stopping) return;
            stopping = true;
            snapshot = jobs.ToArray();
        }
        foreach (var job in snapshot)
            if (!job.Completion.IsCompleted) job.Stop.Cancel();
        try { await Task.WhenAll(snapshot.Select(job => job.Completion)).ConfigureAwait(false); }
        finally
        {
            foreach (var job in snapshot) job.Stop.Dispose();
            slots.Dispose();
        }
    }
}
