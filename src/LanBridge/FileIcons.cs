using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace LanBridge;

// Draw from the remote name alone. Never ask the shell to open a remote path
// or load a thumbnail, executable icon or shortcut target.
internal sealed class FileIcons : IDisposable
{
    private enum Kind
    {
        Folder, Picture, Text, Pdf, Document, Sheet, Slides, Movie, Music, Archive,
        Code, Application, Link, Unknown
    }

    private readonly Dictionary<Kind, Bitmap> cache = new();
    private int size;

    private static Kind Classify(FileEntry file)
    {
        if (file.Link) return Kind.Link;
        if (file.Directory) return Kind.Folder;
        return Path.GetExtension(file.Name).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".jfif" or ".png" or ".gif" or ".bmp" or ".webp" or ".tif"
                or ".tiff" or ".svg" or ".ico" or ".heic" or ".avif" or ".dng" or ".psd" => Kind.Picture,
            ".txt" or ".log" or ".md" or ".markdown" or ".rtf" or ".nfo" or ".srt" or ".vtt" or ".lrc" => Kind.Text,
            ".pdf" => Kind.Pdf,
            ".doc" or ".docx" or ".docm" or ".odt" or ".wps" or ".pages" or ".epub" => Kind.Document,
            ".xls" or ".xlsx" or ".xlsm" or ".ods" or ".csv" or ".tsv" or ".et" or ".numbers" => Kind.Sheet,
            ".ppt" or ".pptx" or ".pptm" or ".ppsx" or ".odp" or ".dps" or ".key" => Kind.Slides,
            ".mp4" or ".m4v" or ".mov" or ".mkv" or ".avi" or ".wmv" or ".webm" or ".mpg"
                or ".mpeg" or ".flv" or ".m2ts" => Kind.Movie,
            ".mp3" or ".flac" or ".aac" or ".ogg" or ".wav" or ".m4a" or ".wma" or ".opus"
                or ".aif" or ".aiff" or ".mid" => Kind.Music,
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".bz2" or ".xz" or ".zst"
                or ".tgz" or ".cab" or ".iso" => Kind.Archive,
            ".cs" or ".csproj" or ".c" or ".cpp" or ".h" or ".hpp" or ".py" or ".js" or ".ts" or ".tsx"
                or ".jsx" or ".java" or ".go" or ".rs" or ".php" or ".sql" or ".json" or ".xml"
                or ".html" or ".htm" or ".css" or ".ini" or ".toml" or ".yaml" or ".yml" or ".vue"
                or ".jsonl" or ".xaml" or ".conf" or ".config" or ".properties" or ".env" or ".gitignore"
                or ".rb" or ".kt" or ".gd" or ".lua"
                or ".bat" or ".cmd" or ".ps1" or ".sh" => Kind.Code,
            ".exe" or ".dll" or ".msi" or ".msix" or ".appx" or ".appxbundle" or ".com" => Kind.Application,
            ".lnk" or ".url" or ".website" or ".webloc" => Kind.Link,
            _ => Kind.Unknown
        };
    }

    public void Draw(Graphics g, FileEntry file, Rectangle bounds)
    {
        // At most one raster per type, even for folders with thousands of files.
        if (size != bounds.Width)
        {
            Clear();
            size = bounds.Width;
        }
        var kind = Classify(file);
        if (!cache.TryGetValue(kind, out var icon))
        {
            icon = Render(kind, size);
            cache.Add(kind, icon);
        }
        g.DrawImageUnscaled(icon, bounds.Location);
    }

    private static Bitmap Render(Kind kind, int pixels)
    {
        var bitmap = new Bitmap(pixels, pixels, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(pixels / 28f, pixels / 28f);
        if (kind == Kind.Folder)
        {
            Surface.Fill(g, new(1, 4, 12, 10), Color.FromArgb(47, 153, 226), 3);
            Surface.Fill(g, new(1, 7, 26, 17), Color.FromArgb(47, 153, 226), 3);
            Surface.Fill(g, new(3, 9, 22, 6), Color.FromArgb(209, 239, 254), 2);
            using var front = Studio.Rounded(new(1, 10, 26, 15), 3);
            using var blue = new LinearGradientBrush(new Point(0, 10), new Point(0, 25),
                Color.FromArgb(112, 212, 255), Color.FromArgb(67, 175, 244));
            g.FillPath(blue, front);
            return bitmap;
        }

        if (kind is Kind.Text or Kind.Unknown)
        {
            using var page = new GraphicsPath();
            page.AddPolygon(new Point[] { new(5, 2), new(17, 2), new(23, 8), new(23, 26), new(5, 26) });
            using var border = new Pen(Color.FromArgb(150, 158, 170), 1.3f) { LineJoin = LineJoin.Round };
            g.FillPath(Brushes.White, page);
            g.DrawPath(border, page);
            g.DrawLines(border, new Point[] { new(17, 2), new(17, 8), new(23, 8) });
            if (kind == Kind.Text)
            {
                g.DrawLine(border, 9, 12, 19, 12);
                g.DrawLine(border, 9, 16, 19, 16);
                g.DrawLine(border, 9, 20, 16, 20);
            }
            return bitmap;
        }

        using var stroke = new Pen(Color.White, 1.8f)
        {
            LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round
        };
        void Tile(int red, int green, int blue) => Surface.Fill(g, new(2, 2, 24, 24), Color.FromArgb(red, green, blue), 6);
        switch (kind)
        {
            case Kind.Picture:
                Tile(24, 159, 169);
                g.FillEllipse(Brushes.White, 16, 6, 5, 5);
                g.FillPolygon(Brushes.White, new Point[] { new(5, 20), new(11, 10), new(16, 17), new(19, 14), new(23, 20) });
                break;
            case Kind.Pdf:
                Tile(221, 67, 70);
                using (var font = new Font("Segoe UI", 10, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString("PDF", font, Brushes.White, new PointF(14, 14), center);
                break;
            case Kind.Document:
                Tile(53, 126, 230);
                g.DrawLine(stroke, 8, 8, 15, 8);
                g.DrawLine(stroke, 8, 13, 20, 13);
                g.DrawLine(stroke, 8, 17, 20, 17);
                g.DrawLine(stroke, 8, 21, 16, 21);
                break;
            case Kind.Sheet:
                Tile(40, 161, 100);
                g.DrawRectangle(stroke, 7, 7, 14, 14);
                g.DrawLine(stroke, 7, 12, 21, 12);
                g.DrawLine(stroke, 7, 17, 21, 17);
                g.DrawLine(stroke, 13, 12, 13, 21);
                break;
            case Kind.Slides:
                Tile(232, 118, 50);
                g.DrawRectangle(stroke, 6, 7, 16, 11);
                g.DrawLine(stroke, 14, 18, 14, 22);
                g.DrawLine(stroke, 10, 22, 18, 22);
                g.FillPolygon(Brushes.White, new Point[] { new(12, 9), new(18, 12), new(12, 16) });
                break;
            case Kind.Movie:
                Tile(124, 92, 213);
                g.FillPolygon(Brushes.White, new Point[] { new(10, 7), new(21, 14), new(10, 21) });
                break;
            case Kind.Music:
                Tile(224, 75, 133);
                g.DrawLines(stroke, new Point[] { new(11, 19), new(11, 9), new(20, 7), new(20, 17) });
                g.FillEllipse(Brushes.White, 5, 16, 7, 6);
                g.FillEllipse(Brushes.White, 14, 14, 7, 6);
                break;
            case Kind.Archive:
                Tile(193, 137, 61);
                for (int i = 0; i < 5; i++)
                    g.FillRectangle(Brushes.White, i % 2 == 0 ? 11 : 14, 4 + i * 2, 3, 2);
                g.DrawRectangle(stroke, 11, 15, 6, 6);
                break;
            case Kind.Code:
                Tile(71, 87, 135);
                g.DrawLines(stroke, new Point[] { new(9, 10), new(5, 14), new(9, 18) });
                g.DrawLines(stroke, new Point[] { new(19, 10), new(23, 14), new(19, 18) });
                g.DrawLine(stroke, 16, 7, 12, 21);
                break;
            case Kind.Application:
                Tile(77, 134, 166);
                g.DrawRectangle(stroke, 6, 7, 16, 14);
                g.DrawLine(stroke, 6, 11, 22, 11);
                g.DrawLine(stroke, 10, 14, 10, 18);
                break;
            case Kind.Link:
                Tile(104, 119, 144);
                g.DrawLines(stroke, new Point[] { new(11, 8), new(20, 8), new(20, 17) });
                g.DrawLine(stroke, 8, 20, 20, 8);
                break;
        }
        return bitmap;
    }

    private void Clear()
    {
        foreach (var icon in cache.Values) icon.Dispose();
        cache.Clear();
    }

    public void Dispose() => Clear();
}
