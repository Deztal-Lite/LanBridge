namespace LanBridge;

internal sealed partial class MainForm
{
    private readonly ToolTip fileTip = new() { ShowAlways = true };
    private readonly ContextMenuStrip fileMenu = new();
    private readonly Label selectionInfo = new()
    {
        AutoEllipsis = true, Dock = DockStyle.Right, TextAlign = ContentAlignment.MiddleRight,
        ForeColor = Studio.Muted, UseMnemonic = false
    };
    private readonly SoftButton toggleStorage = new() { Dock = DockStyle.Right, Width = 90 };
    private readonly SoftButton toggleTasks = new() { Visible = false, AutoSize = true };
    private readonly SoftButton previousPage = new() { Text = Lang.T("上一页"), AutoSize = true };
    private readonly Stack<int> pageHistory = new();
    private readonly Stack<(int Page, int[] Earlier, string Name)> parents = new();
    private Button upButton = null!;
    private Button uploadButton = null!;
    private Button downloadButton = null!;
    private Button deleteButton = null!;
    private Button previewButton = null!;
    private Button editButton = null!;
    private CancellationTokenSource? listing;
    private bool tasksCollapsed;
    private bool storageCollapsed;
    private bool modifying;
    private bool previewing;
    private bool loaded;
    private bool renderingFiles;
    private bool selectionPending;
    private bool refreshPending;

    private sealed record Destination(Device Device, ShareView Share, string Folder);
    private sealed record TransferPath(string Remote, string Local);

    private void SetupFileBrowser(TableLayoutPanel browser)
    {
        currentPath.ForeColor = Studio.Muted;
        currentPath.UseMnemonic = false;
        diskTitle.UseMnemonic = false;
        var location = new Panel { Dock = DockStyle.Fill };
        var pages = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false };
        previousPage.Visible = more.Visible = false;
        previousPage.Click += (_, _) => Run(Previous);
        more.Click += (_, _) => Run(Next);
        pages.Controls.AddRange([previousPage, more]);
        location.Controls.Add(currentPath);
        location.Controls.Add(selectionInfo);
        location.Controls.Add(pages);
        browser.Controls.Add(location, 0, 3);
        browseTools.Visible = files.Visible = false;
        upButton = Add(browseTools, Lang.T("返回"), Upper);
        previewButton = Add(browseTools, Lang.T("预览"), OpenEntry);
        downloadButton = Add(browseTools, Lang.T("下载"), Download);
        uploadButton = Add(browseTools, Lang.T("上传"), Upload);
        deleteButton = Add(browseTools, Lang.T("删除"), DeleteItems);
        editButton = Add(browseTools, Lang.T("更多"), () =>
        {
            fileMenu.Show(editButton, 0, editButton.Height);
            return Task.CompletedTask;
        });
        foreach (Button button in browseTools.Controls)
        {
            button.MinimumSize = new Size(0, 33);
            button.AutoSize = false;
            button.Margin = new Padding(0, 2, 5, 2);
            button.Height = Math.Max(34, Font.Height + 9);
        }
        browseTools.AutoScroll = false;
        fileTip.SetToolTip(upButton, Lang.T("上一级文件夹") + "  (Alt+↑)");
        fileTip.SetToolTip(previewButton, Lang.T("预览") + "  (Space)");
        fileTip.SetToolTip(downloadButton, Lang.T("按住 Ctrl 或 Shift 多选文件，再下载到同一文件夹。"));
        fileTip.SetToolTip(deleteButton, Lang.T("从远程共享永久删除所选项目") + "  (Del)");
        fileTip.SetToolTip(uploadButton, Lang.T("选择多个文件或将文件拖到列表上传。"));
        fileTip.SetToolTip(editButton, Lang.T("更多"));

