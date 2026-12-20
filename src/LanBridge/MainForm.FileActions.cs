namespace LanBridge;

internal sealed partial class MainForm
{
    private Task Download()
    {
        if (Target() is not { } target) return Task.CompletedTask;
        var filesOnly = Selection().Where(item => !item.Directory && !item.Link).ToArray();
        return filesOnly.Length == 0 ? Task.CompletedTask : SaveFiles(target, filesOnly);
    }

    private async Task SaveFiles(Destination target, FileEntry[] entries)
    {
        // Names in the listing come from the peer. Only a single safe component may
        // be appended to the directory the user picked.
        var names = entries.Select(item => ShareFiles.Part(item.Name)).ToArray();
        TransferPath[] paths;
        if (names.Length == 1)
        {
            using var dialog = new SaveFileDialog
            {
                Title = Lang.T("选择下载位置"), FileName = names[0], AddExtension = false, OverwritePrompt = false
            };
            while (true)
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string destination = dialog.FileName;
                if (!await Task.Run(() => File.Exists(destination) || Directory.Exists(destination))) break;
                if (quitting) return;
                MessageBox.Show(this, Lang.T("目标文件已存在。请选择不同的文件名。"), Lang.T("下载"),
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            paths = [new(Join(target.Folder, names[0]), dialog.FileName)];
        }
        else
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = Lang.T("选择 {0} 个文件的保存位置", names.Length), UseDescriptionForTitle = true
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            string destination = dialog.SelectedPath;
            paths = names.Select(name => new TransferPath(Join(target.Folder, name), Path.Combine(destination, name))).ToArray();
        }
        await QueueFiles(target, paths, false);
    }

