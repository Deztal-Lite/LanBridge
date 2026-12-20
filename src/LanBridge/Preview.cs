using System.Buffers.Binary;
using System.Text;

namespace LanBridge;

internal static class Preview
{
    internal const int ImageLimit = 8 * 1024 * 1024;
    private const int TextLimit = 256 * 1024;
    private static readonly HashSet<string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".log", ".csv", ".tsv", ".srt", ".vtt", ".lrc",
        ".json", ".jsonl", ".xml", ".xaml", ".yaml", ".yml", ".toml", ".ini", ".conf",
        ".config", ".properties", ".env", ".html", ".htm", ".css", ".svg", ".sql",
        ".js", ".ts", ".tsx", ".jsx", ".vue", ".py", ".rb", ".go", ".rs", ".php",
        ".c", ".h", ".cpp", ".hpp", ".cs", ".csproj", ".java", ".kt", ".gd",
        ".sh", ".bat", ".cmd", ".ps1", ".lua", ".gitignore"
    };

    internal static async Task<(byte[] Bytes, long Size)> ReadAsync(RemoteClient client, Device device,
        string shareId, string relativePath, int limit, CancellationToken token)
    {
        if (limit is < 0 or > ImageLimit) throw new ArgumentOutOfRangeException(nameof(limit));
        using var channel = await client.Connect(device, true, token).ConfigureAwait(false);
        await Wire.Send(channel.Stream, new Request("preview", shareId, relativePath, Size: limit), token).ConfigureAwait(false);
        var reply = await Wire.GetReply(channel.Stream, token).ConfigureAwait(false);
        if (reply.Size < 0) throw new IOException(Lang.T("远程文件大小无效。"));
        byte[] bytes = new byte[(int)Math.Min(limit, reply.Size)];
        await channel.Stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        await Wire.GetReply(channel.Stream, token).ConfigureAwait(false);
        return (bytes, reply.Size);
    }

    internal static async Task ShowAsync(Form owner, RemoteClient client, Device device, string shareId,
        string relativePath, FileEntry entry, CancellationToken token, Action? download = null)
    {
        if (entry.Directory || entry.Link) throw new IOException(Lang.T("请选择普通文件或文件夹。"));
        token.ThrowIfCancellationRequested();
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var window = new Form
        {
            Text = $"{entry.Name} · {Lang.T("预览")}", Font = owner.Font, BackColor = Color.White,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, KeyPreview = true,
            MinimumSize = new Size(480, 330), Size = new Size(Math.Min(910, owner.Width), Math.Min(695, owner.Height)),
            AutoScaleMode = AutoScaleMode.Font, Padding = new Padding(18)
        };
        var message = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            Text = Lang.T("正在加载预览…"), UseMnemonic = false
        };
        var footer = new Panel { Dock = DockStyle.Bottom, Height = Math.Max(52, window.Font.Height + 28), Padding = new Padding(0, 12, 0, 0) };
        var info = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Studio.Muted };
        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, FlowDirection = FlowDirection.RightToLeft
        };
        var close = new SoftButton { Text = Lang.T("关闭"), AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(close);
        window.CancelButton = close;
        if (download is not null)
            buttons.Controls.Add(new SoftButton { Text = Lang.T("下载"), AutoSize = true, DialogResult = DialogResult.OK });
        footer.Controls.Add(info);
        footer.Controls.Add(buttons);
        window.Controls.Add(message);
        window.Controls.Add(footer);

        Bitmap? picture = null;
        async Task Populate()
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(loading.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                string extension = Path.GetExtension(entry.Name).ToLowerInvariant();
                bool image = extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".jfif";
                bool text = TextTypes.Contains(extension) || entry.Name.ToLowerInvariant() is "readme" or "license" or "makefile";
                int limit = text ? TextLimit : image && entry.Size <= ImageLimit ? ImageLimit : 0;
                var (bytes, size) = await ReadAsync(client, device, shareId, relativePath, limit, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                info.Text = $"{Display.Bytes(size)}   ·   {entry.Modified.ToLocalTime():yyyy-MM-dd HH:mm}";
                if (size != entry.Size) { message.Text = Lang.T("文件已更改，请刷新后重试。"); return; }
                if (size == 0) { message.Text = Lang.T("空文件"); return; }
                if (image)
                {
                    if (size > ImageLimit) { message.Text = Lang.T("图片预览上限为 8 MiB、1600 万像素。"); return; }
                    picture = await Task.Run(() => DecodeImage(bytes), deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    message.Hide();
                    var view = new PictureBox { Dock = DockStyle.Fill, Image = picture, SizeMode = PictureBoxSizeMode.Zoom };
                    window.Controls.Add(view);
                    view.BringToFront();
                }
                else if (text)
                {
                    bool truncated = size > bytes.Length;
                    string content = await Task.Run(() => DecodeText(bytes, truncated), deadline.Token);
                    deadline.Token.ThrowIfCancellationRequested();
                    if (truncated) info.Text += "   ·   " + Lang.T("仅显示前 256 KiB");
                    message.Hide();
                    var view = new TextBox
                    {
                        Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
                        ScrollBars = ScrollBars.Both, WordWrap = false, BackColor = Color.White, Text = content
                    };
                    window.Controls.Add(view);
                    view.BringToFront();
                    view.Select(0, 0);
                    view.Focus();
                }
                else message.Text = $"{entry.Name}\r\n\r\n{Lang.T("此格式仅显示文件信息。")}";
            }
            catch (Exception e) when (!loading.IsCancellationRequested)
            {
                message.Text = e is RemoteException { Message: "文件端口只接受传输请求。" }
                    ? Lang.T("请更新副机以支持预览。") : Wire.PublicMessage(e);
            }
            catch (Exception) when (loading.IsCancellationRequested) { }
        }

        Task pending = Task.CompletedTask;
        window.Shown += (_, _) =>
        {
            if (token.IsCancellationRequested) window.Close();
            else pending = Populate();
        };
        window.FormClosing += (_, _) => loading.Cancel();
        using var closeOnExit = token.Register(() =>
        {
            try { if (window.IsHandleCreated) window.BeginInvoke(window.Close); }
            catch (InvalidOperationException) { /* The preview has already closed. */ }
        });
        try
        {
            var result = window.ShowDialog(owner);
            if (result == DialogResult.OK && !token.IsCancellationRequested) download?.Invoke();
        }
        finally
        {
            loading.Cancel();
            await pending;
            picture?.Dispose();
        }
    }

    // Treat markup and code as plain text. A partial multibyte character at the limit
    // must not force a valid UTF-8 file to fall back to another encoding.
    private static string DecodeText(byte[] bytes, bool truncated)
    {
        Encoding encoding = new UTF8Encoding(false, true);
        int offset = 0;
        foreach (var bom in new[] { Encoding.UTF32, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF8 })
        {
            if (!bytes.AsSpan().StartsWith(bom.Preamble)) continue;
            encoding = bom;
            offset = bom.Preamble.Length;
            break;
        }
        string Decode(Encoding selected)
        {
            char[] characters = new char[selected.GetMaxCharCount(bytes.Length)];
            int count = selected.GetDecoder().GetChars(bytes.AsSpan(offset), characters, !truncated);
            if (characters.AsSpan(0, count).Contains('\0')) throw new IOException(Lang.T("此格式仅显示文件信息。"));
            return new string(characters, 0, count).ReplaceLineEndings();
        }
        try { return Decode(encoding); }
        catch (DecoderFallbackException)
        {
            // Legacy Simplified Chinese text produced by Windows editors.
            return Decode(CodePagesEncodingProvider.Instance.GetEncoding(54936) ?? Encoding.Latin1);
        }
    }

    private static Bitmap DecodeImage(byte[] bytes)
    {
        const string invalid = "图片损坏或格式不受支持。";
        var (width, height) = Dimensions(bytes);
        if (width <= 0 || height <= 0) throw new IOException(Lang.T(invalid));
        if (width > 16384 || height > 16384 || (long)width * height > 16_000_000)
            throw new IOException(Lang.T("图片预览上限为 8 MiB、1600 万像素。"));
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: false);
            if (image.Width != width || image.Height != height) throw new IOException(Lang.T(invalid));
            double scale = Math.Min(1, 2048d / Math.Max(width, height));
            return new Bitmap(image, Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
        }
        catch (Exception e) when (e is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException)
        {
            throw new IOException(Lang.T(invalid), e);
        }
    }

    // Bound the *decoded* size before GDI+ allocates a raster. Never pass metafiles
    // or arbitrary files with a misleading extension to the image loader.
    private static (int Width, int Height) Dimensions(ReadOnlySpan<byte> data)
    {
        if (data.Length < 26) return default;
        if (data[0] == 0x89 && data[1..].StartsWith("PNG\r\n\u001a\n"u8) && data[12..].StartsWith("IHDR"u8))
            return (BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        if (data.StartsWith("BM"u8) && BinaryPrimitives.ReadInt32LittleEndian(data[14..]) >= 40)
        {
            int height = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
            if (height == int.MinValue) return default;
            return (BinaryPrimitives.ReadInt32LittleEndian(data[18..]), Math.Abs(height));
        }
        if (data[0] != 0xff || data[1] != 0xd8) return default;
        data = data[2..];
        while (data.Length >= 9 && data[0] == 0xff)
        {
            if (data[1] == 0xff) { data = data[1..]; continue; }
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
            if (length < 2 || length + 2 > data.Length || data[1] is 0xda or 0xd9) return default;
            if (data[1] is 0xc0 or 0xc1 or 0xc2 && length >= 8)
                return (BinaryPrimitives.ReadUInt16BigEndian(data[7..]), BinaryPrimitives.ReadUInt16BigEndian(data[5..]));
            data = data[(length + 2)..];
        }
        return default;
    }
}
