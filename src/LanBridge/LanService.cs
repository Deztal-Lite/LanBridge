using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LanBridge;

internal sealed class LanService : IAsyncDisposable
{
    private sealed class Binding : IDisposable
    {
        public Settings Settings { get; }
        public NetworkPlan Plan { get; }
        public TcpListener Control { get; }
        public TcpListener Files { get; }
        public UdpClient? Discovery { get; }
        public CancellationTokenSource Stop { get; }
        public Binding(NetworkPlan plan, Settings settings, bool discovery, CancellationToken shutdown)
        {
            Plan = plan;
            Settings = settings;
            Stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            Control = new(plan.Address, settings.ControlPort);
            Files = new(plan.Address, settings.FilePort);
            try
            {
                Control.ExclusiveAddressUse = Files.ExclusiveAddressUse = true;
                Control.Start(32);
                Files.Start(16);
                if (discovery)
                {
                    // Windows delivers subnet broadcasts to an IPv4 wildcard UDP listener.
                    Discovery = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true, ExclusiveAddressUse = true };
                    Discovery.Client.Bind(new IPEndPoint(IPAddress.Any, settings.DiscoveryPort));
                }
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            Stop.Cancel();
            Control.Stop();
            Files.Stop();
            Discovery?.Dispose();
            Stop.Dispose();
        }
    }

    private readonly State state;
    private readonly Identity identity;
    private readonly Func<NetworkPlan?> selectNetwork;
    private readonly bool discovery;
    private readonly CancellationTokenSource shutdown = new();
    private readonly ConcurrentDictionary<string, Device> devices = new();
    private readonly ConcurrentDictionary<int, Task> tasks = new();
    private readonly SemaphoreSlim slots = new(24);
    private readonly SemaphoreSlim transferSlots = new(4);
    private readonly Task loop;
    private Binding? binding;
    private NetworkPlan? network;
    private string status = Lang.T("正在检查网络…");
    private long lastActivity = Environment.TickCount64;
    private int activeTransfers;
    private int sequence;
    private Disk[] inventory = [];
    public RemoteClient Client { get; }
    public Pairing Pairing { get; } = new();
    public NetworkPlan? Network => Volatile.Read(ref network);
    public string Status => Volatile.Read(ref status);
    public bool Ready => Volatile.Read(ref binding) is not null;
    public int ActiveTransfers => Volatile.Read(ref activeTransfers);
    public Disk[] LocalDisks => Volatile.Read(ref inventory);
    public long LastActivity => Interlocked.Read(ref lastActivity);
    public Device[] Devices => devices.Values.ToArray();
    public Func<string, CancellationToken, Task<string>>? Power { get; set; }
    public static bool Online(Device device) => device.Tick >= 0 && Environment.TickCount64 - device.Tick < 15_000;

    public LanService(State state, Identity identity, Func<NetworkPlan?>? networkSelector = null, bool discovery = true)
    {
        this.state = state;
        this.identity = identity;
        this.discovery = discovery;
        selectNetwork = networkSelector ?? NetworkPlan.Find;
        Client = new(identity, state, () => Network);
        loop = Task.Run(Run);
    }
    public void Touch() => Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
    public void AddDiscovered(Device device) => Remember(device);

