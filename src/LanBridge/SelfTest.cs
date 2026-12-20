using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LanBridge;

// Uses temporary profiles and local TLS sockets. The power handler is a fake.
internal static class SelfTest
{
    public static async Task<int> Run(string report)
    {
        var rows = new List<string>();
        string root = Path.Combine(Path.GetTempPath(), $"LanBridge-selftest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await Test(root, rows).ConfigureAwait(false);
            File.WriteAllLines(report, new[] { $"PASS · {DateTimeOffset.Now:O}" }.Concat(rows));
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllLines(report, new[] { $"FAIL · {DateTimeOffset.Now:O}" }.Concat(rows).Append(e.ToString()));
            return 1;
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task Test(string root, List<string> rows)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = deadline.Token;
        var plan = NetworkPlan.Find() ?? throw new InvalidOperationException("自测需要本机存在一个已连接的私有 IPv4 有线或无线网卡。");
        string source = Path.Combine(root, "shared");
        string readOnlyPath = Path.Combine(root, "readonly");
        string unavailablePath = Path.Combine(root, "missing-test");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(readOnlyPath);
        Directory.CreateDirectory(unavailablePath);
        File.WriteAllText(Path.Combine(source, "你好.txt"), "LanBridge 自测");
        string hostRoot = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
        string agentRoot = Directory.CreateDirectory(Path.Combine(root, "agent")).FullName;
        var host = new State(hostRoot);
        foreach (var (locale, title) in new[] { ("zh-Hans", "设置"), ("zh-Hant", "設定"), ("en", "Settings"), ("ja", "設定") })
        {
            host.Update(s => s with { Language = locale });
            Lang.Select(new State(hostRoot).Current.Language);
            Check(Lang.T("设置") == title, locale);
            Check(Lang.T("已配对 {0}。", "测试{A}").Contains("测试{A}"), "保留设备名");
            Check(Lang.T("副机将在 {0} 秒后{1}", 10, "X").Contains("10"), "倒计时");
        }
        Lang.Select("");
        rows.Add("PASS · 四种语言、语言保存、设备名和倒计时格式");
        var agent = new State(agentRoot);
        var open = ShareFiles.Add(source, "研发共享", true);
        var readOnly = ShareFiles.Add(readOnlyPath, "只读", false);
        var removable = ShareFiles.Add(unavailablePath, "可移除", true);
        string moved = unavailablePath + "-moved";
        Directory.Move(unavailablePath, moved);
        Check(!ShareFiles.Available(removable), "路径失效");
        Directory.Move(moved, unavailablePath);
        Check(ShareFiles.Available(removable), "路径恢复");
        Check(!ShareFiles.Available(removable with { Volume = "another volume" }), "阻止盘符复用");
        rows.Add("PASS · 路径失效、恢复、盘符复用保护");

        int[] ports = await Ports(plan.Address, 4).ConfigureAwait(false);
        int discoveryPort;
        using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)))
            discoveryPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        host.Update(s => s with { Agent = false, ControlPort = ports[0], FilePort = ports[1] });
        agent.Update(s => s with
        {
            Agent = true, ControlPort = ports[2], FilePort = ports[3], DiscoveryPort = discoveryPort,
            Shares = [open, readOnly, removable]
        });
        using var a = new Identity(hostRoot, plan.Mac);
        using var b = new Identity(agentRoot, plan.Mac);
        using (var reloaded = new Identity(agentRoot, plan.Mac))
            Check(reloaded.Id == b.Id && reloaded.Key == b.Key && a.Id != b.Id, "持久设备身份");
        await using var service = new LanService(agent, b, () => plan);
        await Until(() => service.Ready, token).ConfigureAwait(false);
        using (var udp = new UdpClient(new IPEndPoint(plan.Address, 0)))
        {
            byte[] notice = Codec.Encode(new Notice(Wire.Version, a.Id, a.Name, plan.Mac, WindowsInfo.Version,
                false, ports[0], ports[1], false));
            var endpoint = new IPEndPoint(plan.Address, discoveryPort);
            using var discoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            discoveryDeadline.CancelAfter(TimeSpan.FromSeconds(8));
            while (!service.Devices.Any(d => d.Notice.Id == a.Id))
            {
                await udp.SendAsync(notice, endpoint, discoveryDeadline.Token).ConfigureAwait(false);
                await Task.Delay(25, discoveryDeadline.Token).ConfigureAwait(false);
            }
        }
        rows.Add("PASS · UDP 心跳接收和局域网地址识别");
        var client = new RemoteClient(a, host, () => plan);
        var target = await client.Probe(plan.Address, ports[2], token).ConfigureAwait(false);
        Check(target.Device.Notice.Id == b.Id && target.Key == b.Key, "TLS 探测");
        Check(LanService.Online(target.Device with { Tick = Environment.TickCount64 - 14500 })
            && !LanService.Online(target.Device with { Tick = Environment.TickCount64 - 15000 }), "在线时限");

        host.Remember(new(b.Id, b.Name, plan.Mac, b.Key, plan.Address.ToString()));
        await Denied(() => client.Call(target.Device, new Request("details"), token), "服务端拒绝未知设备");
        await Denied(() => Preview.ReadAsync(client, target.Device, open.Id, "你好.txt", 80, token), "拒绝未配对预览");
        await Denied(() => client.Call(target.Device, new Request("restart"), token), "服务端拒绝未配对电源请求");
        string code = service.Pairing.Start();
        await Denied(() => client.Pair(target.Device, target.Key, code == "000000" ? "000001" : "000000", token), "错误配对码");
        await client.Pair(target.Device, target.Key, code, token).ConfigureAwait(false);
        await Denied(() => client.Pair(target.Device, target.Key, code, token), "已使用配对码");
        var restarted = new RemoteClient(a, new State(hostRoot), () => plan);
        var details = await restarted.Call(target.Device, new Request("details"), token).ConfigureAwait(false);
        Check(details.Details?.Shares.Length == 3 && details.Details.Disks.Length > 0, "重启载入信任与磁盘枚举");
        rows.Add("PASS · TLS、错误码拒绝、配对码单次使用、未配对拒绝、信任持久化与 15 秒时限");

        var page = await client.Call(target.Device, new Request("list", open.Id), token).ConfigureAwait(false);
        Check(page.Page!.Entries.Any(x => x.Name == "你好.txt"), "中文文件枚举");
        await Denied(() => client.Call(target.Device, new Request("list", open.Id, ".."), token), "拒绝越界");
        await Denied(() => client.Call(target.Device, new Request("mkdir", readOnly.Id, "禁止"), token), "只读权限");
        File.WriteAllText(Path.Combine(readOnlyPath, "sample.txt"), "abcdef");
        var previewData = await Preview.ReadAsync(client, target.Device, readOnly.Id, "sample.txt", 3, token);
        Check(previewData.Size == 6 && System.Text.Encoding.UTF8.GetString(previewData.Bytes) == "abc", "只读预览限制读取长度");
        await Denied(() => client.Call(target.Device, new Request("delete", readOnly.Id, "sample.txt"), token), "只读共享禁止删除");
        Check(File.Exists(Path.Combine(readOnlyPath, "sample.txt")), "只读文件保留");
        rows.Add("PASS · 已配对只读预览、读取长度上限、未配对拒绝及只读删除拦截");
        await client.Call(target.Device, new Request("mkdir", open.Id, "测试"), token).ConfigureAwait(false);
        await client.Call(target.Device, new Request("copy", open.Id, "你好.txt", "测试/副本.txt"), token).ConfigureAwait(false);
        await client.Call(target.Device, new Request("move", open.Id, "测试/副本.txt", "测试/改名.txt"), token).ConfigureAwait(false);
        await client.Call(target.Device, new Request("delete", open.Id, "测试/改名.txt"), token).ConfigureAwait(false);
        Check(!File.Exists(Path.Combine(source, "测试", "改名.txt")), "文件操作");
        agent.Update(s => s with { Paused = true });
        await Denied(() => Preview.ReadAsync(client, target.Device, open.Id, "你好.txt", 10, token), "暂停共享禁止预览");
        await Denied(() => client.Call(target.Device, new Request("list", open.Id), token), "暂停共享");
        agent.Update(s => s with { Paused = false });
        await Denied(() => client.Call(target.Device, new Request("restart"), token), "远控默认关闭");
        agent.Update(s => s with { AllowControl = true });
        service.Power = (action, _) => Task.FromResult("模拟：" + action);
        Check((await client.Call(target.Device, new Request("cancel"), token).ConfigureAwait(false)).Message == "模拟：cancel", "授权远程路由");
        rows.Add("PASS · 中文文件名、目录越界、只读、复制移动删除、暂停共享、远程权限与模拟执行");

        const long size = 1024L * 1024 * 1024 + 1024 * 1024;
        string seed = Path.Combine(root, "seed.bin");
        using (var file = File.Create(seed))
        {
            byte[] prefix = RandomNumberGenerator.GetBytes(64 * 1024);
            file.Write(prefix);
            file.SetLength(size);
            file.Position = size - prefix.Length;
            file.Write(prefix);
        }
        await using var hostService = new LanService(host, a, () => plan, discovery: false);
        await Until(() => hostService.Ready, token).ConfigureAwait(false);
        await using var transfers = new Transfers(hostService, host);
        string[] names = Enumerable.Range(1, 9).Select(i => $"队列 {i}.txt").ToArray();
        foreach (string name in names) File.WriteAllText(Path.Combine(root, name), name);
        var uploads = names.Select(name => transfers.Start(target.Device, open.Id, name, Path.Combine(root, name), true)).ToArray();
        await Task.WhenAll(uploads.Select(item => item.Completion)).WaitAsync(token);
        Check(uploads.All(job => job.Status().Status == "完成"), "批量上传");
        string downloads = Directory.CreateDirectory(Path.Combine(root, "downloads")).FullName;
        var batch = names.Select(name => transfers.Start(target.Device, open.Id, name, Path.Combine(downloads, name), false)).ToArray();
        await Task.WhenAll(batch.Select(item => item.Completion)).WaitAsync(token);
        Check(names.All(name => File.ReadAllText(Path.Combine(downloads, name)) == name), "多选下载逐个校验");
        var refused = transfers.Start(target.Device, readOnly.Id, "new.txt", Path.Combine(root, names[0]), true);
        await refused.Completion.WaitAsync(token);
        Check(refused.Status().Status.StartsWith("失败：") && !File.Exists(Path.Combine(readOnlyPath, "new.txt")), "只读拒绝上传");
        foreach (string name in names)
            await client.Call(target.Device, new Request("delete", open.Id, name), token);
        Check(names.All(name => !File.Exists(Path.Combine(source, name)) && File.Exists(Path.Combine(downloads, name))), "远程删除只影响共享端");
        rows.Add("PASS · 9 个文件排队上传、批量下载、内容校验、远程删除及只读上传拦截");
        var upload = transfers.Start(target.Device, open.Id, "large.bin", seed, true);
        await Until(() => upload.Status().Finished || upload.Status().Status == "传输中", token).ConfigureAwait(false);
        Check(upload.Toggle(), "暂停上传");
        await Task.Delay(150, token).ConfigureAwait(false);
        long pausedAt = upload.Status().Done;
        await Task.Delay(150, token).ConfigureAwait(false);
        Check(upload.Status().Paused && upload.Status().Done == pausedAt, "暂停时不继续读取文件");
        Check(upload.Toggle(), "恢复上传");
        await Until(() => upload.Status().Finished, token).ConfigureAwait(false);
        Check(upload.Status().Status == "完成" && upload.Status().Done == size, $"大文件上传：{upload.Status().Status}");
        string downloaded = Path.Combine(root, "download.bin");
        var download = transfers.Start(target.Device, open.Id, "large.bin", downloaded, false);
        await Until(() => download.Status().Finished, token).ConfigureAwait(false);
        Check(download.Status().Status == "完成" && new FileInfo(downloaded).Length == size, $"大文件下载：{download.Status().Status}");
        using (var original = File.OpenRead(seed))
        using (var copy = File.OpenRead(downloaded))
            Check((await SHA256.HashDataAsync(original, token).ConfigureAwait(false))
                .SequenceEqual(await SHA256.HashDataAsync(copy, token).ConfigureAwait(false)), "大文件 SHA-256 校验");
        rows.Add($"PASS · 上传和下载 {size:N0} 字节，暂停/继续，进度与最终 SHA-256 一致");

        var cancel = transfers.Start(target.Device, open.Id, "cancel.bin", seed, true);
        await Until(() => cancel.Status().Finished || cancel.Status().Done > 0, token).ConfigureAwait(false);
        cancel.Stop.Cancel();
        await Until(() => cancel.Status().Finished && service.ActiveTransfers == 0, token).ConfigureAwait(false);
        Check(cancel.Status().Status == "已取消" && !File.Exists(Path.Combine(source, "cancel.bin"))
            && !Directory.GetFiles(source, ".lanbridge-*.part").Any(), "取消后清理");
        rows.Add("PASS · 进行中取消与副机临时文件清理");

        string config = Path.Combine(root, "export.json");
        agent.Export(config);
        var imported = new State(Path.Combine(root, "restore"));
        imported.Import(config);
        Check(imported.Current.Shares.Length == 3 && imported.Current.Paused && !imported.Current.AllowControl, "配置导入");
        agent.Update(s => s with { Peers = [] });
        await Denied(() => client.Call(target.Device, new Request("details"), token), "撤销后拒绝");
        rows.Add("PASS · 导入后暂停与远程控制关闭、撤销信任立即生效");
    }
    private static async Task<int[]> Ports(IPAddress address, int count)
    {
        var listeners = Enumerable.Range(0, count).Select(_ => new TcpListener(address, 0)).ToArray();
        try
        {
            foreach (var item in listeners) item.Start();
            await Task.Yield();
            return listeners.Select(item => ((IPEndPoint)item.LocalEndpoint).Port).ToArray();
        }
        finally { foreach (var item in listeners) item.Stop(); }
    }
    private static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException("自测失败：" + name);
    }
    private static async Task Until(Func<bool> ready, CancellationToken token)
    {
        while (!ready()) await Task.Delay(10, token).ConfigureAwait(false);
    }
    private static async Task Denied(Func<Task> run, string name)
    {
        try { await run().ConfigureAwait(false); }
        catch (RemoteException) { return; }
        throw new InvalidOperationException("未按预期拒绝：" + name);
    }
}