        browser.Controls.Add(browseTools, 0, 4);
        browseTools.SizeChanged += (_, _) => FitActions();
        browser.Controls.Add(files, 0, 5);
        files.MultiSelect = true;
        files.AllowDrop = true;
        files.ShowItemToolTips = true;
        files.ContextMenuStrip = fileMenu;
        fileMenu.Font = Font;
        fileMenu.Opening += (_, _) => PopulateMenu();
        files.DragEnter += CheckDrop;
        files.DragOver += CheckDrop;
        files.DragDrop += (_, e) =>
        {
            e.Effect = DragDropEffects.None;
            if (Target(true) is not { } target || e.Data?.GetData(DataFormats.FileDrop) is not string[] paths) return;
            e.Effect = DragDropEffects.Copy;
            Run(() => UploadFiles(target, paths));
        };
        files.KeyDown += FileKeyDown;
        files.DoubleClick += (_, _) => Run(OpenEntry);
        // A single Shift-click can select hundreds of rows. Coalesce their change notifications.
        files.SelectedIndexChanged += (_, _) =>
        {
            if (selectionPending || renderingFiles || quitting) return;
            selectionPending = true;
            BeginInvoke(() =>
            {
                selectionPending = false;
                UpdateFileActions();
            });
        };
        Surface.Table(files);
        files.Resize += (_, _) =>
        {
            int dateWidth = TextRenderer.MeasureText("2026-12-31 23:59", Font).Width + 12;
            files.Columns[2].Width = dateWidth;
            files.Columns[0].Width = Math.Max(115, files.ClientSize.Width - files.Columns[1].Width - dateWidth - 4);
            FitActions();
        };
    }

    private void ArrangeBrowser()
    {
        if (diskRows.Parent is not TableLayoutPanel table) return;
        var height = storageCollapsed ? 0 : ClientSize.Height < 710 || jobs.Visible ? 78 : 150;
        if (table.RowStyles[1].Height != height) table.RowStyles[1].Height = height;
        diskRows.Visible = !storageCollapsed;
        toggleStorage.Text = storageCollapsed ? Lang.T("展开") : Lang.T("收起");
    }

    private void FitActions()
    {
        if (browseTools.Parent is null) return;
        int width = browseTools.ClientSize.Width;
        if (width <= 0) return;
        selectionInfo.Width = Math.Min(width / 3, TextRenderer.MeasureText(selectionInfo.Text, Font).Width + 6);
        var buttons = browseTools.Controls.Cast<SoftButton>().ToArray();
        int[] labels = buttons.Select(b => TextRenderer.MeasureText(b.Text, Font).Width).ToArray();
        int available = width - buttons.Sum(b => b.Margin.Horizontal);
        int space = available - labels.Sum();
        // Keep the four main commands readable on small screens.
        bool compact = space < 12 * buttons.Length;
        if (compact)
        {
            labels[0] = labels[^1] = Font.Height;
            space = available - labels.Sum();
        }
        int padding = Math.Min(22, space / buttons.Length);
        for (int i = 0; i < buttons.Length; i++)
        {
            string? symbol = compact ? i == 0 ? "↑" : i == buttons.Length - 1 ? "⋯" : null : null;
            buttons[i].CompactLabel = symbol;
            buttons[i].Width = Math.Max(Font.Height, labels[i] + padding);
        }
    }

    private void CheckDrop(object? sender, DragEventArgs e)
    {
        e.Effect = uploadButton.Enabled && e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            && e.AllowedEffect.HasFlag(DragDropEffects.Copy) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private FileEntry[] Selection() =>
        files.SelectedItems.Cast<ListViewItem>().Select(row => (FileEntry)row.Tag!).ToArray();

    private Destination? Target(bool write = false)
    {
        if (!loaded || listing is not null || selected is not { } device || !LanService.Online(device)
            || !IsTrusted(device) || CurrentShare() is not { Available: true } share
            || (write && (modifying || !share.Writable))) return null;
        return new(device, share, folder);
    }

    private bool Here(Destination target) => !quitting && target.Device.Notice.Id == deviceKey
        && target.Share.Id == CurrentShare()?.Id && target.Folder == folder;

    private void UpdateFileActions()
    {
        if (quitting || renderingFiles || editButton is null) return;
        var entries = Selection();
        bool writable = Target(true) is not null;
        bool available = Target() is not null;
        bool single = entries is [{ Link: false }];
        int count = entries.Count(item => !item.Directory && !item.Link);
        upButton.Enabled = folder.Length > 0 && listing is null;
        previewButton.Text = single && entries[0].Directory ? Lang.T("打开") : Lang.T("预览");
        previewButton.Enabled = available && single && !previewing;
        downloadButton.Enabled = available && count > 0;
        uploadButton.Enabled = writable;
        deleteButton.Enabled = writable && (single || count > 0 && count == entries.Length);
        editButton.Enabled = available;
        selectionInfo.Text = entries.Length > 0 ? Lang.T("已选 {0} 项", entries.Length)
            : loaded ? Lang.T("{0} 项", files.Items.Count) : "";
        if (available && CurrentShare() is { } share)
        {
            string hint = share.Writable ? Lang.T("双击预览 · Ctrl / Shift 多选 · 拖入文件上传")
                : Lang.T("只读 · 请在副机切换为读写后上传或删除");
            if (files.Items.Count == 0 && share.Writable) hint = Lang.T("选择多个文件或将文件拖到列表上传。");
            currentPath.Text = folder.Length == 0 ? hint : $"{share.Name} / {folder}";
            fileTip.SetToolTip(currentPath, currentPath.Text);
        }
        FitActions();
    }

    private void PopulateMenu()
    {
        UpdateFileActions();
        var items = Selection();
        bool single = items is [{ Link: false }];
        bool writable = Target(true) is not null;
        while (fileMenu.Items.Count > 0) fileMenu.Items[0].Dispose();
        void Command(string label, string shortcut, bool enabled, Func<Task> handler)
        {
            var option = new ToolStripMenuItem(label) { Enabled = enabled, ShortcutKeyDisplayString = shortcut };
            option.Click += (_, _) => Run(handler);
            fileMenu.Items.Add(option);
        }
        Command(previewButton.Text, "Enter", previewButton.Enabled, OpenEntry);
        Command(Lang.T("下载"), "Ctrl+D", downloadButton.Enabled, Download);
        Command(Lang.T("上传"), "Ctrl+U", writable, Upload);
        Command(Lang.T("选中本页文件"), "Ctrl+A", files.Items.Count > 0, SelectFiles);
        fileMenu.Items.Add(new ToolStripSeparator());
        Command(Lang.T("新建文件夹"), "", writable, () => Change("mkdir"));
        Command(Lang.T("重命名"), "F2", writable && single, () => Change("rename"));
        Command(Lang.T("复制"), "", writable && single && !items[0].Directory, () => Change("copy"));
        Command(Lang.T("移动"), "", writable && single, () => Change("move"));
        Command(Lang.T("删除"), "Del", deleteButton.Enabled, DeleteItems);
        fileMenu.Items.Add(new ToolStripSeparator());
        Command(Lang.T("刷新"), "F5", true, RefreshNow);
    }

    private void FileKeyDown(object? sender, KeyEventArgs e)
    {
        Func<Task>? action = e.KeyData switch
        {
            Keys.Control | Keys.A => SelectFiles,
            Keys.Control | Keys.D => Download,
            Keys.Control | Keys.U => Upload,
            Keys.Delete => DeleteItems,
            Keys.F2 => () => Change("rename"),
            Keys.Enter or Keys.Space => OpenEntry,
            Keys.Back or (Keys.Alt | Keys.Up) => Upper,
            Keys.F5 => RefreshNow,
            _ => null
        };
        if (action is null) return;
        e.SuppressKeyPress = true;
        Run(action);
    }

    private Task SelectFiles()
    {
        renderingFiles = true;
        files.BeginUpdate();
        try
        {
            foreach (ListViewItem row in files.Items)
                row.Selected = row.Tag is FileEntry { Directory: false, Link: false };
        }
        finally { files.EndUpdate(); renderingFiles = false; }
        UpdateFileActions();
        return Task.CompletedTask;
    }

    private void ResetPath()
    {
        navigation++;
        listing?.Cancel();
        listing = null;
        refreshPending = false;
        folder = "";
        page = 0;
        nextPage = 0;
        loaded = false;
        pageHistory.Clear();
        parents.Clear();
        previousPage.Visible = more.Visible = false;
        files.Items.Clear();
        currentPath.Text = Lang.T("选择共享后可浏览文件");
        UpdateFileActions();
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : $"{path}/{name}";
    private Task Browse() => LoadPage(folder, page);

    // Commit the path and page only after the directory read succeeds. A failed navigation
    // must never leave rows from the previous directory attached to a different path.
    private async Task LoadPage(string path, int offset, Action? commit = null, string? focus = null)
    {
        if (quitting || selected is not { } device || CurrentShare() is not { Available: true } share) return;
        if (!await ConfirmOnline(device)) return;
        long guard = ++navigation;
        listing?.Cancel();
        using var timeout = Deadline(12);
        listing = timeout;
        currentPath.Text = Lang.T("正在打开 {0}…", Join(share.Name, path));
        UpdateFileActions();
        try
        {
            var reply = await lan.Client.Call(device, new Request("list", share.Id, path, Offset: offset), timeout.Token);
            if (quitting || navigation != guard || reply.Page is not { } entries) return;
            if (entries.Entries.Length == 0 && offset > 0 && offset == page && path == folder && pageHistory.Count > 0)
            {
                await Previous();
                return;
            }
            bool preserve = path == folder && offset == page;
            string[] names = focus != null ? [focus] : preserve ? Selection().Select(e => e.Name).ToArray() : [];
            int scroll = preserve ? files.TopItem?.Index ?? 0 : 0;
            commit?.Invoke();
            folder = path;
            page = offset;
            loaded = true;
            nextPage = entries.More ? entries.Next : 0;
            previousPage.Visible = more.Visible = pageHistory.Count > 0 || entries.More;
            previousPage.Enabled = pageHistory.Count > 0;
            more.Enabled = entries.More;
            DrawPage(entries, names, scroll);
            if (Visible && (!preserve || focus != null)) files.Focus();
        }
        catch (Exception) when (quitting || guard != navigation) { }
        catch
        {
            if (!loaded) currentPath.Text = Lang.T("共享路径不可用");
            throw;
        }
        finally
        {
            if (!quitting && guard == navigation)
            {
                listing = null;
                UpdateFileActions();
                if (refreshPending)
                {
                    refreshPending = false;
                    Run(Browse);
                }
            }
        }
    }

    private void DrawPage(FilePage entries, string[] names, int scroll)
    {
        renderingFiles = true;
        files.BeginUpdate();
        try
        {
            files.Items.Clear();
            foreach (var entry in entries.Entries.OrderByDescending(e => e.Directory).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                string label = entry.Link ? Lang.T("{0} [链接]", entry.Name) : entry.Name;
                var row = new ListViewItem([label, entry.Directory ? "" : Display.Bytes(entry.Size),
                    entry.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm")]) { Tag = entry, ToolTipText = entry.Name };
                files.Items.Add(row);
                row.Selected = names.Contains(entry.Name, StringComparer.Ordinal);
            }
        }
        finally { files.EndUpdate(); renderingFiles = false; }
        if (files.Items.Count > 0 && scroll > 0)
            files.TopItem = files.Items[Math.Min(files.Items.Count - 1, scroll)];
        if (files.SelectedItems.Count > 0)
        {
            files.SelectedItems[0].Focused = true;
            if (scroll == 0) files.SelectedItems[0].EnsureVisible();
        }
    }

    private Task Upper()
    {
        if (folder.Length == 0 || parents.Count == 0 || listing is not null) return Task.CompletedTask;
        var parent = parents.Peek();
        int cut = folder.LastIndexOf('/');
        return LoadPage(cut < 0 ? "" : folder[..cut], parent.Page, () =>
        {
            parents.Pop();
            pageHistory.Clear();
            foreach (int previous in parent.Earlier.Reverse()) pageHistory.Push(previous);
        }, parent.Name);
    }

    private Task Previous() => pageHistory.TryPeek(out int offset)
        ? LoadPage(folder, offset, () => pageHistory.Pop()) : Task.CompletedTask;

    private Task Next() => nextPage > page
        ? LoadPage(folder, nextPage, () => pageHistory.Push(page)) : Task.CompletedTask;

    private async Task OpenEntry()
    {
        if (previewing || Target() is not { } target || Selection() is not [{ Link: false } entry]) return;
        string path = Join(target.Folder, ShareFiles.Part(entry.Name));
        if (entry.Directory)
        {
            await LoadPage(path, 0, () =>
            {
                parents.Push((page, pageHistory.ToArray(), entry.Name));
                pageHistory.Clear();
            });
            return;
        }

        previewing = true;
        UpdateFileActions();
        try
        {
            await Preview.ShowAsync(this, lan.Client, target.Device, target.Share.Id, path, entry,
                lifetime.Token, () => Run(() => SaveFiles(target, [entry])));
        }
        finally { previewing = false; UpdateFileActions(); }
    }
}