    private Notice Announce(NetworkPlan plan)
    {
        var s = state.Current;
        return new(Wire.Version, identity.Id, identity.Name, plan.Mac, WindowsInfo.Version,
            s.Agent, s.ControlPort, s.FilePort, s.Paused);
    }
    private void Remember(Device device)
    {
        if (device.Notice.Id == identity.Id) return;
        if (devices.Count >= 512 && !devices.ContainsKey(device.Notice.Id)) return;
        devices[device.Notice.Id] = device;
    }
    private void SetStatus(string next)
    {
        string old = Interlocked.Exchange(ref status, next);
        if (next != old) state.Log(next);
    }
    private void Track(Task task)
    {
        int id = Interlocked.Increment(ref sequence);
        tasks[id] = task;
        _ = task.ContinueWith(completed =>
        {
            tasks.TryRemove(id, out _);
            if (completed.Exception is { } failure) state.Log($"后台操作：{failure.GetBaseException().Message}");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private async Task Run()
    {
        var token = shutdown.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var plan = selectNetwork();
                    Volatile.Write(ref network, plan);
                    var s = state.Current;
                    var current = binding;
                    if (current is not null && (plan != current.Plan || current.Settings.DiscoveryPort != s.DiscoveryPort
                        || current.Settings.ControlPort != s.ControlPort || current.Settings.FilePort != s.FilePort))
                    {
                        Volatile.Write(ref binding, null);
                        current.Dispose();
                        current = null;
                    }
                    if (plan is null)
                        SetStatus(Lang.T("未检测到活动的私有 IPv4 局域网。每 5 秒重试。"));
                    else
                    {
                        if (current is null)
                        {
                            current = new Binding(plan, s, discovery, token);
                            Volatile.Write(ref binding, current);
                            CancellationToken bound = current.Stop.Token;
                            Track(Accept(current, false, bound));
                            Track(Accept(current, true, bound));
                            if (current.Discovery is not null) Track(Receive(current, bound));
                        }
                        if (current.Discovery is not null)
                        {
                            byte[] packet = Codec.Encode(Announce(plan));
                            // Bind the sender to the selected LAN NIC. This works with VPN and additional adapters present.
                            using var sender = new UdpClient(new IPEndPoint(plan.Address, 0)) { EnableBroadcast = true };
                            await sender.SendAsync(packet, new IPEndPoint(plan.Broadcast, s.DiscoveryPort), token).ConfigureAwait(false);
                        }
                        SetStatus(Lang.T("局域网服务已就绪。"));
                    }
                    Volatile.Write(ref inventory, WindowsInfo.Disks());
                    foreach (var share in s.Shares) _ = ShareFiles.Available(share);
                    foreach (var entry in devices.Where(x => Environment.TickCount64 - x.Value.Tick > 86_400_000))
                        devices.TryRemove(entry.Key, out _);
                }
                catch (SocketException e)
                {
                    SetStatus(e.SocketErrorCode == SocketError.AddressAlreadyInUse
                        ? Lang.T("端口被占用。请在设置中更换端口或释放占用，程序会自动重试。")
                        : Lang.T("网络连接失败，5 秒后重试（{0}）。", e.SocketErrorCode));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                { SetStatus(Lang.T("后台刷新失败，5 秒后重试。{0}", Wire.PublicMessage(e))); }
                await Task.Delay(5000, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { Interlocked.Exchange(ref binding, null)?.Dispose(); }
    }

    private async Task Receive(Binding active, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var packet = await active.Discovery!.ReceiveAsync(token).ConfigureAwait(false);
                if (packet.Buffer.Length is < 2 or > 1024 || !active.Plan.Contains(packet.RemoteEndPoint.Address)) continue;
                var notice = Codec.Decode<Notice>(packet.Buffer);
                if (notice.Valid()) Remember(new(notice, packet.RemoteEndPoint.Address, DateTimeOffset.Now, Environment.TickCount64));
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { break; }
            catch (JsonException) { }
            catch (InvalidDataException) { }
            catch (SocketException) when (!token.IsCancellationRequested)
            {
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
    }

    private async Task Accept(Binding active, bool files, CancellationToken token)
    {
        var listener = files ? active.Files : active.Control;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var socket = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (socket.Client.RemoteEndPoint is not IPEndPoint remote || !active.Plan.Contains(remote.Address) || !slots.Wait(0))
                {
                    socket.Dispose();
                    continue;
                }
                Track(Task.Run(() => Serve(socket, remote, active.Plan, files, token)));
            }
            catch (Exception e) when (token.IsCancellationRequested && e is SocketException or OperationCanceledException or ObjectDisposedException) { break; }
            catch (SocketException)
            {
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
    }

    private async Task Serve(TcpClient socket, IPEndPoint remote, NetworkPlan plan, bool files, CancellationToken shutdownToken)
    {
        try
        {
            using var tcp = socket;
            tcp.NoDelay = true;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            using var stream = new SslStream(tcp.GetStream(), false);
            var token = deadline.Token;
            bool streamStarted = false;
            string? action = null;
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = identity.Certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, token).ConfigureAwait(false);
                var random = RandomNumberGenerator.GetBytes(32);
                await Wire.Send(stream, new Greeting(Announce(plan), random), token).ConfigureAwait(false);
                var proof = await Wire.Receive<Proof>(stream, token).ConfigureAwait(false);
                if (proof.Id is not { Length: 64 } || !proof.Id.All(Uri.IsHexDigit) || proof.Key is not { Length: <= 256 }
                    || proof.Name is not { Length: > 0 and <= 63 } || !NetworkPlan.ValidMac(proof.Mac)
                    || proof.Signature is not { Length: 64 } || !Identity.Verify(proof.Key, Wire.BoundChallenge(random, identity.Key), proof.Signature))
                    throw new RemoteException("无法验证设备身份。");

                if (proof.Code is not null)
                {
                    // Only the local user can open a pairing window. Each code is short-lived and single-use.
                    if (files || proof.Code.Length != 6 || !state.Current.Agent || !Pairing.Accept(proof.Code))
                        throw new RemoteException("配对码错误、已过期，或尝试次数已用完。");
                    var previous = state.Current.Peers.FirstOrDefault(p => p.Id == proof.Id);
                    if (previous is not null && previous.Key != proof.Key)
                        throw new RemoteException("设备 ID 已有另一把密钥。请在副机删除旧信任后重试。");
                    state.Remember(new(proof.Id, proof.Name, proof.Mac, proof.Key, remote.Address.ToString()));
                    Touch();
                    await Wire.Send(stream, new Reply(true), token).ConfigureAwait(false);
                    return;
                }
                CheckTrust(proof);
                await Wire.Send(stream, new Reply(true), token).ConfigureAwait(false);
                var request = await Wire.Receive<Request>(stream, token).ConfigureAwait(false);
                action = request.Action;
                CheckTrust(proof);
                if (files)
                {
                    if (action is not ("upload" or "download" or "preview")) throw new RemoteException("文件端口只接受传输请求。");
                    if (!transferSlots.Wait(0)) throw new RemoteException("副机传输任务已满，请稍后重试。");
                    Touch();
                    Interlocked.Increment(ref activeTransfers);
                    try
                    {
                        deadline.CancelAfter(action == "preview" ? TimeSpan.FromSeconds(30) : Timeout.InfiniteTimeSpan);
                        await Transfer(stream, request, proof, () => streamStarted = true, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        transferSlots.Release();
                        Interlocked.Decrement(ref activeTransfers);
                        Touch();
                    }
                }
                else
                {
                    if (action == "copy") deadline.CancelAfter(TimeSpan.FromMinutes(10));
                    var reply = await Control(request, proof, token).ConfigureAwait(false);
                    await Wire.Send(stream, reply, token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                if (e is AuthenticationException) state.Log($"TLS 握手失败：{e.Message}");
                if (action is not null && e is not RemoteException and not OperationCanceledException)
                    state.Log($"请求 {action}：{e.GetType().Name} {e.Message}");
                if (!streamStarted && stream.IsAuthenticated && !token.IsCancellationRequested && e is not EndOfStreamException)
                {
                    // Do not disclose backing paths or OS-level errors to a remote peer.
                    string message = e is RemoteException ? e.Message : e is IOException
                        ? "文件或路径不可用、被占用，或目标已经存在。" : "副机无法执行该请求。";
                    try { await Wire.Send(stream, new Reply(false, message), token).ConfigureAwait(false); }
                    catch (Exception sendError) when (sendError is IOException or OperationCanceledException or ObjectDisposedException) { }
                }
            }
        }
        finally { slots.Release(); }
    }

    private void CheckTrust(Proof proof)
    {
        if (!state.Current.Peers.Any(p => p.Id == proof.Id && p.Name == proof.Name && p.Key == proof.Key))
            throw new RemoteException("设备尚未配对，或信任已撤销。");
    }

    private Share GetShare(string id, bool write = false)
    {
        var s = state.Current;
        if (s.Paused) throw new RemoteException("副机已暂停共享。");
        var share = s.Shares.FirstOrDefault(item => item.Id == id)
            ?? throw new RemoteException("共享已取消或不存在。");
        if (write && !share.Writable) throw new RemoteException("该共享为只读。");
        return share;
    }

    private async Task<Reply> Control(Request request, Proof proof, CancellationToken token)
    {
        if (request.Path is null || request.Target is null) throw new RemoteException("路径无效。");
        switch (request.Action)
        {
            case "details":
                var s = state.Current;
                return new(true, Details: WindowsInfo.Snapshot(s.Paused ? s with { Shares = [] } : s));
            case "list":
                Touch();
                return new(true, Page: ShareFiles.List(GetShare(request.Share), request.Path, request.Offset));
            case "move":
            case "copy":
            case "delete":
            case "mkdir":
                Touch();
                await ChangeFile(request, proof, token).ConfigureAwait(false);
                return new(true);
            case "sleep":
            case "shutdown":
            case "restart":
            case "cancel":
            case "lock":
                var power = Power;
                if (!state.Current.Agent || !state.Current.AllowControl || power is null)
                    throw new RemoteException("副机未开启允许远程控制。");
                Touch();
                return new(true, await power(request.Action, token).ConfigureAwait(false));
            default:
                throw new RemoteException("未知请求。");
        }
    }
    private async Task ChangeFile(Request request, Proof proof, CancellationToken token)
    {
        var share = GetShare(request.Share, true);
        if (request.Path.Length == 0) throw new RemoteException("共享根目录不能使用此操作。");
        if (request.Action == "mkdir")
        {
            using var folder = ShareFiles.Resolve(share, request.Path, true, true, allowNew: true);
            if (Directory.Exists(folder.Full) || File.Exists(folder.Full)) throw new RemoteException("同名项目已存在。");
            Directory.CreateDirectory(folder.Full);
            return;
        }
        using var source = ShareFiles.Resolve(share, request.Path, true, request.Directory, pinLast: request.Action == "copy");
        if (request.Action == "delete")
        {
            if (request.Directory) Directory.Delete(source.Full, recursive: false);
            else File.Delete(source.Full);
            return;
        }
        using var target = ShareFiles.Resolve(share, request.Target, true, request.Directory, allowNew: true);
        if (request.Action == "copy")
        {
            if (request.Directory) throw new RemoteException("复制仅支持单个文件。");
            if (!transferSlots.Wait(0)) throw new RemoteException("副机传输任务已满，请稍后重试。");
            Interlocked.Increment(ref activeTransfers);
            string temp = Path.Combine(Path.GetDirectoryName(target.Full)!, $"{ShareFiles.TemporaryPrefix}{Guid.NewGuid():N}.part");
            try
            {
                ValueTask Authorize(CancellationToken _)
                {
                    CheckTrust(proof);
                    if (GetShare(share.Id, true) != share) throw new RemoteException("共享已更改。");
                    return ValueTask.CompletedTask;
                }
                using (var input = new FileStream(source.Full, FileMode.Open, FileAccess.Read, FileShare.Read,
                    Wire.BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    Wire.BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await Wire.Copy(input, output, input.Length, token, Authorize).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
                await Authorize(token).ConfigureAwait(false);
                File.Move(temp, target.Full);
            }
            finally
            {
                transferSlots.Release();
                Interlocked.Decrement(ref activeTransfers);
                Touch();
                File.Delete(temp);
            }
        }
        else if (request.Directory) Directory.Move(source.Full, target.Full);
        else File.Move(source.Full, target.Full);
    }

    private async Task Transfer(SslStream stream, Request request, Proof proof, Action started, CancellationToken token)
    {
        if (request.Path is null || request.Size < 0) throw new RemoteException("文件参数无效。");
        bool preview = request.Action == "preview";
        if (preview && request.Size > Preview.ImageLimit) throw new RemoteException("文件参数无效。");
        bool upload = request.Action == "upload";
        var share = GetShare(request.Share, upload);
        using var path = ShareFiles.Resolve(share, request.Path, upload, false, allowNew: upload);
        ValueTask Check(CancellationToken _)
        {
            CheckTrust(proof);
            if (GetShare(request.Share, upload) != share) throw new RemoteException("共享设置已更改。");
            return ValueTask.CompletedTask;
        }
        using var frameDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        frameDeadline.CancelAfter(TimeSpan.FromSeconds(15));
        if (!upload)
        {
            using var file = new FileStream(path.Full, FileMode.Open, FileAccess.Read, FileShare.Read,
                Wire.BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
            long size = file.Length;
            started();
            await Wire.Send(stream, new Reply(true, Size: size), frameDeadline.Token).ConfigureAwait(false);
            frameDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            // Size in the reply is the full length. Only the requested prefix travels for previews.
            long bytes = preview ? Math.Min(size, request.Size) : size;
            await Wire.Copy(file, stream, bytes, token, Check).ConfigureAwait(false);
        }
        else
        {
            if (File.Exists(path.Full) || Directory.Exists(path.Full)) throw new RemoteException("同名项目已存在。");
            string temp = Path.Combine(Path.GetDirectoryName(path.Full)!, $"{ShareFiles.TemporaryPrefix}{Guid.NewGuid():N}.part");
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    Wire.BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    started();
                    await Wire.Send(stream, new Reply(true), frameDeadline.Token).ConfigureAwait(false);
                    frameDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
                    await Wire.Copy(stream, file, request.Size, token, Check).ConfigureAwait(false);
                    await file.FlushAsync(token).ConfigureAwait(false);
                }
                await Check(token).ConfigureAwait(false);
                File.Move(temp, path.Full);
            }
            finally { File.Delete(temp); }
        }
        frameDeadline.CancelAfter(TimeSpan.FromSeconds(15));
        await Wire.Send(stream, new Reply(true), frameDeadline.Token).ConfigureAwait(false);
    }

    public async Task<(int Apps, int PingOnly)> Scan(CancellationToken token)
    {
        var plan = Network ?? throw new IOException(Lang.T("局域网尚未就绪。"));
        uint address = NetworkPlan.Number(plan.Address);
        uint mask = NetworkPlan.Number(plan.Mask);
        uint baseAddress = Math.Max(address & mask, address & 0xFFFFFF00);
        uint broadcast = Math.Min(address | ~mask, address | 0x000000FF);
        if (broadcast <= baseAddress + 1) return (0, 0);
        int apps = 0, pingOnly = 0;
        int control = state.Current.ControlPort;
        await Parallel.ForEachAsync(Enumerable.Range(1, (int)(broadcast - baseAddress - 1)),
            new ParallelOptions { MaxDegreeOfParallelism = 24, CancellationToken = token }, async (item, ct) =>
        {
            var ip = NetworkPlan.FromNumber(baseAddress + (uint)item);
            if (ip.Equals(plan.Address)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(850);
            using var ping = new Ping();
            var pingTask = PingHost(ping, ip);
            try
            {
                var result = await Client.Probe(ip, control, timeout.Token).ConfigureAwait(false);
                Remember(result.Device);
                Interlocked.Increment(ref apps);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException or AuthenticationException
                or InvalidDataException or JsonException)
            {
                if (await pingTask.ConfigureAwait(false)) Interlocked.Increment(ref pingOnly);
            }
            await pingTask.ConfigureAwait(false);
        }).ConfigureAwait(false);
        return (apps, pingOnly);
    }
    private static async Task<bool> PingHost(Ping ping, IPAddress address)
    {
        try { return (await ping.SendPingAsync(address, 600).ConfigureAwait(false)).Status == IPStatus.Success; }
        catch (PingException) { return false; }
    }

    public async Task Wake(string mac, CancellationToken token)
    {
        if (!NetworkPlan.ValidMac(mac)) throw new IOException(Lang.T("没有已配对的物理网卡 MAC 地址。"));
        var plan = Network ?? throw new IOException(Lang.T("本机局域网尚未就绪。"));
        byte[] address = Convert.FromHexString(mac);
        byte[] packet = new byte[102];
        Array.Fill(packet, (byte)255, 0, 6);
        for (int i = 6; i < packet.Length; i += address.Length) address.CopyTo(packet, i);
        using var sender = new UdpClient(new IPEndPoint(plan.Address, 0)) { EnableBroadcast = true };
        var destination = new IPEndPoint(plan.Broadcast, 9);
        for (int i = 0; i < 3; i++)
        {
            await sender.SendAsync(packet, destination, token).ConfigureAwait(false);
            if (i < 2) await Task.Delay(125, token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        shutdown.Cancel();
        try
        {
            await loop.ConfigureAwait(false);
            await Task.WhenAll(tasks.Values).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally
        {
            shutdown.Dispose();
            slots.Dispose();
            transferSlots.Dispose();
        }
    }
}
