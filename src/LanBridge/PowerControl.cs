using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace LanBridge;

internal sealed class PowerControl : IDisposable
{
    private readonly Form owner;
    private readonly State state;
    private readonly Func<bool> busy;
    private readonly Timer timer = new() { Interval = 200 };
    private string? pending;
    private long deadline;
    private Form? popup;
    private Label? message;
    public bool Pending => pending is not null;

    public PowerControl(Form owner, State state, Func<bool> busy)
    {
        this.owner = owner;
        this.state = state;
        this.busy = busy;
        timer.Tick += Tick;
    }
    public Task<string> Remote(string action, CancellationToken token)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            owner.BeginInvoke(() =>
            {
                if (token.IsCancellationRequested) { result.TrySetCanceled(token); return; }
                try
                {
                    if (!state.Current.Agent || !state.Current.AllowControl)
                        throw new RemoteException("副机未开启允许远程控制。");
                    result.TrySetResult(Handle(action));
                }
                catch (Exception e) { result.TrySetException(new RemoteException(Wire.PublicMessage(e))); }
            });
        }
        catch (InvalidOperationException) { return Task.FromException<string>(new RemoteException("副机界面正在退出。")); }
        return result.Task.WaitAsync(token);
    }
    private string Handle(string action)
    {
        if (action == "cancel")
        {
            if (pending is null) return "当前没有倒计时。";
            Cancel();
            return "已取消倒计时。";
        }
        if (action == "lock")
        {
            WindowsInfo.Lock();
            return "已请求锁定副机。";
        }
        if (pending is not null) throw new RemoteException("副机已有一个电源操作正在倒计时。");
        if (busy()) throw new RemoteException("副机有文件传输，请在传输结束后再试。");
        if (action == "sleep")
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(900).ConfigureAwait(false); // Give the reply time to reach the controller.
                if (state.Current.Agent && state.Current.AllowControl && !busy()) Sleep("远程");
            });
            return "副机已接受睡眠请求。";
        }
        pending = action;
        deadline = Environment.TickCount64 + 10_000;
        ShowPopup();
        timer.Start();
        return "副机已开始 10 秒倒计时，可在任一端取消。";
    }
    private void ShowPopup()
    {
        popup = new Form
        {
            Text = Lang.T("副机电源操作"), FormBorderStyle = FormBorderStyle.FixedToolWindow,
            ShowInTaskbar = false, TopMost = true, StartPosition = FormStartPosition.Manual,
            Font = owner.Font, AutoScaleMode = AutoScaleMode.Font, ClientSize = new Size(330, 120)
        };
        message = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = Lang.T("10 秒后执行电源操作") };
        var cancel = new Button { Dock = DockStyle.Bottom, Height = 40, Text = Lang.T("取消操作") };
        cancel.Click += (_, _) => Cancel();
        popup.Controls.Add(message);
        popup.Controls.Add(cancel);
        popup.FormClosed += (_, _) => Cancel();
        var area = Screen.PrimaryScreen?.WorkingArea ?? Screen.GetWorkingArea(owner);
        popup.Location = new Point(area.Right - popup.Width - 15, area.Bottom - popup.Height - 15);
        popup.Show();
    }
    private void Tick(object? sender, EventArgs e)
    {
        if (pending is null) return;
        if (!state.Current.Agent || !state.Current.AllowControl || busy()) { Cancel(); return; }
        int seconds = (int)Math.Ceiling((deadline - Environment.TickCount64) / 1000d);
        if (seconds > 0)
        {
            if (message is not null) message.Text = Lang.T("副机将在 {0} 秒后{1}", seconds, (pending == "restart" ? Lang.T("重启") : Lang.T("关机")));
            return;
        }
        string action = pending;
        Cancel();
        _ = Task.Run(async () =>
        {
            try
            {
                string executable = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
                using var process = Process.Start(new ProcessStartInfo(executable)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    Arguments = action == "restart" ? "/r /t 0" : "/s /t 0"
                });
                if (process is null) throw new IOException(Lang.T("系统未启动电源命令。"));
                await process.WaitForExitAsync().ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    state.Log($"电源操作失败（Windows {process.ExitCode}）。");
                    PostNotice(Lang.T("Windows 拒绝电源操作，错误码 {0}。", process.ExitCode));
                }
            }
            catch (Exception e)
            {
                state.Log($"电源操作失败：{e.Message}");
                PostNotice(Lang.T("电源操作失败，请检查本机 Windows 电源权限和日志。"));
            }
        });
    }

    private void PostNotice(string text)
    {
        try { owner.BeginInvoke(() => MessageBox.Show(text, Lang.T("副机电源操作"), MessageBoxButtons.OK, MessageBoxIcon.Warning)); }
        catch (InvalidOperationException) { }
    }
    public void Cancel()
    {
        pending = null;
        timer.Stop();
        var window = popup;
        popup = null;
        message = null;
        window?.Close();
    }
    public void Sleep(string reason)
    {
        try
        {
            if (!Application.SetSuspendState(PowerState.Suspend, false, false))
            {
                state.Log($"{reason}睡眠：Windows 拒绝睡眠。");
                if (reason == "远程") PostNotice(Lang.T("Windows 拒绝睡眠，请检查电源权限和系统支持的睡眠状态。"));
            }
        }
        catch (Exception e) { state.Log($"{reason}睡眠失败：{e.Message}"); }
    }
    public static TimeSpan UserIdle()
    {
        var data = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref data)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - data.Tick)) : TimeSpan.Zero;
    }
    public static void AutoStart(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
        {
            string executable = Environment.ProcessPath ?? throw new IOException(Lang.T("找不到应用程序路径。"));
            key.SetValue("LanBridge", $"\"{executable}\" --silent");
        }
        else key.DeleteValue("LanBridge", throwOnMissingValue: false);
    }
    public void Dispose() { Cancel(); timer.Dispose(); }
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Tick; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
}
