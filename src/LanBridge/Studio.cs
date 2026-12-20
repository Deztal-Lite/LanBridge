using System.Drawing.Drawing2D;

namespace LanBridge;

internal static class Studio
{
    public static readonly Color Canvas = Color.FromArgb(242, 244, 248);
    public static readonly Color Blue = Color.FromArgb(0, 113, 227);
    public static readonly Color Muted = Color.FromArgb(104, 104, 110);
    public static readonly Font Section = new(Lang.FontFamily, 13, FontStyle.Bold);
    public static readonly Font Title = new(Lang.FontFamily, 20, FontStyle.Bold);

    public static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Max(1, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

}

// Native buttons keep keyboard navigation, default actions and accessibility.
internal sealed class SoftButton : Button
{
    private bool hover;
    private string? compactLabel;
    public string? CompactLabel
    {
        get => compactLabel;
        set
        {
            if (compactLabel == value) return;
            compactLabel = value;
            Invalidate();
        }
    }
    public SoftButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Padding = new Padding(6, 1, 6, 1);
        DoubleBuffered = true;
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        bool primary = Text == Lang.T("配对设备") || Text == Lang.T("确定") || Text == Lang.T("保存并关闭") || Text == Lang.T("添加只读共享");
        bool danger = Text == Lang.T("删除") || Text == Lang.T("关机") || Text == Lang.T("撤销所选信任");
        bool side = TextAlign == ContentAlignment.MiddleLeft;
        var fill = primary && Enabled ? Studio.Blue : side ? Surface.Paper : Color.FromArgb(240,240,243);
        var ink = primary ? Color.White : danger ? Color.Firebrick : Surface.Ink;
        if (!Enabled) ink = Color.FromArgb(128, 138, 154);
        if (Enabled && hover) fill = ControlPaint.Dark(fill, 0.07f);
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Studio.Canvas);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var shape = Studio.Rounded(ClientRectangle, DeviceDpi / 10);
        using var brush = new SolidBrush(fill);
        g.FillPath(brush, shape);
        if (side)
        {
            string glyph = Text switch { var t when t == Lang.T("扫描网段") => "\uE721", var t when t == Lang.T("手动连接") => "\uE710", var t when t == Lang.T("本机共享") => "\uE8B7", _ => "\uE713" };
            using var symbols = new Font("Segoe MDL2 Assets",14);
            Surface.Text(g,glyph,new(10,0,34,Height),Studio.Muted,symbols);
            Surface.Text(g,Text,new(48,0,Width-50,Height),Surface.Ink);
        }
        else TextRenderer.DrawText(g, CompactLabel ?? Text, Font, ClientRectangle, ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4));
    }
}
