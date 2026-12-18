namespace LanBridge;

internal static class Dialogs
{
    public static string? Input(IWin32Window owner, string title, string prompt, string initial = "", bool password = false)
    {
        using var dialog = new Form
        {
            Text = title, StartPosition = FormStartPosition.CenterParent, Font = new Font(Lang.FontFamily, 12f),
            Size = new Size(620, password ? 320 : 240), MinimizeBox = false, MaximizeBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog, Padding = new Padding(14)
        };
        var label = new Label { Text = prompt, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        var text = new TextBox { Text = initial, UseSystemPasswordChar = password, Dock = DockStyle.Bottom };
        if (password) text.MaxLength = 6;
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 45, FlowDirection = FlowDirection.RightToLeft, WrapContents = false
        };
        var cancel = new SoftButton { Text = Lang.T("取消"), DialogResult = DialogResult.Cancel, AutoSize = true };
        var ok = new SoftButton { Text = Lang.T("确定"), DialogResult = DialogResult.OK, AutoSize = true };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        dialog.Controls.Add(label);
        dialog.Controls.Add(text);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => { text.Focus(); text.SelectAll(); };
        return dialog.ShowDialog(owner) == DialogResult.OK ? text.Text.Trim() : null;
    }
    public static Button Button(FlowLayoutPanel panel, string text, Action onClick)
    {
        var button = new SoftButton { Text = text, AutoSize = true, MinimumSize = new Size(0, 31), Margin = new Padding(0, 3, 5, 2) };
        button.Click += (_, _) => onClick();
        panel.Controls.Add(button);
        return button;
    }
    public static void Error(IWin32Window owner, Exception error) => MessageBox.Show(owner, Wire.PublicMessage(error),
        Lang.T("操作失败"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
}

internal sealed class ShareDialog : Form
{
    private readonly State state;
    private readonly ListView list = MainForm.Grid((Lang.T("名称"), 145), (Lang.T("权限"), 125), (Lang.T("状态"), 144), (Lang.T("本地路径"), 415));
    private readonly Label note = new() { Dock = DockStyle.Top, Height = 33, AutoEllipsis = true };
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 5000 };
    private bool refreshing;
    private bool saving;
    public ShareDialog(State state)
    {
        this.state = state;
        Text = Lang.T("管理本机共享");
        Font = new Font(Lang.FontFamily, 12f);
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1010, 490);
        Padding = new Padding(10);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, AutoScroll = true, WrapContents = false };
        Dialogs.Button(bar, Lang.T("添加只读共享"), () => Act(Add));
        Dialogs.Button(bar, Lang.T("切换只读 / 读写"), () => Act(ToggleAccess));
        Dialogs.Button(bar, Lang.T("重新绑定路径"), () => Act(Rebind));
        Dialogs.Button(bar, Lang.T("取消共享"), () => Act(Remove));
        Dialogs.Button(bar, Lang.T("暂停 / 恢复"), () => Act(() => Task.Run(() => state.Update(s => s with { Paused = !s.Paused }))));
        Dialogs.Button(bar, Lang.T("关闭"), Close);
        Controls.Add(list);
        Controls.Add(note);
        Controls.Add(bar);
        Shown += async (_, _) => { await RefreshRows(); if (!IsDisposed) refresh.Start(); };
        refresh.Tick += async (_, _) => await RefreshRows();
        FormClosed += (_, _) => { refresh.Stop(); refresh.Dispose(); };
    }
    private Share? Selected() => list.SelectedItems.Count == 0 ? null : list.SelectedItems[0].Tag as Share;
    private async void Act(Func<Task> change)
    {
        if (saving) return;
        saving = true;
        try { await change(); await RefreshRows(); }
        catch (Exception e) { if (!IsDisposed) Dialogs.Error(this, e); }
        finally { saving = false; }
    }
    private async Task RefreshRows()
    {
        if (refreshing || IsDisposed) return;
        refreshing = true;
        try
        {
            var current = state.Current;
            var rows = await Task.Run(() => current.Shares.Select(x => (Share: x, Available: ShareFiles.Available(x))).ToArray());
            if (IsDisposed) return;
            string? previous = Selected()?.Id;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var (share, available) in rows)
                {
                    var row = new ListViewItem([share.Name, share.Writable ? Lang.T("读写") : Lang.T("只读"), available ? Lang.T("可用") : Lang.T("路径不可用"), share.Path]) { Tag = share };
                    list.Items.Add(row);
                    row.Selected = previous == share.Id;
                }
            }
            finally { list.EndUpdate(); }
            note.Text = current.Paused ? Lang.T("本机共享已暂停。") : Lang.T("已配对的设备可以访问此列表。添加的共享默认为只读。");
        }
        catch (Exception e) { if (!IsDisposed) note.Text = Wire.PublicMessage(e); }
        finally { refreshing = false; }
    }
    private string? Folder(string title)
    {
        using var folder = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, ShowNewFolderButton = false };
        return folder.ShowDialog(this) == DialogResult.OK ? folder.SelectedPath : null;
    }
    private async Task Add()
    {
        string? directory = Folder(Lang.T("选择要共享的本地文件夹或磁盘"));
        if (directory is null) return;
        string suggestion = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        if (suggestion.Length == 0) suggestion = directory[..2];
        string? name = Dialogs.Input(this, Lang.T("添加共享"), Lang.T("在其他电脑上显示的名称"), suggestion);
        if (string.IsNullOrWhiteSpace(name)) return;
        await Task.Run(() =>
        {
            var share = ShareFiles.Add(directory, name, false);
            state.Update(s => s with { Shares = [.. s.Shares, share] });
        });
    }
    private async Task ToggleAccess()
    {
        if (Selected() is not { } target) return;
        if (!target.Writable && MessageBox.Show(this, Lang.T("开启读写后，已配对设备可修改和删除“{0}”中的文件。继续？", target.Name),
            Lang.T("确认开启读写"), MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        await Task.Run(() => state.Update(s => s with
        {
            Shares = s.Shares.Select(x => x.Id == target.Id ? x with { Writable = !x.Writable } : x).ToArray()
        }));
    }
    private async Task Remove()
    {
        if (Selected() is not { } target) return;
        await Task.Run(() => state.Update(s => s with { Shares = s.Shares.Where(x => x.Id != target.Id).ToArray() }));
    }
    private async Task Rebind()
    {
        if (Selected() is not { } target) return;
        string? path = Folder(Lang.T("选择“{0}”的新位置", target.Name));
        if (path is null) return;
        await Task.Run(() =>
        {
            var replacement = ShareFiles.Add(path, target.Name, target.Writable) with { Id = target.Id };
            state.Update(s => s with { Shares = s.Shares.Select(x => x.Id == target.Id ? replacement : x).ToArray() });
        });
    }
}

internal sealed class SettingsDialog : Form
{
    private readonly State state;
    private readonly string folder;
    private readonly ComboBox languages = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    private readonly CheckBox agent = new() { Text = Lang.T("作为副机"), AutoSize = true };
    private readonly CheckBox control = new() { Text = Lang.T("允许远程控制"), AutoSize = true };
    private readonly CheckBox startup = new() { Text = Lang.T("登录 Windows 后自动启动到托盘"), AutoSize = true };
    private readonly CheckBox paused = new() { Text = Lang.T("暂停本机共享"), AutoSize = true };
    private readonly NumericUpDown udp = Number(1024, 65535);
    private readonly NumericUpDown tcp = Number(1024, 65535);
    private readonly NumericUpDown file = Number(1024, 65535);
    private readonly NumericUpDown idle = Number(0, 1440);
    private readonly TextBox night = new() { Width = 135 };
    private readonly ListView trusted = MainForm.Grid((Lang.T("已配对主机名"), 175), ("MAC", 160), (Lang.T("设备 ID"), 420));
    private bool working;

    private static NumericUpDown Number(int min, int max) => new() { Minimum = min, Maximum = max, Width = 135 };
    public SettingsDialog(State state, string folder)
    {
        this.state = state;
        this.folder = folder;
        Text = Lang.T("设置与信任管理");
        Font = new Font(Lang.FontFamily, 12f);
        Size = new Size(930, 690);
        StartPosition = FormStartPosition.CenterParent;
        Padding = new Padding(10);
        var fields = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Top, Height = 304, Padding = new Padding(0, 0, 0, 6) };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        int row = 0;
        void Row(Control a, Control b)
        {
            fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 8));
            fields.Controls.Add(a, 0, row);
            fields.Controls.Add(b, 1, row++);
        }
        static Label LabelFor(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };
        languages.Items.AddRange([Lang.T("自动"), "简体中文", "繁體中文", "English", "日本語"]);
        Row(LabelFor(Lang.T("语言（重启生效）")), languages);
        Row(agent, control);
        Row(startup, paused);
        Row(LabelFor(Lang.T("发现端口 UDP")), udp);
        Row(LabelFor(Lang.T("控制与浏览端口 TCP")), tcp);
        Row(LabelFor(Lang.T("文件传输端口 TCP")), file);
        Row(LabelFor(Lang.T("副机自动睡眠（分钟，0 关闭）")), idle);
        Row(LabelFor(Lang.T("主机夜间睡眠（HH:mm，留空关闭）")), night);
        agent.CheckedChanged += (_, _) => control.Enabled = agent.Checked;

        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, AutoScroll = true, WrapContents = false };
        Dialogs.Button(footer, Lang.T("保存并关闭"), () => Do(Save));
        Dialogs.Button(footer, Lang.T("撤销所选信任"), () => Do(Revoke));
        Dialogs.Button(footer, Lang.T("导出配置"), () => Do(Export));
        Dialogs.Button(footer, Lang.T("导入配置"), () => Do(Import));
        Dialogs.Button(footer, Lang.T("打开数据目录"), () => Do(OpenFolder));
        Dialogs.Button(footer, Lang.T("关闭"), Close);
        Controls.Add(trusted);
        Controls.Add(fields);
        Controls.Add(footer);
        LoadSettings();
    }
    private async void Do(Func<Task> action)
    {
        if (working) return;
        working = true;
        try { await action(); }
        catch (Exception e) { if (!IsDisposed) Dialogs.Error(this, e); }
        finally { working = false; }
    }
    private void LoadSettings()
    {
        var s = state.Current;
        languages.SelectedIndex = Math.Max(0, Array.IndexOf(Lang.Codes, s.Language));
        agent.Checked = s.Agent;
        control.Checked = s.AllowControl;
        control.Enabled = s.Agent;
        startup.Checked = s.AutoStart;
        paused.Checked = s.Paused;
        udp.Value = s.DiscoveryPort;
        tcp.Value = s.ControlPort;
        file.Value = s.FilePort;
        idle.Value = s.IdleSleepMinutes;
        night.Text = s.NightSleep;
        trusted.Items.Clear();
        foreach (var p in s.Peers)
            trusted.Items.Add(new ListViewItem([p.Name, p.Mac, p.Id]) { Tag = p });
    }
    private async Task Save()
    {
        string originalLanguage = state.Current.Language;
        var next = state.Current with
        {
            Language = Lang.Codes[languages.SelectedIndex], Agent = agent.Checked, AllowControl = agent.Checked && control.Checked, AutoStart = startup.Checked,
            Paused = paused.Checked, DiscoveryPort = (int)udp.Value, ControlPort = (int)tcp.Value, FilePort = (int)file.Value,
            IdleSleepMinutes = (int)idle.Value, NightSleep = night.Text.Trim()
        };
        await Task.Run(() =>
        {
            bool previous = state.Current.AutoStart;
            state.Update(s => next with { Shares = s.Shares, Peers = s.Peers });
            if (previous == next.AutoStart) return;
            try { PowerControl.AutoStart(next.AutoStart); }
            catch
            {
                state.Update(s => s with { AutoStart = previous });
                throw;
            }
        });
        if (!IsDisposed && originalLanguage != next.Language)
        {

            MessageBox.Show(this, Lang.ForLanguage(next.Language,"请从托盘退出并重新打开邻机以切换语言。"), "LanBridge");

        }
        if (!IsDisposed) Close();
    }
    private async Task Revoke()
    {
        if (trusted.SelectedItems.Count == 0 || trusted.SelectedItems[0].Tag is not TrustedPeer p) return;
        if (MessageBox.Show(this, Lang.T("撤销 {0} 的信任？", p.Name), Lang.T("撤销信任"), MessageBoxButtons.OKCancel,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        await Task.Run(() => state.Update(s => s with { Peers = s.Peers.Where(x => x.Id != p.Id).ToArray() }));
        if (!IsDisposed) LoadSettings();
    }
    private async Task Export()
    {
        using var save = new SaveFileDialog { Filter = Lang.T("邻机设置 (*.json)|*.json"), FileName = "LanBridge-settings.json", Title = Lang.T("导出已保存的配置") };
        if (save.ShowDialog(this) == DialogResult.OK) await Task.Run(() => state.Export(save.FileName));
    }
    private async Task Import()
    {
        using var open = new OpenFileDialog { Filter = Lang.T("邻机设置 (*.json)|*.json"), Title = Lang.T("导入配置") };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        if (MessageBox.Show(this, Lang.T("导入将替换当前共享和运行设置，导入后先暂停共享。继续？"), Lang.T("确认导入"),
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        await Task.Run(() =>
        {
            bool startupWasEnabled = state.Current.AutoStart;
            state.Import(open.FileName);
            if (startupWasEnabled) PowerControl.AutoStart(false);
        });
        if (!IsDisposed) LoadSettings();
    }
    private Task OpenFolder()
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
