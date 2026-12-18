using System.Drawing.Drawing2D;
using System.Net;
using System.Runtime.InteropServices;
using Timer = System.Windows.Forms.Timer;

namespace LanBridge;

internal sealed class MainForm : Form
{
    private readonly State state;
    private readonly Identity identity;
    private readonly LanService lan;
    private readonly Transfers transfers;
    private readonly PowerControl power;
    private readonly string dataFolder;
    private readonly NotifyIcon tray;
    private readonly Icon icon;
    private readonly ToolStripMenuItem trayPause = new();
    private readonly Timer timer = new() { Interval = 1000 };
    private readonly CancellationTokenSource lifetime = new();
    private readonly Label overview = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 30, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label currentPath = new() { Dock = DockStyle.Top, Height = 30, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label diskTitle = Heading(Lang.T("本机概览"));
    private readonly ListView peers = Grid((Lang.T("状态"), 64), (Lang.T("主机名"), 176), ("IP", 134), ("MAC", 158), ("Windows", 210), (Lang.T("角色"), 74), (Lang.T("最后在线"), 110));
    private readonly ListView files = Grid((Lang.T("名称"), 206), (Lang.T("大小"), 104), (Lang.T("修改时间"), 155));
    private readonly ListView jobs = Grid((Lang.T("时间"), 92), (Lang.T("方向"), 110), (Lang.T("文件"), 188), (Lang.T("进度"), 115), (Lang.T("速度"), 120), (Lang.T("剩余"), 93), (Lang.T("状态"), 495));
    private readonly ComboBox shares = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, FormattingEnabled = true
    };
    private readonly FlowLayoutPanel diskRows = new() { Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
    private readonly Facts details = new();
    private readonly FlowLayoutPanel browseTools = Bar();
    private readonly Button previousPage;
    private readonly Panel transfersPane;
    private readonly ProgressBar progress = new() { Width = 155, Height = 22, Style = ProgressBarStyle.Continuous };
    private readonly Button more = new SoftButton() { AutoSize = true, Text = Lang.T("下一页"), Enabled = false };
    private readonly List<Button> writeButtons = [];
    private readonly List<Button> powerButtons = [];
    private readonly Button wake;
    private readonly Button pauseJob;
    private readonly Button cancelJob;
    private Button? downloadButton;
    private readonly bool quiet;
    private bool started;
    private bool quitting;
    private bool canClose;
    private bool updating;
    private bool refreshing;
    private bool autoSleeping;
    private bool pausePainting;
    private string deviceKey = "";
    private string deviceSignature = "";
    private string diskSignature = "";
    private string transferSignature = "";
    private Device? selected;
    private string folder = "";
    private int page;
    private int nextPage;
    private readonly Stack<int> pageHistory = new();
    private long navigation;
    private long nextDetails;
    private long lastInteraction = Environment.TickCount64;
    private long lastSleepAttempt;
    private DateOnly? lastNight;
    private string note = "";

    public MainForm(State state, Identity identity, LanService lan, string dataFolder, bool quiet)
    {
        this.state = state;
        this.identity = identity;
        this.lan = lan;
        this.quiet = quiet;
        this.dataFolder = dataFolder;
        transfers = new(lan, state);
        power = new(this, state, () => lan.ActiveTransfers > 0 || transfers.Active > 0);
        lan.Power = power.Remote;

        Font = new Font(Lang.FontFamily, 12f);
        ForeColor = Color.FromArgb(33, 33, 33);
        BackColor = Studio.Canvas;
        AutoScaleMode = AutoScaleMode.Font;
        WindowState = FormWindowState.Normal;
        StartPosition = FormStartPosition.CenterScreen;
        Text = Lang.T("邻机 · 局域网共享");
        MinimumSize = new Size(1060, 680);
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1360, 850);
        ClientSize = new Size(Math.Min(1360, area.Width - 50), Math.Min(780, area.Height - 75));
        KeyPreview = true;
        KeyDown += (_, _) => Activity();
        MouseDown += (_, _) => Activity();
        icon = MakeIcon();
        Icon = icon;

        var menu = new ContextMenuStrip { Font = Font };
        menu.Items.Add(Lang.T("打开窗口"), null, (_, _) => Reveal());
        trayPause.Click += (_, _) => Run(ToggleSharing);
        menu.Items.Add(trayPause);
        menu.Items.Add(Lang.T("退出"), null, (_, _) => Exit());
        menu.Opening += (_, _) => trayPause.Text = state.Current.Paused ? Lang.T("恢复共享") : Lang.T("暂停共享");
        tray = new NotifyIcon { Icon = icon, Text = Lang.T("邻机 · 局域网共享"), ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Reveal();

        BackColor = Color.White;
        ForeColor = Surface.Ink;
        var sidebar = new Panel { Dock = DockStyle.Left, Width = 258, Padding = new Padding(17,14,4,14), BackColor = Surface.Paper };
        var brand = Heading(Lang.T("邻机"));
        brand.Font = Studio.Title;
        brand.Dock = DockStyle.Top;
        brand.Height = 65;
        brand.Padding = new Padding(9,0,0,0);
        var caption = new Label { Text = Lang.T("局域网设备"), ForeColor = Studio.Muted, Dock = DockStyle.Top, Height = 35, Padding = new Padding(10,6,0,0) };
        Surface.Devices(peers);
        var links = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 176, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        void Link(string title,Func<Task> command)
        {
            var button = Add(links,title,command);
            button.AutoSize = false;
            button.Size = new Size(186,39);
            button.TextAlign = ContentAlignment.MiddleLeft;
        }
        Link(Lang.T("扫描网段"),Scan);
        Link(Lang.T("手动连接"),Manual);
        Link(Lang.T("本机共享"),EditShares);
        Link(Lang.T("设置"),EditSettings);
        sidebar.Controls.Add(peers);
        sidebar.Controls.Add(caption);
        sidebar.Controls.Add(brand);
        sidebar.Controls.Add(links);

        var header = new Panel { Dock = DockStyle.Top, Height = 76, Padding = new Padding(26,0,15,0) };
        var tools = Bar();
        tools.Dock = DockStyle.Right;
        tools.Width = 380;
        tools.Padding = new Padding(0,17,0,0);
        Add(tools,Lang.T("刷新"),RefreshNow);
        var showCode = Add(tools,Lang.T("显示配对码"),ShowCode);
        showCode.Visible = state.Current.Agent;
        tools.Width = showCode.Visible ? 380 : 225;
        Activated += (_,_) =>
        {
            showCode.Visible = state.Current.Agent;
            tools.Width = state.Current.Agent ? 380 : 225;
        };
        Add(tools,Lang.T("配对设备"),Pair);
        diskTitle.Font = Studio.Title;
        Surface.Table(jobs);
        header.Controls.Add(diskTitle);
        header.Controls.Add(tools);
        var context = new Panel { Dock = DockStyle.Top, Height = 38, Padding = new Padding(27,0,16,6) };
        overview.ForeColor = Studio.Muted;
        context.Controls.Add(overview);

        var browser = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(24,8,24,8) };
        browser.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        foreach (int height in new[]{40,154,48,42,44})
            browser.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
        browser.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        browser.Controls.Add(Heading(Lang.T("存储空间")),0,0);
        browser.Controls.Add(diskRows,0,1);
        var shareHeader = new Panel { Dock = DockStyle.Fill };
        var shareTitle = Heading(Lang.T("共享文件"));
        shareTitle.Dock = DockStyle.Left;
        shareTitle.Width = 122;
        shares.FlatStyle = FlatStyle.Flat;
        shares.BackColor = Surface.Paper;
        shares.Visible = false;
        shareHeader.Padding = new Padding(0,8,0,0);
        shareHeader.Controls.Add(shares);
        shareHeader.Controls.Add(shareTitle);
        browser.Controls.Add(shareHeader,0,2);
        currentPath.ForeColor = Studio.Muted;
        browser.Controls.Add(currentPath,0,3);
        browseTools.Visible = files.Visible = false;
        Add(browseTools,Lang.T("返回"),Upper);
        downloadButton = Add(browseTools,Lang.T("下载"),Download);
        writeButtons.Add(Add(browseTools,Lang.T("上传"),Upload));
        var modify = new ContextMenuStrip { Font = Font };
        foreach (var (label,op) in new[]{(Lang.T("新建文件夹"),"mkdir"),(Lang.T("重命名"),"rename"),(Lang.T("复制"),"copy"),(Lang.T("移动"),"move"),(Lang.T("删除"),"delete")})
            modify.Items.Add(label,null,(_,_)=>Run(()=>Change(op)));
        var edit = Add(browseTools,Lang.T("更多"),()=>Task.CompletedTask);
        edit.Click += (_,_) => modify.Show(edit,0,edit.Height);
        files.ContextMenuStrip = modify;
        modify.Opening += (_,e) => e.Cancel = !edit.Enabled;
        writeButtons.Add(edit);
        var prev = Add(browseTools,Lang.T("上一页"),Previous);
        prev.Visible = more.Visible = false;
        browseTools.Controls.Add(more);
        more.Click += (_,_) => Run(Next);
        previousPage = prev;
        browser.Controls.Add(browseTools,0,4);
        Surface.Table(files);
        files.Resize += (_,_) => files.Columns[0].Width = Math.Max(135,files.ClientSize.Width-280);
        browser.Controls.Add(files,0,5);
        diskRows.SizeChanged += (_,_) =>
        {
            foreach (Control row in diskRows.Controls) row.Width = Math.Max(1,diskRows.ClientSize.Width-22);
        };

        var infoTip = new ToolTip();

        details.TextChanged += (_,_) => infoTip.SetToolTip(details,details.Text);
        FormClosed += (_,_) => infoTip.Dispose();
        var right = new Panel { Dock = DockStyle.Right, Width = 329, BackColor = Surface.Paper, Padding = new Padding(19,11,19,14) };
        var rightTitle = Heading(Lang.T("设备信息"));
        rightTitle.Dock = DockStyle.Top;
        rightTitle.Height = 48;
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52, AutoScroll = true };
        var commands = new ContextMenuStrip { Font = Font };
        foreach (var (label,action) in new[]{(Lang.T("睡眠"),"sleep"),(Lang.T("锁定"),"lock"),(Lang.T("重启"),"restart"),(Lang.T("关机"),"shutdown"),(Lang.T("取消倒计时"),"cancel")})
            commands.Items.Add(label,null,(_,_)=>Run(()=>SendPower(action,label)));
        var control = Add(actions,Lang.T("远程控制"),()=>Task.CompletedTask);
        control.Click += (_,_)=>commands.Show(control,Point.Empty,ToolStripDropDownDirection.AboveRight);
        powerButtons.Add(control);
        wake = Add(actions,Lang.T("网络唤醒"),Wake);
        Add(actions,"?",()=>
        {
            MessageBox.Show(this,Lang.T("请在副机 BIOS 和物理网卡属性中启用魔术包唤醒，建议使用有线网卡。"),Lang.T("网络唤醒"));
            return Task.CompletedTask;
        });
        infoTip.SetToolTip(actions.Controls[^1],Lang.T("网络唤醒说明"));
        actions.Controls[^1].AutoSize = false;
        actions.Controls[^1].Size = new Size(32,34);
        right.Controls.Add(details);
        right.Controls.Add(rightTitle);
        right.Controls.Add(actions);
        FormClosed += (_,_) => { commands.Dispose(); modify.Dispose(); };

