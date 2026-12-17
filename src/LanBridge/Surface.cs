using System.Drawing.Drawing2D;

namespace LanBridge;

internal static class Surface
{
    public static readonly Color Paper = Color.FromArgb(246,246,248);
    public static readonly Color Hairline = Color.FromArgb(229,229,234);
    public static readonly Color Ink = Color.FromArgb(29,29,31);
    public static readonly Font Bold = new("Microsoft YaHei UI",12,FontStyle.Bold);

    public static void Text(Graphics g, string text, Rectangle rect, Color color, Font? font = null, bool right = false)
    {
        TextRenderer.DrawText(g, text, font ?? Body, rect, color, TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
            (right ? TextFormatFlags.Right : TextFormatFlags.Left));
    }
    private static readonly Font Body = new("Microsoft YaHei UI",12);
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
        view.Columns.Add("设备",205);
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
            using var background = new SolidBrush(e.Item?.Selected == true ? Color.FromArgb(224,239,255)
                : e.ItemIndex%2 == 0 ? Color.White : Paper);
            g.FillRectangle(background,r);
            if (e.ColumnIndex == 0 && e.Item?.Tag is FileEntry file)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int y = r.Top+r.Height/2;
                if (file.Directory)
                {
                    Fill(g,new(r.X+7,y-9,11,7), Color.FromArgb(82,180,238),2);
                    Fill(g,new(r.X+7,y-6,22,15), Color.FromArgb(109,201,250),3);
                }
                else
                {
                    Fill(g,new(r.X+10,y-10,16,21),Color.FromArgb(200,202,209),3);
                    Fill(g,new(r.X+11,y-9,14,19),Color.White,2);
                    g.DrawLine(Pens.Silver,r.X+14,y-2,r.X+21,y-2);
                    g.DrawLine(Pens.Silver,r.X+14,y+2,r.X+20,y+2);
                }
                r.X += 34;
                r.Width -= 34;
            }
            Text(g,e.SubItem?.Text ?? "",r,e.ColumnIndex==0 ? Ink : Studio.Muted);
        };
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
                Surface.Text(e.Graphics,pair[0],new(0,y,95,row),Studio.Muted);
                Surface.Text(e.Graphics,pair[1],new(92,y,width-92,row),Surface.Ink,null,true);
                e.Graphics.DrawLine(Pens.Gainsboro,3,y+row-1,width-3,y+row-1);
            }
            else Surface.Text(e.Graphics,line,new(0,y,width,row),Surface.Ink,Surface.Bold);
            y += row;
        }
    }
}