    private Task Upload()
    {
        if (Target(true) is not { } target) return Task.CompletedTask;
        using var dialog = new OpenFileDialog
        {
            Title = Lang.T("选择要上传的文件"), Multiselect = true, CheckFileExists = true
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? UploadFiles(target, dialog.FileNames) : Task.CompletedTask;
    }

    private async Task UploadFiles(Destination target, string[] paths)
    {
        if (paths.Length == 0) return;
        var uploads = await Task.Run(() => paths.Select(local =>
        {
            if (!File.Exists(local)) throw new IOException(Lang.T("请选择文件，文件夹无法整组上传。"));
            return new TransferPath(Join(target.Folder, ShareFiles.Part(Path.GetFileName(local))), local);
        }).ToArray());
        await QueueFiles(target, uploads, true);
    }

    private async Task QueueFiles(Destination target, TransferPath[] paths, bool upload)
    {
        if (!Here(target) || Target(upload) is null)
        {
            if (!quitting) SetNote(Lang.T("共享状态已变化，请重新选择文件。"));
            return;
        }
        var batch = paths.Select(path => transfers.Start(target.Device, target.Share.Id, path.Remote, path.Local, upload)).ToArray();
        tasksCollapsed = false;
        PaintTransfers(true);
        SetNote(Lang.T("已加入 {0} 个传输任务", batch.Length));
        await Task.WhenAll(batch.Select(job => job.Completion));
        if (quitting) return;
        PaintTransfers(true);
        int done = batch.Count(job => job.Status().Status == "完成");
        int canceled = batch.Count(job => job.Status().Status == "已取消");
        var failed = batch.FirstOrDefault(job => job.Status().Status.StartsWith("失败：", StringComparison.Ordinal));
        string result = Lang.T("已完成 {0}/{1}，取消 {2}，失败 {3}", done, batch.Length, canceled, batch.Length - done - canceled);
        if (failed is not null) result += $"   {failed.Name}   {Lang.Result(failed.Status().Status)}";
        SetNote(result);
        if (upload && done > 0) await RefreshFolder(target);
    }

    private async Task RefreshFolder(Destination target)
    {
        if (!Here(target)) return;
        if (listing is not null) refreshPending = true;
        else await Browse();
    }

    private async Task Change(string action)
    {
        if (Target(true) is not { } target) return;
        var items = Selection();
        string source;
        string destination = "";
        bool directory = false;
        if (action == "mkdir")
        {
            string? name = Dialogs.Input(this, Lang.T("新建文件夹"), Lang.T("文件夹名称"));
            if (name is null) return;
            source = Join(target.Folder, ShareFiles.Part(name));
        }
        else
        {
            if (items is not [{ Link: false } entry]) return;
            directory = entry.Directory;
            source = Join(target.Folder, ShareFiles.Part(entry.Name));
            if (action == "rename")
            {
                string? name = Dialogs.Input(this, Lang.T("重命名"), Lang.T("新名称"), entry.Name);
                if (name is null || name == entry.Name) return;
                destination = Join(target.Folder, ShareFiles.Part(name));
                action = "move";
            }
            else
            {
                if (action == "copy" && directory) return;
                string? path = Dialogs.Input(this, action == "copy" ? Lang.T("复制文件") : Lang.T("移动项目"),
                    Lang.T("请输入同一共享内的目标相对路径，用 / 分隔，并包含文件名。"), source);
                if (path is null || path == source) return;
                destination = string.Join('/', path.Split('/').Select(ShareFiles.Part));
            }
        }
        if (!Here(target) || Target(true) is null) return;
        modifying = true;
        UpdateFileActions();
        try
        {
            using var timeout = Deadline(action == "copy" ? 610 : 12);
            if (action == "copy") SetNote(Lang.T("副机正在复制文件。"));
            await lan.Client.Call(target.Device, new Request(action, target.Share.Id, source, destination, Directory: directory), timeout.Token);
            SetNote(Lang.T("操作完成。"));
            await RefreshFolder(target);
        }
        finally { modifying = false; UpdateFileActions(); }
    }

    private async Task DeleteItems()
    {
        if (Target(true) is not { } target) return;
        var entries = Selection();
        if (entries.Length == 0 || entries.Any(e => e.Link || e.Directory && entries.Length > 1)) return;
        var requests = entries.Select(item => new Request("delete", target.Share.Id,
            Join(target.Folder, ShareFiles.Part(item.Name)), Directory: item.Directory)).ToArray();
        if (!ConfirmDelete(target, entries) || !Here(target) || Target(true) is null) return;
        modifying = true;
        UpdateFileActions();
        int removed = 0;
        string? failure = null;
        try
        {
            foreach (var request in requests)
            {
                if (quitting) return;
                try
                {
                    using var timeout = Deadline(12);
                    await lan.Client.Call(target.Device, request, timeout.Token);
                    removed++;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // A disconnected request may already have taken effect. Do not replay it.
                    failure = $"{request.Path}   {Wire.PublicMessage(e)}";
                    break;
                }
            }
            if (quitting) return;
            string result = Lang.T("已从 {0} 删除 {1}/{2} 项", target.Device.Notice.Name, removed, requests.Length);
            SetNote(failure is null ? result : $"{result}    {failure}");
            await RefreshFolder(target);
        }
        finally { modifying = false; UpdateFileActions(); }
    }

    private bool ConfirmDelete(Destination target, FileEntry[] entries)
    {
        using var dialog = new Form
        {
            Text = Lang.T("确认删除"), Font = Font, BackColor = Color.White, AutoScaleMode = AutoScaleMode.Font,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false,
            ClientSize = new Size(590, 315), Padding = new Padding(18)
        };
        var location = $"{target.Device.Notice.Name}   /   {Join(target.Share.Name, target.Folder)}";
        var title = new Label
        {
            Text = Lang.T("将永久删除 {0} 项，无法撤销。", entries.Length),
            Font = Studio.Section, Dock = DockStyle.Top, Height = 38, AutoEllipsis = true
        };
        var names = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, IntegralHeight = false, BorderStyle = BorderStyle.None };
        names.Items.AddRange(entries.Select(item => item.Name).ToArray());
        var path = new TextBox
        {
            ReadOnly = true, Text = location, Dock = DockStyle.Top, BackColor = Color.White, ForeColor = Studio.Muted,
            BorderStyle = BorderStyle.None
        };
        var buttons = Bar();
        buttons.Dock = DockStyle.Bottom;
        buttons.Height = 44;
        buttons.FlowDirection = FlowDirection.RightToLeft;
        var cancel = new SoftButton { Text = Lang.T("取消"), AutoSize = true, DialogResult = DialogResult.Cancel };
        var delete = new SoftButton { Text = Lang.T("删除"), AutoSize = true, DialogResult = DialogResult.OK };
        buttons.Controls.AddRange([delete, cancel]);
        dialog.Controls.Add(names);
        dialog.Controls.Add(path);
        dialog.Controls.Add(title);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => cancel.Focus();
        return dialog.ShowDialog(this) == DialogResult.OK;
    }
}