        var transferPanel = new Panel { Dock = DockStyle.Bottom, Height = 161, Padding = new Padding(18, 0, 18, 0) };
        var transferTools = Bar();
        transferTools.Dock = DockStyle.Top;
        transferTools.Height = 40;
        transferTools.Controls.Add(new Label { Text = Lang.T("传输任务"), Font = Studio.Section, AutoSize = true, Margin = new Padding(0, 9, 10, 0) });
        transferTools.Controls.Add(progress);
        progress.Visible = false;
        progress.Margin = new Padding(0, 8, 5, 0);
        pauseJob = Add(transferTools, Lang.T("暂停 / 继续"), () =>
        {
            SelectedJob()?.Toggle();
            PaintTransfers(true);
            return Task.CompletedTask;
        });
        cancelJob = Add(transferTools, Lang.T("取消任务"), () =>
        {
            var item = SelectedJob();
            if (item is not null && !item.Status().Finished) item.Stop.Cancel();
            return Task.CompletedTask;
        });
        Add(transferTools, Lang.T("历史记录"), ShowHistory);
        transferPanel.Controls.Add(jobs);
        transferPanel.Controls.Add(transferTools);
        transfersPane = transferPanel;
        transferPanel.Height = 48;
        pauseJob.Visible = cancelJob.Visible = false;
        jobs.Visible = false;
        jobs.Resize += (_,_) => jobs.Columns[6].Width = Math.Max(165,jobs.ClientSize.Width-739);
        Controls.Add(browser);
        Controls.Add(right);
        Controls.Add(transferPanel);
        status.Padding = new Padding(20,0,0,0);
        status.ForeColor = Studio.Muted;
        status.Visible = false;
        status.TextChanged += (_,_) => status.Visible = status.Text.Length > 0;
        Controls.Add(status);
        Controls.Add(context);
        Controls.Add(header);
        Controls.Add(sidebar);
        Resize += (_,_) =>
        {
            sidebar.Width = Math.Clamp(ClientSize.Width/5,206,258);
            right.Width = Math.Clamp(ClientSize.Width/4,289,329);
            browser.RowStyles[1].Height = ClientSize.Height < 710 ? 82 : 154;
        };
        peers.ShowItemToolTips = true;
        peers.SelectedIndexChanged += (_, _) =>
        {
            if (updating || peers.SelectedItems.Count == 0) return;
            Run(() => SelectDevice((Device)peers.SelectedItems[0].Tag!));
        };
        shares.SelectedIndexChanged += (_, _) =>
        {
            if (updating) return;
            Run(async () => { ResetPath(); await Browse(); });
        };
        files.SelectedIndexChanged += (_, _) => SetButtons();
        files.DoubleClick += (_, _) => Run(OpenEntry);
        jobs.SelectedIndexChanged += (_, _) => { if (!updating) SetJobButtons(); };
        timer.Tick += async (_, _) =>
        {
            try { await RefreshTick(); }
            catch (Exception e) { if (!quitting) SetNote(Wire.PublicMessage(e)); }
        };
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) Hide(); };
        VisibleChanged += (_, _) => timer.Interval = Visible ? 1000 : 5000;
        FormClosing += (_, e) => { if (!canClose) { e.Cancel = true; if (!quitting) Hide(); } };
        SetButtons();
        currentPath.Text = Lang.T("选择已配对的设备后可浏览共享");
        details.Text = Lang.T("选择左侧设备查看详情，或点击“刷新”查看本机状态。");
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && quiet && !started)
        {
            started = true;
            CreateHandle();
            timer.Interval = 5000;
            timer.Start();
            base.SetVisibleCore(false);
            return;
        }
        if (value && !started) { started = true; timer.Start(); }
        base.SetVisibleCore(value);
    }

    private void Reveal()
    {
        if (quitting) return;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        Activity();
        _ = RefreshTick();
    }
    private async void Exit()
    {
        if (quitting) return;
        if (transfers.Active + lan.ActiveTransfers > 0 && MessageBox.Show(this, Lang.T("退出会取消正在进行的传输。确定退出？"),
            Lang.T("退出"), MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        quitting = true;
        timer.Stop();
        lifetime.Cancel();
        tray.Visible = false;
        power.Dispose();
        try
        {
            await transfers.DisposeAsync();
            await lan.DisposeAsync();
        }
        catch (Exception e) { state.Log($"关闭程序：{e.Message}"); }
        finally
        {
            tray.Dispose();
            timer.Dispose();
            lifetime.Dispose();
            canClose = true;
            Close();
            icon.Dispose();
            Application.ExitThread();
        }
    }
    private void Activity()
    {
        lastInteraction = Environment.TickCount64;
        pausePainting = false;
    }
    private async void Run(Func<Task> action)
    {
        if (quitting) return;
        Activity();
        try { await action(); }
        catch (Exception e) { if (!quitting) SetNote(Wire.PublicMessage(e)); }
    }
    private void SetNote(string text)
    {
        note = text;
        if (!quitting) status.Text = note;
    }

    private async Task RefreshTick()
    {
        if (quitting) return;
        CheckSleep();
        if (!Visible || refreshing) return;
        long now = Environment.TickCount64;
        bool idle = now - lastInteraction >= 30_000 && transfers.Active == 0;
        if (idle && !pausePainting)
        {
            pausePainting = true;
            status.Text = note;
        }
        PaintDevices();
        PaintTransfers(false);
        if (selected is null && now >= nextDetails)
        {
            nextDetails = now + (idle ? 15000 : 5000);
            var local = await Task.Run(() => WindowsInfo.Snapshot(state.Current));
            if (!quitting && selected is null) ShowDetails(local);
        }
        if (selected is not null && now >= nextDetails)
        {
            nextDetails = now + (idle ? 15_000 : 5000);
            await RefreshDetails(false);
        }
    }
    private void CheckSleep()
    {
        if (autoSleeping || power.Pending || transfers.Active + lan.ActiveTransfers > 0) return;
        long now = Environment.TickCount64;
        if (now - lastSleepAttempt < 120_000) return;
        var s = state.Current;
        var local = DateTime.Now;
        bool night = !s.Agent && TimeOnly.TryParseExact(s.NightSleep, "HH:mm", out var target)
            && local.Hour == target.Hour && local.Minute == target.Minute && lastNight != DateOnly.FromDateTime(local);
        bool idle = s.Agent && s.IdleSleepMinutes > 0
            && PowerControl.UserIdle().TotalMinutes >= s.IdleSleepMinutes && now - lan.LastActivity >= s.IdleSleepMinutes * 60_000L
            && now - lastInteraction >= s.IdleSleepMinutes * 60_000L;
        if (!idle && !night) return;
        lastSleepAttempt = now;
        if (night) lastNight = DateOnly.FromDateTime(local);
        autoSleeping = true;
        _ = SleepAsync(night ? Lang.T("夜间定时") : Lang.T("空闲"));
    }
    private async Task SleepAsync(string reason)
    {
        try { await Task.Run(() => power.Sleep(reason)); }
        finally { autoSleeping = false; }
    }
    private async Task RefreshNow()
    {
        PaintDevices();
        if (selected is null)
        {
            var snapshot = await Task.Run(() => WindowsInfo.Snapshot(state.Current));
            if (!quitting && selected is null) ShowDetails(snapshot);
            return;
        }
        await RefreshDetails(true);
        if (CurrentShare() is { Available: true }) await Browse();
    }
    private async Task<bool> ConfirmOnline(Device device)
    {
        if (LanService.Online(device)) return true;
        await Task.CompletedTask;
        SetNote(Lang.T("此设备已离线。"));
        return false;
    }

    private void PaintDevices()
    {
        var settings = state.Current;
        var devices = lan.Devices.ToDictionary(d => d.Notice.Id);
        foreach (var peer in settings.Peers)
        {
            if (devices.ContainsKey(peer.Id)) continue;
            _ = IPAddress.TryParse(peer.Address, out var address);
            devices[peer.Id] = new(new Notice(Wire.Version, peer.Id, peer.Name, peer.Mac, "", true,
                settings.ControlPort, settings.FilePort, false), address ?? IPAddress.Any, DateTimeOffset.MinValue, -1);
        }
        var list = devices.Values.OrderByDescending(LanService.Online).ThenBy(d => d.Notice.Name).ThenBy(d => d.Notice.Id).ToArray();
        var plan = lan.Network;
        string header = plan is null ? $"{lan.Status}" :
            Lang.T("{0}    网关 {1}    本机 {2} / {3}    在线 {4}    {5}", plan.Subnet, plan.Gateway, plan.Address, Mac(plan.Mac), list.Count(LanService.Online), lan.Status);
        if (overview.Text != header) overview.Text = header;
        var stale = list.FirstOrDefault(d => LanService.Online(d) && settings.Peers.Any(p => p.Id != d.Notice.Id && p.Name == d.Notice.Name
            && list.Any(old => old.Notice.Id == p.Id && !LanService.Online(old))));
        if (stale is not null && note.Length == 0)
            status.Text = Lang.T("发现一台新设备（原 {0} 已离线）。请核对后重新配对。", stale.Notice.Name);
        if (deviceKey.Length > 0 && devices.TryGetValue(deviceKey, out var current)) selected = current;
        string signature = string.Join('|', list.Select(d => $"{d.Notice}/{d.Address}/{LanService.Online(d)}/{(pausePainting && LanService.Online(d) ? "" : d.Seen.ToString("HH:mm:ss"))}"));
        if (signature == deviceSignature) return;
        deviceSignature = signature;
        updating = true;
        peers.BeginUpdate();
        try
        {
            peers.Items.Clear();
            foreach (var d in list)
            {
                bool online = LanService.Online(d);
                var row = new ListViewItem([online ? Lang.T("● 在线") : Lang.T("○ 离线"), d.Notice.Name, d.Address.ToString(), Mac(d.Notice.Mac),
                    d.Notice.Windows, d.Notice.Agent ? Lang.T("副机") : Lang.T("主机"), d.Seen == DateTimeOffset.MinValue ? "—" : d.Seen.ToString("HH:mm:ss")]) { Tag = d };
                row.ToolTipText = Lang.T("{0}   {1}\n{2}   {3}\n{4}   最后在线 {5}", d.Notice.Name, d.Address, Mac(d.Notice.Mac), d.Notice.Windows, row.SubItems[5].Text, row.SubItems[6].Text);
                row.ForeColor = online ? Studio.Blue : Color.DimGray;
                peers.Items.Add(row);
                row.Selected = d.Notice.Id == deviceKey;
            }
        }
        finally { peers.EndUpdate(); updating = false; }
        SetButtons();
    }

    private async Task SelectDevice(Device d)
    {
        if (deviceKey != d.Notice.Id)
        {
            selected = d;
            deviceKey = d.Notice.Id;
            diskTitle.Text = $"{d.Notice.Name}";
            ResetPath();
            SetShares([]);
            details.Text = "";
            PaintDisks([]);
            SetButtons();
        }
        nextDetails = Environment.TickCount64 + 5000;
        await RefreshDetails(true);
    }
    private async Task RefreshDetails(bool explicitRefresh)
    {
        if (selected is not { } device || refreshing) return;
        if (!LanService.Online(device) || !IsTrusted(device))
        {
            details.Text = LanService.Online(device) ? Lang.T("{0}\r\n{1}\r\n\r\n配对后可查看磁盘和设备详情。", device.Notice.Name, device.Notice.Windows) :
                Lang.T("{0}\r\n\r\n设备已离线。已配对设备可发送网络唤醒包。", device.Notice.Name);
            if (diskRows.Controls.Count > 0) PaintDisks([]);
            return;
        }
        refreshing = true;
        try
        {
            using var timeout = Deadline(5);
            var reply = await lan.Client.Call(device, new Request("details"), timeout.Token);
            if (quitting || deviceKey != device.Notice.Id || reply.Details is not { } snapshot) return;
            ShowDetails(snapshot);
            SetShares(snapshot.Shares);
        }
        catch (Exception e) when (!quitting)
        {
            if (explicitRefresh) SetNote(Wire.PublicMessage(e));
        }
        finally { refreshing = false; }
    }
    private bool IsTrusted(Device device) => state.Current.Peers.Any(p => p.Id == device.Notice.Id && p.Name == device.Notice.Name);
    private void ShowDetails(MachineDetails s)
    {
        var uptime = DateTimeOffset.Now - s.BootTime;
        string text = $"{selected?.Notice.Windows ?? WindowsInfo.Version}\r\n" +
            Lang.T("{0}\r\nCPU 占用  {1}\r\n", Lang.T(s.CpuName), (s.CpuPercent is int cpu ? $"{cpu}%" : Lang.T("采样中"))) +
            Lang.T("内存总量  {0}\r\n可用内存  {1}\r\n", Display.Bytes(s.TotalRam), Display.Bytes(s.FreeRam)) +
            Lang.T("内存占用  {0}\r\n", (s.TotalRam == 0 ? Lang.T("不可用") : $"{1 - (double)s.FreeRam / s.TotalRam:P0}")) +
            Lang.T("进程数  {0}\r\n系统启动  {1}\r\n", s.ProcessCount, s.BootTime.ToLocalTime().ToString("MM-dd HH:mm")) +
            Lang.T("已运行  {0}天 {1}小时 {2}分\r\n", (int)uptime.TotalDays, uptime.Hours, uptime.Minutes) +
            Lang.T("电池  {0}\r\n温度  {1}", Lang.T(s.Battery), Lang.T(s.Temperature));
        if (details.Text != text) details.Text = text;
        PaintDisks(s.Disks);
    }
    private void PaintDisks(Disk[] disks)
    {
        string signature = string.Join('|', disks.Select(x => $"{x.Letter}/{x.Label}/{x.Format}/{x.Total}/{Math.Round(x.Free / 10485760d)}/{x.Type}"));
        if (signature == diskSignature) return;
        diskSignature = signature;
        diskRows.SuspendLayout();
        try
        {
            while (diskRows.Controls.Count > 0) diskRows.Controls[0].Dispose();
            foreach (var disk in disks)
            {
                var gauge = new DiskGauge(disk) { Width = Math.Max(285, diskRows.ClientSize.Width - 24), Height = 68, Margin = new Padding(0, 0, 0, 3) };
                diskRows.Controls.Add(gauge);
            }
        }
        finally { diskRows.ResumeLayout(); }
    }
    private ShareView? CurrentShare() => shares.SelectedItem as ShareView;
    private void SetShares(ShareView[] items)
    {
        shares.Visible = items.Length > 0;
        if (shares.Items.Cast<ShareView>().SequenceEqual(items)) return;
        string? prior = CurrentShare()?.Id;
        updating = true;
        shares.BeginUpdate();
        try
        {
            shares.Items.Clear();
            shares.Items.AddRange(items);
            int index = Array.FindIndex(items, s => s.Id == prior);
            shares.SelectedIndex = index >= 0 ? index : items.Length > 0 ? 0 : -1;
        }
        finally { shares.EndUpdate(); updating = false; }
        files.Visible = items.Length > 0;
        browseTools.Visible = items.Length > 0;
        if (CurrentShare()?.Id != prior) { ResetPath(); Run(Browse); }
        else if (CurrentShare()?.Available != true)
        {
            navigation++;
            files.Items.Clear();
            currentPath.Text = Lang.T("共享路径不可用");
        }
        else if (files.Items.Count == 0 && currentPath.Text == Lang.T("共享路径不可用")) Run(Browse);
        SetButtons();
    }
    private void ResetPath()
    {
        navigation++;
        folder = "";
        page = 0;
        nextPage = 0;
        pageHistory.Clear();
        previousPage.Visible = more.Visible = false;
        files.Items.Clear();
        currentPath.Text = Lang.T("选择共享后可浏览文件");
    }
    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}/{name}";
    private async Task Browse()
    {
        var share = CurrentShare();
        var device = selected;
        long guard = ++navigation;
        if (device is null || share is null) return;
        currentPath.Text = share.Available ? $"{share.Name} / {folder}" : Lang.T("共享路径不可用");
        more.Enabled = false;
        if (!share.Available || !await ConfirmOnline(device)) { files.Items.Clear(); return; }
        using var timeout = Deadline(12);
        var reply = await lan.Client.Call(device, new Request("list", share.Id, folder, Offset: page), timeout.Token);
        if (quitting || navigation != guard || reply.Page is not { } entries) return;
        files.BeginUpdate();
        try
        {
            files.Items.Clear();
            foreach (var entry in entries.Entries.OrderByDescending(e => e.Directory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                string first = entry.Link ? Lang.T("{0} [链接]", entry.Name) : entry.Directory ? $"{entry.Name} /" : entry.Name;
                var item = new ListViewItem([first, entry.Directory ? "" : Display.Bytes(entry.Size), entry.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm")]) { Tag = entry };
                files.Items.Add(item);
            }
            nextPage = entries.Next;
            previousPage.Visible = more.Visible = pageHistory.Count > 0 || entries.More;
            previousPage.Enabled = pageHistory.Count > 0;
            more.Enabled = entries.More;
        }
        finally { files.EndUpdate(); }
        SetButtons();
    }
    private async Task Upper()
    {
        if (folder.Length == 0) return;
        int cut = folder.LastIndexOf('/');
        folder = cut < 0 ? "" : folder[..cut];
        page = 0;
        pageHistory.Clear();
        await Browse();
    }
    private async Task Previous()
    {
        if (pageHistory.TryPop(out int prior)) { page = prior; await Browse(); }
    }
    private async Task Next()
    {
        if (nextPage > page)
        {
            pageHistory.Push(page);
            page = nextPage;
            await Browse();
        }
    }
    private FileEntry? Entry() => files.SelectedItems.Count == 0 ? null : (FileEntry?)files.SelectedItems[0].Tag;
    private async Task OpenEntry()
    {
        if (Entry() is not { Link: false } entry) return;
        if (!entry.Directory) { await Download(); return; }
        folder = Join(folder, entry.Name);
        page = 0;
        pageHistory.Clear();
        await Browse();
    }
    private Task Download()
    {
        if (selected is not { } d || CurrentShare() is not { Available: true } s || Entry() is not { Directory: false, Link: false } item)
            return Task.CompletedTask;
        using var dialog = new SaveFileDialog { Title = Lang.T("选择下载位置"), FileName = item.Name, AddExtension = false, OverwritePrompt = false };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            transfers.Start(d, s.Id, Join(folder, item.Name), dialog.FileName, false);
            PaintTransfers(true);
        }
        return Task.CompletedTask;
    }
    private Task Upload()
    {
        if (selected is not { } d || CurrentShare() is not { Available: true, Writable: true } s) return Task.CompletedTask;
        using var dialog = new OpenFileDialog { Title = Lang.T("选择要上传的文件") };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            transfers.Start(d, s.Id, Join(folder, ShareFiles.Part(Path.GetFileName(dialog.FileName))), dialog.FileName, true);
            PaintTransfers(true);
        }
        return Task.CompletedTask;
    }
    private async Task Change(string action)
    {
        if (selected is not { } d || CurrentShare() is not { Available: true, Writable: true } s) return;
        var entry = Entry();
        string remotePath;
        string target = "";
        if (action == "mkdir")
        {
            string? name = Dialogs.Input(this, Lang.T("新建文件夹"), Lang.T("文件夹名称"));
            if (name is null) return;
            remotePath = Join(folder, ShareFiles.Part(name));
        }
        else
        {
            if (entry is null || entry.Link) { SetNote(Lang.T("请选择普通文件或文件夹。")); return; }
            remotePath = Join(folder, entry.Name);
            if (action == "delete")
            {
                if (MessageBox.Show(this, Lang.T("永久删除“{0}”？文件夹必须为空。", entry.Name), Lang.T("确认删除"),
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            }
            else if (action == "rename")
            {
                string? name = Dialogs.Input(this, Lang.T("重命名"), Lang.T("新名称"), entry.Name);
                if (name is null || name == entry.Name) return;
                target = Join(folder, ShareFiles.Part(name));
                action = "move";
            }
            else
            {
                if (action == "copy" && entry.Directory) { SetNote(Lang.T("复制支持单个文件。")); return; }
                string? path = Dialogs.Input(this, action == "copy" ? Lang.T("复制文件") : Lang.T("移动项目"),
                    Lang.T("请输入同一共享内的目标相对路径，用 / 分隔，并包含文件名。"), remotePath);
                if (path is null || path == remotePath) return;
                target = string.Join('/', path.Split('/').Select(ShareFiles.Part));
            }
        }
        using var timeout = Deadline(action == "copy" ? 610 : 12);
        if (action == "copy") SetNote(Lang.T("副机正在复制文件。"));
        await lan.Client.Call(d, new Request(action, s.Id, remotePath, target, Directory: entry?.Directory ?? false), timeout.Token);
        await Browse();
        SetNote(Lang.T("操作完成。"));
    }

    private async Task ToggleSharing()
    {
        await Task.Run(() => state.Update(s => s with { Paused = !s.Paused }));
        SetNote(state.Current.Paused ? Lang.T("本机共享已暂停。") : Lang.T("本机共享已恢复。"));
    }
    private Task ShowCode()
    {
        if (!state.Current.Agent) { SetNote(Lang.T("请先在设置中切换为副机，再生成配对码。")); return Task.CompletedTask; }
        string code = lan.Pairing.Start();
        try
        {
            MessageBox.Show(this, Lang.T("配对码  {0}\r\n校验标记  {1}\r\n\r\n", code, Identity.ShortFingerprint(identity.Fingerprint)) +
                Lang.T("请在主机核对校验标记并输入配对码。安全起见，请保持此窗口打开直到配对完成。配对码 3 分钟内有效。"),
                Lang.T("副机配对"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally { lan.Pairing.Close(); }
        return Task.CompletedTask;
    }
    private async Task Pair()
    {
        if (selected is not { } d || !await ConfirmOnline(d)) { SetNote(Lang.T("请选择在线副机。")); return; }
        await PairWith(d.Address, d.Notice.Control);
    }
    private async Task PairWith(IPAddress address, int port)
    {
        (Device Device, string Key) found;
        using (var probe = Deadline(7)) found = await lan.Client.Probe(address, port, probe.Token);
        if (!found.Device.Notice.Agent) throw new RemoteException("这是主机角色。请先将对方切换为副机。");
        string fingerprint = Identity.ShortFingerprint(Identity.FingerprintOf(found.Key));
        string? code = Dialogs.Input(this, Lang.T("配对 {0}", found.Device.Notice.Name),
            Lang.T("校验标记\n{0}\n和副机屏幕上的标记完全一致时，输入副机配对码。", fingerprint), password: true);
        if (code is null) return;
        if (code.Length != 6 || !code.All(char.IsAsciiDigit)) throw new RemoteException("请输入 6 位数字配对码。");
        using var timeout = Deadline(10);
        await lan.Client.Pair(found.Device, found.Key, code, timeout.Token);
        lan.AddDiscovered(found.Device);
        await SelectDevice(found.Device);
        PaintDevices();
        SetNote(Lang.T("已配对 {0}。", found.Device.Notice.Name));
    }
    private async Task Manual()
    {
        string? input = Dialogs.Input(this, Lang.T("手动连接"), Lang.T("输入同一局域网内的副机 IPv4 地址。可追加 :端口。"), "192.168.31.");
        if (input is null) return;
        var parts = input.Split(':');
        int port = state.Current.ControlPort;
        if (parts.Length is < 1 or > 2 || !IPAddress.TryParse(parts[0], out var address) || !NetworkPlan.Private(address)
            || (parts.Length == 2 && !int.TryParse(parts[1], out port)) || port is < 1024 or > 65535)
            throw new IOException(Lang.T("IPv4 地址或端口无效。"));
        (Device Device, string Key) found;
        using (var probe = Deadline(7)) found = await lan.Client.Probe(address, port, probe.Token);
        lan.AddDiscovered(found.Device);
        await SelectDevice(found.Device);
        PaintDevices();
        if (!IsTrusted(found.Device)) SetNote(Lang.T("已找到副机。请选择配对设备。"));
    }
    private async Task Scan()
    {
        SetNote(Lang.T("正在并发探测当前网段。"));
        using var timeout = Deadline(24);
        var result = await lan.Scan(timeout.Token);
        PaintDevices();
        SetNote(Lang.T("扫描结束：找到 {0} 台运行本软件的电脑，另有 {1} 台回应 Ping。", result.Apps, result.PingOnly));
    }
    private async Task SendPower(string action, string label)
    {
        if (selected is not { } d || !await ConfirmOnline(d)) return;
        if (action is "shutdown" or "restart")
        {
            if (MessageBox.Show(this, Lang.T("请求{0} {1}？副机将显示 10 秒倒计时。", label, d.Notice.Name),
                Lang.T("确认电源操作"), MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            string? confirm = Dialogs.Input(this, Lang.T("再次确认{0}", label), Lang.T("请输入“{0}”确认。", label));
            if (confirm != label) return;
        }
        using var timeout = Deadline(10);
        var reply = await lan.Client.Call(d, new Request(action), timeout.Token);
        SetNote(Lang.T(reply.Message ?? "副机已接受指令。"));
    }
    private async Task Wake()
    {
        var p = state.Current.Peers.FirstOrDefault(p => p.Id == deviceKey);
        if (p is null) { SetNote(Lang.T("请先配对，以保存副机的物理网卡 MAC。")); return; }
        using var timeout = Deadline(5);
        await lan.Wake(p.Mac, timeout.Token);
        SetNote(Lang.T("唤醒包已发送给 {0}（{1}）。请等待设备上线。", p.Name, Mac(p.Mac)));
    }
    private void SetButtons()
    {
        bool paired = selected is { } d && IsTrusted(d);
        bool connected = paired && LanService.Online(selected!);
        bool writable = connected && CurrentShare() is { Writable: true, Available: true };
        foreach (var button in writeButtons) button.Enabled = writable;
        foreach (var button in powerButtons) button.Enabled = connected && selected!.Notice.Agent;
        if (downloadButton is not null) downloadButton.Enabled = connected && CurrentShare() is { Available: true } && Entry() is { Directory: false, Link: false };
        if (wake is not null) wake.Enabled = paired;
    }
    private Task EditShares()
    {
        using var dialog = new ShareDialog(state);
        dialog.ShowDialog(this);
        return Task.CompletedTask;
    }
    private Task EditSettings()
    {
        using var dialog = new SettingsDialog(state, dataFolder);
        dialog.ShowDialog(this);
        Text = Lang.T("邻机 · 局域网共享 · {0}", (state.Current.Agent ? Lang.T("副机") : Lang.T("主机")));
        if (!state.Current.Agent || !state.Current.AllowControl) power.Cancel();
        PaintDevices();
        SetButtons();
        return Task.CompletedTask;
    }
    private Task ShowHistory()
    {
        using var dialog = new Form { Text = Lang.T("传输历史 · 最近 100 条"), Font = Font, StartPosition = FormStartPosition.CenterParent, Size = new Size(890, 460) };
        var grid = Grid((Lang.T("完成时间"), 175), (Lang.T("方向"), 70), (Lang.T("文件"), 255), (Lang.T("已传输"), 105), (Lang.T("结果"), 420));
        foreach (var row in state.History)
            grid.Items.Add(new ListViewItem([row.At.ToLocalTime().ToString("MM-dd HH:mm:ss"), Lang.T(row.Direction), row.Name, Display.Bytes(row.Bytes), Lang.Result(row.Result)]));
        dialog.Controls.Add(grid);
        dialog.ShowDialog(this);
        return Task.CompletedTask;
    }
    private TransferJob? SelectedJob() => jobs.SelectedItems.Count == 0 ? null : (TransferJob?)jobs.SelectedItems[0].Tag;
    private void PaintTransfers(bool force)
    {
        var current = SelectedJob();
        var items = transfers.Jobs.Reverse().Select(x => (Job: x, View: x.Status())).ToArray();
        string signature = string.Join('|', items.Select(x => $"{x.View.Finished}:{x.View.Done}:{x.View.Status}"));
        if (!force && signature == transferSignature) return;
        transferSignature = signature;
        bool expanded = items.Length > 0;
        jobs.Visible = expanded;
        transfersPane.Height = expanded ? 142 : 48;
        pauseJob.Visible = cancelJob.Visible = items.Any(item => !item.View.Finished);
        updating = true;
        jobs.BeginUpdate();
        try
        {
            jobs.Items.Clear();
            foreach (var (item, view) in items)
            {
                string eta = !view.Paused && !view.Finished && view.Speed > 0
                    ? TimeSpan.FromSeconds(Math.Min((view.Size - view.Done) / view.Speed, 359999)).ToString(@"hh\:mm\:ss") : "—";
                string ratio = view.Size > 0 ? $"{(double)view.Done / view.Size:P0}" : view.Status == "完成" ? "100%" : "—";
                var row = new ListViewItem([item.Started.ToString("HH:mm:ss"), Lang.T(item.Direction), item.Name, ratio,
                    view.Paused || view.Finished || view.Speed <= 0 ? "—" : Lang.T("{0}/秒", Display.Bytes(view.Speed)), eta, Lang.Result(view.Status)]) { Tag = item };
                jobs.Items.Add(row);
                row.Selected = item == (current ?? items[0].Job);
            }
        }
        finally { jobs.EndUpdate(); updating = false; }
        SetJobButtons();
    }
    private void SetJobButtons()
    {
        var current = SelectedJob()?.Status();
        pauseJob.Enabled = current is { Finished: false } && current.Value.Status != "正在连接";
        cancelJob.Enabled = current is { Finished: false };
        progress.Visible = current.HasValue;
        progress.Value = current is { Size: > 0 } ? (int)Math.Min(100, current.Value.Done * 100d / current.Value.Size)
            : current is { Status: "完成" } ? 100 : 0;
    }

    private CancellationTokenSource Deadline(int seconds)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        return timeout;
    }
    private static string Mac(string hex) => hex.Length == 12 ? string.Join('-', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))) : "—";
    private static FlowLayoutPanel Bar() => new() { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true, Margin = Padding.Empty };
    private Button Add(FlowLayoutPanel panel, string caption, Func<Task> action)
    {
        var button = new SoftButton { Text = caption, AutoSize = true, MinimumSize = new Size(0, 31), Margin = new Padding(0, 2, 6, 2) };
        button.Click += (_, _) => Run(action);
        panel.Controls.Add(button);
        return button;
    }
    private static Label Heading(string text) => new() { Font = Studio.Section, Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private static Panel Section(string title, Control control)
    {
        var panel = new Panel { Dock = DockStyle.Fill };
        var label = Heading(title);
        label.Dock = DockStyle.Top;
        label.Height = 29;
        panel.Controls.Add(control);
        panel.Controls.Add(label);
        return panel;
    }
    internal static ListView Grid(params (string Label, int Width)[] columns)
    {
        var grid = new BufferedListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, BorderStyle = BorderStyle.None };
        foreach (var (label, width) in columns) grid.Columns.Add(label, width);
        return grid;
    }
    private static Icon MakeIcon()
    {
        using var surface = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(surface);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var stroke = new Pen(Color.White, 2);
        graphics.FillRectangle(Brushes.DodgerBlue, 1, 1, 30, 30);
        graphics.DrawRectangle(stroke, 6, 7, 8, 8);
        graphics.DrawRectangle(stroke, 18, 17, 8, 8);
        graphics.DrawLines(stroke, new Point[] { new(10, 15), new(10, 21), new(18, 21) });
        IntPtr native = surface.GetHicon();
        using var wrapped = Icon.FromHandle(native);
        var result = (Icon)wrapped.Clone();
        DestroyIcon(native);
        return result;
    }
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Text = Lang.T("邻机 · 局域网共享 · {0}", (state.Current.Agent ? Lang.T("副机") : Lang.T("主机")));
        shares.Format += (_, args) =>
        {
            if (args.ListItem is ShareView item)
                args.Value = Lang.T("{0}  [{1}]", item.Name, (!item.Available ? Lang.T("路径不可用") : item.Writable ? Lang.T("读写") : Lang.T("只读")));
        };
        SetJobButtons();
        if (selected is null) Run(RefreshNow);
    }

    private sealed class BufferedListView : ListView
    {
        public BufferedListView() { DoubleBuffered = true; }
    }

    private sealed class DiskGauge(Disk disk) : Control
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Surface.Fill(g,new Rectangle(2,12,42,32),Color.FromArgb(226,227,231),8);
            Surface.Fill(g,new Rectangle(8,33,30,4),Color.FromArgb(145,147,153),2);
            Surface.Text(g,$"{disk.Letter.TrimEnd('\\')}  {disk.Label}",new(57,0,Math.Max(1,Width-215),28),Surface.Ink,Surface.Bold);
            Surface.Text(g,$"{Lang.T(disk.Type)}  ·  {disk.Format}",new(57,0,Width-58,28),Studio.Muted,null,true);
            Surface.Fill(g,new Rectangle(60,30,Width-65,6),Surface.Hairline,3);
            if (disk.Total > 0)
            {
                int fill = (int)((Width-65)*Math.Clamp(1-(double)disk.Free/disk.Total,0,1));
                Surface.Fill(g,new Rectangle(60,30,fill,6),Color.FromArgb(126,130,139),3);
            }
            Surface.Text(g,Lang.T("可用 {0}，共 {1}", Display.Bytes(disk.Free), Display.Bytes(disk.Total)),new(57,38,Width-58,27),Studio.Muted);
        }
    }
}
