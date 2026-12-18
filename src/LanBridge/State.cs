using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LanBridge;

internal sealed record Share(string Id, string Name, string Path, bool Writable, string Volume);
internal sealed record TrustedPeer(string Id, string Name, string Mac, string Key, string Address);
internal sealed record TransferRecord(DateTimeOffset At, string Name, string Direction, long Bytes, string Result);
internal sealed record Settings
{
    public string Language { get; init; } = "";
    public bool Agent { get; init; }
    public int DiscoveryPort { get; init; } = 39100;
    public int ControlPort { get; init; } = 39100;
    public int FilePort { get; init; } = 39101;
    public bool Paused { get; init; }
    public bool AllowControl { get; init; }
    public bool AutoStart { get; init; }
    public int IdleSleepMinutes { get; init; }
    public string NightSleep { get; init; } = "";
    public Share[] Shares { get; init; } = [];
    public TrustedPeer[] Peers { get; init; } = [];
}
internal sealed record IdentityData(Guid Instance, string Mac);
internal static class Codec
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { MaxDepth = 24 };
    public static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);
    public static T Decode<T>(ReadOnlySpan<byte> bytes) =>
        JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new InvalidDataException(Lang.T("数据为空。"));
    public static void Write<T>(string path, T value) => Atomic(path, Encode(value));
    public static void Atomic(string path, byte[] bytes)
    {
        string temporary = path + ".new";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}
internal sealed class State
{
    private readonly object gate = new();
    private Settings settings;
    private readonly string root;
    private TransferRecord[] history;
    public State(string root)
    {
        this.root = root;
        Directory.CreateDirectory(root);
        settings = Load("settings.json", new Settings());
        Validate(settings);
        history = Load<TransferRecord[]>("transfers.json", []);
    }
    private T Load<T>(string name, T fallback)
    {
        string path = Path.Combine(root, name);
        return File.Exists(path) ? Codec.Decode<T>(File.ReadAllBytes(path)) : fallback;
    }
    public Settings Current => Volatile.Read(ref settings);
    public TransferRecord[] History => Volatile.Read(ref history);
    public void Update(Func<Settings, Settings> change)
    {
        lock (gate)
        {
            var next = change(settings);
            Validate(next);
            Codec.Write(Path.Combine(root, "settings.json"), next);
            Volatile.Write(ref settings, next);
        }
    }
    public void Remember(TrustedPeer peer) =>
        Update(old => old with { Peers = [.. old.Peers.Where(p => p.Id != peer.Id), peer] });
    public void Record(TransferRecord entry)
    {
        lock (gate)
        {
            var next = history.Prepend(entry).Take(100).ToArray();
            Codec.Write(Path.Combine(root, "transfers.json"), next);
            Volatile.Write(ref history, next);
        }
    }
    public void Export(string path)
    {
        // Portable backup deliberately requires a new trust decision on the importing computer.
        Codec.Write(path, Current with { Peers = [], AllowControl = false, AutoStart = false });
    }
    public void Import(string path)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException(Lang.T("配置文件过大。"));
        var incoming = Codec.Decode<Settings>(File.ReadAllBytes(path));
        Update(old => incoming with
        {
            Language = old.Language, Peers = old.Peers, AllowControl = false, AutoStart = false, Paused = true
        });
    }
    public void Log(string message)
    {
        try
        {
            lock (gate)
            {
                string path = Path.Combine(root, $"log-{DateTime.Now:yyyyMMdd}.txt");
                if (!File.Exists(path))
                    foreach (string old in Directory.GetFiles(root, "log-*.txt").OrderDescending().Skip(6))
                        File.Delete(old);
                if (!File.Exists(path) || new FileInfo(path).Length < 128 * 1024)
                    File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message.Replace('\r', ' ').Replace('\n', ' ')}\r\n");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void Validate(Settings s)
    {
        if (new[] { s.DiscoveryPort, s.ControlPort, s.FilePort }.Any(p => p is < 1024 or > 65535)
            || s.ControlPort == s.FilePort || s.IdleSleepMinutes is < 0 or > 1440
            || s.NightSleep is null || (s.NightSleep.Length > 0 && !TimeOnly.TryParseExact(s.NightSleep, "HH:mm", out _))
            || s.Shares is null || s.Shares.Length > 128 || s.Peers is null || s.Peers.Length > 256)
            throw new InvalidDataException(Lang.T("配置无效。请检查端口、定时时间和配置格式。"));
        if (s.Shares.Any(x => x is null || !Guid.TryParse(x.Id, out _) || string.IsNullOrWhiteSpace(x.Name)
            || x.Name.Length > 120 || !ShareFiles.IsLocal(x.Path) || string.IsNullOrWhiteSpace(x.Volume))
            || s.Shares.Select(x => x.Id).Distinct().Count() != s.Shares.Length)
            throw new InvalidDataException(Lang.T("共享配置无效。请使用本地盘符和有效的共享名称。"));
        if (s.Peers.Any(x => x is null || x.Id is null || x.Id.Length != 64 || string.IsNullOrWhiteSpace(x.Name)
            || x.Key is null || x.Key.Length > 256 || !NetworkPlan.ValidMac(x.Mac)))
            throw new InvalidDataException(Lang.T("信任列表格式无效。"));
    }
}

internal sealed class Identity : IDisposable
{
    public string Id { get; }
    public string Mac { get; }
    public string Name { get; } = Environment.MachineName;
    public X509Certificate2 Certificate { get; }
    public string Key { get; }
    public string Fingerprint => FingerprintOf(Key);
    public static string FingerprintOf(string key) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(key)));
    public static string ShortFingerprint(string fingerprint) =>
        string.Join(" ", Enumerable.Range(0, 5).Select(i => fingerprint.Substring(i * 4, 4)));

    public Identity(string root, string? preferredMac = null)
    {
        string path = Path.Combine(root, "identity.json");
        IdentityData data;
        if (File.Exists(path))
            data = Codec.Decode<IdentityData>(File.ReadAllBytes(path));
        else
        {
            var mac = preferredMac ?? NetworkPlan.Find()?.Mac ?? NetworkPlan.PhysicalMac();
            if (mac is null)
                throw new InvalidOperationException(Lang.T("未找到物理网卡。请启用一个有线或无线网卡后再启动。"));
            data = new(Guid.NewGuid(), mac);
        }
        if (data.Instance == Guid.Empty || !NetworkPlan.ValidMac(data.Mac))
            throw new InvalidDataException(Lang.T("设备身份文件无效。"));
        Mac = data.Mac;
        Id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{Mac}/{data.Instance:D}")));
        string certificatePath = Path.Combine(root, "identity.pfx");
        if (File.Exists(certificatePath))
            Certificate = new X509Certificate2(File.ReadAllBytes(certificatePath), "", X509KeyStorageFlags.UserKeySet);
        else
        {
            using var privateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=LanBridge", privateKey, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
            byte[] pfx = created.Export(X509ContentType.Pfx, "");
            Codec.Atomic(certificatePath, pfx);
            // Schannel needs a user key container for the server handshake. The certificate
            // owns this temporary import, so no certificate store entry or persistent import is added.
            Certificate = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet);
        }
        using var key = Certificate.GetECDsaPrivateKey() ?? throw new CryptographicException(Lang.T("设备私钥不可用。"));
        Key = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        if (!File.Exists(path)) Codec.Write(path, data);
    }

    public byte[] Sign(byte[] challenge)
    {
        using var key = Certificate.GetECDsaPrivateKey() ?? throw new CryptographicException(Lang.T("设备私钥不可用。"));
        return key.SignData(challenge, HashAlgorithmName.SHA256);
    }

    public static bool Verify(string keyText, byte[] challenge, byte[] signature)
    {
        try
        {
            using var key = ECDsa.Create();
            byte[] bytes = Convert.FromBase64String(keyText);
            key.ImportSubjectPublicKeyInfo(bytes, out int read);
            return read == bytes.Length && key.KeySize == 256 && key.VerifyData(challenge, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return false; }
    }
    public void Dispose() => Certificate.Dispose();
}

