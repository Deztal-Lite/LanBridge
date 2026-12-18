using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LanBridge;

internal sealed record Notice(int V, string Id, string Name, string Mac, string Windows, bool Agent, int Control, int Files, bool Paused)
{
    public bool Valid() => V == Wire.Version && Id is { Length: 64 } && Id.All(Uri.IsHexDigit)
        && Name is { Length: > 0 and <= 63 } && Windows is { Length: <= 80 } && NetworkPlan.ValidMac(Mac)
        && Control is >= 1024 and <= 65535 && Files is >= 1024 and <= 65535 && Control != Files;
}
internal sealed record Device(Notice Notice, IPAddress Address, DateTimeOffset Seen, long Tick);
internal sealed record Greeting(Notice Device, byte[] Challenge);
internal sealed record Proof(string Id, string Name, string Mac, string Key, byte[] Signature, string? Code);
internal sealed record Request(string Action, string Share = "", string Path = "", string Target = "",
    long Size = 0, bool Directory = false, int Offset = 0);
internal sealed record Reply(bool Ok, string? Message = null, MachineDetails? Details = null, FilePage? Page = null, long Size = 0);

internal static class Wire
{
    public const int Version = 1;
    public const int BufferSize = 128 * 1024;
    private const int MaxFrame = 512 * 1024;
    public static byte[] BoundChallenge(byte[] nonce, string serverKey) =>
        SHA256.HashData([.. nonce, .. Convert.FromBase64String(serverKey)]);
    public static async Task Send<T>(Stream stream, T value, CancellationToken token)
    {
        byte[] payload = Codec.Encode(value);
        if (payload.Length > MaxFrame) throw new InvalidDataException(Lang.T("消息过大。"));
        byte[] size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, payload.Length);
        await stream.WriteAsync(size, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }
    public static async Task<T> Receive<T>(Stream stream, CancellationToken token)
    {
        byte[] size = new byte[4];
        await stream.ReadExactlyAsync(size, token).ConfigureAwait(false);
        int bytes = BinaryPrimitives.ReadInt32BigEndian(size);
        if (bytes is < 2 or > MaxFrame) throw new InvalidDataException(Lang.T("消息长度无效。"));
        byte[] payload = new byte[bytes];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return Codec.Decode<T>(payload);
    }
    public static async Task<Reply> GetReply(Stream stream, CancellationToken token)
    {
        var reply = await Receive<Reply>(stream, token).ConfigureAwait(false);
        if (!reply.Ok) throw new RemoteException(reply.Message ?? "副机拒绝请求。");
        return reply;
    }

    public static async Task Copy(Stream source, Stream destination, long size, CancellationToken token,
        Func<CancellationToken, ValueTask>? beforeChunk = null, Action<long>? progress = null, TimeSpan? timeout = null)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            long remaining = size;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                if (beforeChunk is not null) await beforeChunk(token).ConfigureAwait(false);
                deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));
                int bytes = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, BufferSize)), deadline.Token).ConfigureAwait(false);
                if (bytes == 0) throw new EndOfStreamException(Lang.T("文件传输未完成，连接已断开。"));
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (beforeChunk is not null) await beforeChunk(token).ConfigureAwait(false);
                deadline.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));
                await destination.WriteAsync(buffer.AsMemory(0, bytes), deadline.Token).ConfigureAwait(false);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                remaining -= bytes;
                progress?.Invoke(size - remaining);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static string PublicMessage(Exception e) => e switch
    {
        RemoteException => Lang.T(e.Message),
        AuthenticationException => Lang.T("加密连接失败或设备身份已变更。请核对设备后重新配对。"),
        OperationCanceledException => Lang.T("操作超时或已取消。请检查连接后重试。"),
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => Lang.T("对方端口拒绝连接。请检查软件、端口和防火墙。"),
        SocketException => Lang.T("网络不可用。请检查两台电脑的网络和防火墙。"),
        EndOfStreamException => Lang.T("对方已断开连接。"),
        UnauthorizedAccessException => Lang.T("没有权限。请检查配对、共享权限和本机文件权限。"),
        IOException => e.Message,
        ArgumentException or InvalidOperationException => e.Message,
        _ => Lang.T("操作失败（{0}）。", e.GetType().Name)
    };
}
internal sealed class RemoteException(string message) : IOException(message);

internal sealed class Pairing
{
    private readonly object gate = new();
    private string? code;
    private long expires;
    private int attempts;
    public string Start()
    {
        lock (gate)
        {
            code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6");
            expires = Environment.TickCount64 + 180_000;
            attempts = 5;
            return code;
        }
    }
    public void Close() { lock (gate) code = null; }
    public bool Accept(string entered)
    {
        lock (gate)
        {
            if (code is null || Environment.TickCount64 >= expires || attempts-- <= 0) return false;
            bool valid = entered == code;
            if (valid) code = null;
            return valid;
        }
    }
}

