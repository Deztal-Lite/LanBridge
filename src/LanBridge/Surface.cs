using System.Drawing.Drawing2D;

namespace LanBridge;

internal static class Surface
{
    public static readonly Color Paper = Color.FromArgb(246,246,248);
    public static readonly Color Hairline = Color.FromArgb(229,229,234);
    public static readonly Color Ink = Color.FromArgb(29,29,31);
    public static readonly Font Bold = new(Lang.FontFamily,12,FontStyle.Bold);

    public static void Text(Graphics g, string text, Rectangle rect, Color color, Font? font = null, bool right = false)
    {
        TextRenderer.DrawText(g, text, font ?? Body, rect, color, TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
            (right ? TextFormatFlags.Right : TextFormatFlags.Left));
    }
    private static readonly Font Body = new(Lang.FontFamily,12);
    public static void Fill(Graphics g, Rectangle rect, Color color, int radius)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        using var shape = Studio.Rounded(rect, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, shape);
    }

    public static void Rows(ListView view, int height)
    {
        var images = new ImageList { ImageSize = new Size(1,height) };
        view.SmallImageList = images;
        view.Disposed += (_,_) => images.Dispose();
    }

    public static void Devices(ListView view)
    {
        view.BackColor = Paper;
        view.HeaderStyle = ColumnHeaderStyle.None;
        view.Columns.Clear();
        view.Columns.Add(Lang.T("设备"),205);
        view.Resize += (_,_) => view.Columns[0].Width = Math.Max(1,view.ClientSize.Width-19);
        Rows(view,70);
        view.OwnerDraw = true;
        view.DrawColumnHeader += (_,e) => e.DrawDefault = true;
        view.DrawSubItem += (_,e) =>
        {
            if (e.Item?.Tag is not Device d) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.Bounds;
            if (e.Item.Selected) Fill(g, Rectangle.Inflate(r,-1,-3),Color.FromArgb(224,225,229),12);
            using var dot = new SolidBrush(LanService.Online(d) ? Color.FromArgb(48,179,89) : Color.Silver);
            g.FillEllipse(dot,r.X+10,r.Y+19,9,9);
            Text(g,d.Notice.Name,new(r.X+26,r.Y+9,r.Width-27,28),Ink,Bold);
            Text(g,d.Address.ToString(),new(r.X+26,r.Y+35,r.Width-27,25),Studio.Muted);
        };
    }

    public static void Table(ListView view)
    {
        Rows(view,40);
        var icons = new FileIcons();
        view.Disposed += (_, _) => icons.Dispose();
        view.OwnerDraw = true;
        view.DrawColumnHeader += (_,e) =>
        {
            e.Graphics.FillRectangle(Brushes.White,e.Bounds);
            Text(e.Graphics,e.Header?.Text ?? "",e.Bounds,Studio.Muted);
            e.Graphics.DrawLine(Pens.Gainsboro,e.Bounds.Left,e.Bounds.Bottom-1,e.Bounds.Right,e.Bounds.Bottom-1);
        };
        view.DrawSubItem += (_,e) =>
        {
            var r = e.Bounds;
            var g = e.Graphics;
            var file = e.Item?.Tag as FileEntry;
            bool selected = e.Item?.Selected == true;
            var color = e.ItemIndex % 2 == 0 ? Color.White : Paper;
            if (selected) color = file is null ? Color.FromArgb(224,239,255)
                : view.Focused ? Color.FromArgb(208, 231, 255) : Color.FromArgb(225, 232, 242);
            using var background = new SolidBrush(color);
            g.FillRectangle(background, r);
            if (file is not null && e.ColumnIndex == 0)
            {
                int margin = Math.Max(4, view.LogicalToDeviceUnits(6));
                int size = Math.Min(view.LogicalToDeviceUnits(26), r.Height - 4);
                if (e.Item!.Focused && view.Focused)
                {
                    // Keyboard focus can move independently from a multi-selection.
                    Fill(g, new(r.X, r.Top + 4, view.LogicalToDeviceUnits(3), r.Height - 8), Studio.Blue, 2);
                }
                if (size <= 0 || r.Width < size + margin) return;
                icons.Draw(g, file, new Rectangle(r.X + margin, r.Y + (r.Height - size) / 2, size, size));
                r.X += size + 2 * margin;
                r.Width -= size + 3 * margin;
                if (r.Width > 0) FileName(g, e.SubItem?.Text ?? file.Name, file, r, view.Font);
                return;
            }
            Text(g,e.SubItem?.Text ?? "",r,e.ColumnIndex == 0 || (file is not null && selected) ? Ink : Studio.Muted);
        };
    }

    private static void FileName(Graphics g, string label, FileEntry file, Rectangle bounds, Font font)
    {
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
        int Width(string value) => TextRenderer.MeasureText(g, value, font, Size.Empty, flags).Width;
        // Keep the extension visible so similarly named files are easy to tell apart.
        string extension = Path.GetExtension(file.Name);
        if (!file.Directory && !file.Link && extension.Length is > 1 and <= 12 && Width(label) > bounds.Width)
        {
            int width = Width(extension);
            if (bounds.Width - width > font.Height * 2)
            {
                TextRenderer.DrawText(g, extension, font, new Rectangle(bounds.Right - width, bounds.Y, width, bounds.Height), Ink, flags);
                bounds.Width -= width;
                label = file.Name[..^extension.Length];
            }
        }
        TextRenderer.DrawText(g, label, font, bounds, file.Link ? Studio.Muted : Ink, flags | TextFormatFlags.EndEllipsis);
    }
}

internal sealed class Facts : Panel
{
    public Facts()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        BackColor = Surface.Paper;
        Dock = DockStyle.Fill;
    }
    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        AutoScrollMinSize = new Size(0,Text.Split('\n').Length * (Font.Height+11));
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int row = Font.Height+11;
        int y = AutoScrollPosition.Y;
        int width = ClientSize.Width;
        foreach (string line in Text.Replace("\r","").Split('\n'))
        {
            var pair = line.Split("  ",2);
            if (pair.Length == 2)
            {
                int split = Math.Min(width / 2, TextRenderer.MeasureText(pair[0], Font).Width + 6);
                Surface.Text(e.Graphics,pair[0],new(0,y,split,row),Studio.Muted);
                Surface.Text(e.Graphics,pair[1],new(split,y,width-split,row),Surface.Ink,null,true);
                e.Graphics.DrawLine(Pens.Gainsboro,3,y+row-1,width-3,y+row-1);
            }
            else Surface.Text(e.Graphics,line,new(0,y,width,row),Surface.Ink,Surface.Bold);
            y += row;
        }
    }
}