internal sealed record NetworkPlan(IPAddress Address, IPAddress Mask, IPAddress Gateway, IPAddress Broadcast,
    string Mac, string Description)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Hardware = new();
    public static bool ValidMac(string? mac) => mac is { Length: 12 } && mac.All(Uri.IsHexDigit)
        && mac != "000000000000" && mac != "FFFFFFFFFFFF";
    public static bool Private(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168);
    }
    public bool Contains(IPAddress other) => Private(other) && (Number(other) & Number(Mask)) == (Number(Address) & Number(Mask));
    public string Subnet => $"{FromNumber(Number(Address) & Number(Mask))}/{System.Numerics.BitOperations.PopCount(Number(Mask))}";
    public static uint Number(IPAddress address) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
    public static IPAddress FromNumber(uint number)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, number);
        return new IPAddress(bytes);
    }
    private static IEnumerable<NetworkInterface> Physical() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Wireless80211)
        .Where(n => ValidMac(Convert.ToHexString(n.GetPhysicalAddress().GetAddressBytes()))
            && Hardware.GetOrAdd(n.Id, WindowsInfo.HardwareAdapter))
        .OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211).ThenBy(n => n.Id);
    public static string? PhysicalMac() => Physical().Select(n => Convert.ToHexString(n.GetPhysicalAddress().GetAddressBytes())).FirstOrDefault();
    public static NetworkPlan? Find()
    {
        var candidates = new List<NetworkPlan>();
        foreach (var nic in Physical().Where(n => n.OperationalStatus == OperationalStatus.Up))
        {
            var properties = nic.GetIPProperties();
            var gateway = properties.GatewayAddresses.Select(g => g.Address).FirstOrDefault(Private) ?? IPAddress.Any;
            var mac = Convert.ToHexString(nic.GetPhysicalAddress().GetAddressBytes());
            foreach (var config in properties.UnicastAddresses)
            {
                if (!Private(config.Address) || config.IPv4Mask is null) continue;
                var broadcast = FromNumber(Number(config.Address) | ~Number(config.IPv4Mask));
                candidates.Add(new(config.Address, config.IPv4Mask, gateway, broadcast, mac, nic.Name));
            }
        }
        return candidates.OrderByDescending(n => n.Gateway.ToString() == "192.168.31.1")
            .ThenByDescending(n => n.Address.ToString().StartsWith("192.168.31.", StringComparison.Ordinal))
            .ThenBy(n => n.Gateway.Equals(IPAddress.Any)).FirstOrDefault();
    }
}