internal sealed class RemoteClient(Identity identity, State state, Func<NetworkPlan?> local)
{
    public sealed class Channel(TcpClient tcp, SslStream stream, Greeting greeting, string key) : IDisposable
    {
        public SslStream Stream { get; } = stream;
        public Greeting Greeting { get; } = greeting;
        public string Key { get; } = key;
        public void Dispose() { Stream.Dispose(); tcp.Dispose(); }
    }

    private async Task<Channel> Open(IPAddress address, int port, string? expectedKey, CancellationToken token)
    {
        var network = local();
        if (network is null || !network.Contains(address))
            throw new IOException(Lang.T("设备地址不在当前局域网内，或本机网络尚未就绪。"));
        var tcp = new TcpClient(new IPEndPoint(network.Address, 0)) { NoDelay = true };
        SslStream? stream = null;
        try
        {
            await tcp.ConnectAsync(address, port, token).ConfigureAwait(false);
            string key = "";
            stream = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) =>
            {
                if (certificate is null) return false;
                using var item = new X509Certificate2(certificate);
                using var publicKey = item.GetECDsaPublicKey();
                if (publicKey is null || publicKey.KeySize != 256) return false;
                key = Convert.ToBase64String(publicKey.ExportSubjectPublicKeyInfo());
                return expectedKey is null || key == expectedKey;
            });
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "LanBridge", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, token).ConfigureAwait(false);
            var hello = await Wire.Receive<Greeting>(stream, token).ConfigureAwait(false);
            if (hello.Device is null || !hello.Device.Valid() || hello.Challenge is not { Length: 32 })
                throw new InvalidDataException(Lang.T("对方协议不兼容。"));
            return new(tcp, stream, hello, key);
        }
        catch
        {
            stream?.Dispose();
            tcp.Dispose();
            throw;
        }
    }

    public async Task<(Device Device, string Key)> Probe(IPAddress address, int port, CancellationToken token)
    {
        using var channel = await Open(address, port, null, token).ConfigureAwait(false);
        return (new Device(channel.Greeting.Device, address, DateTimeOffset.Now, Environment.TickCount64), channel.Key);
    }
    private async Task Prove(Channel channel, string? code, CancellationToken token)
    {
        await Wire.Send(channel.Stream, new Proof(identity.Id, identity.Name, local()?.Mac ?? identity.Mac,
            identity.Key, identity.Sign(Wire.BoundChallenge(channel.Greeting.Challenge, channel.Key)), code), token).ConfigureAwait(false);
        await Wire.GetReply(channel.Stream, token).ConfigureAwait(false);
    }
    public async Task Pair(Device device, string verifiedKey, string code, CancellationToken token)
    {
        using var channel = await Open(device.Address, device.Notice.Control, verifiedKey, token).ConfigureAwait(false);
        var hello = channel.Greeting.Device;
        if (hello.Id != device.Notice.Id || hello.Name != device.Notice.Name) throw new RemoteException("设备身份已变更。");
        await Prove(channel, code, token).ConfigureAwait(false);
        state.Remember(new(hello.Id, hello.Name, hello.Mac, verifiedKey, device.Address.ToString()));
    }
    public async Task<Channel> Connect(Device device, bool files, CancellationToken token)
    {
        var trusted = state.Current.Peers.FirstOrDefault(p => p.Id == device.Notice.Id && p.Name == device.Notice.Name)
            ?? throw new RemoteException("请先配对此设备。");
        // Port number and address are discovery hints. The saved key and identity authenticate the endpoint.
        var channel = await Open(device.Address, files ? device.Notice.Files : device.Notice.Control, trusted.Key, token).ConfigureAwait(false);
        try
        {
            if (channel.Greeting.Device.Id != trusted.Id || channel.Greeting.Device.Name != trusted.Name)
                throw new RemoteException("设备身份已变更。请核对后重新配对。");
            await Prove(channel, null, token).ConfigureAwait(false);
            return channel;
        }
        catch { channel.Dispose(); throw; }
    }
    public async Task<Reply> Call(Device device, Request request, CancellationToken token)
    {
        using var channel = await Connect(device, false, token).ConfigureAwait(false);
        await Wire.Send(channel.Stream, request, token).ConfigureAwait(false);
        return await Wire.GetReply(channel.Stream, token).ConfigureAwait(false);
    }
}
