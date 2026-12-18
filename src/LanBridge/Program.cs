using System.Security.Principal;

namespace LanBridge;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--self-test", var report])
            return SelfTest.Run(report).GetAwaiter().GetResult();
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        bool silent = args.Contains("--silent", StringComparer.OrdinalIgnoreCase);
        using var user = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(true, @"Local\LanBridge-" + user.User?.Value, out bool owns);
        if (!owns)
        {
            if (!silent) MessageBox.Show(Lang.T("邻机已在运行。请从 Windows 系统托盘打开。"), Lang.T("邻机"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        try
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanBridge");
            var state = new State(root);
            Lang.Select(state.Current.Language);
            Application.ThreadException += (_, args) =>
            {
                state.Log($"界面错误：{args.Exception.GetType().Name} {args.Exception.Message}");
                MessageBox.Show(Wire.PublicMessage(args.Exception), Lang.T("邻机"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            if (args.Contains("--agent", StringComparer.OrdinalIgnoreCase) && !state.Current.Agent)
                state.Update(s => s with { Agent = true });
            if (args.Contains("--host", StringComparer.OrdinalIgnoreCase) && state.Current.Agent)
                state.Update(s => s with { Agent = false, AllowControl = false });
            using var identity = new Identity(root);
            var lan = new LanService(state, identity);
            using var form = new MainForm(state, identity, lan, root, silent);
            Application.Run(form);
            return 0;
        }
        catch (Exception e)
        {
            MessageBox.Show(Lang.T("启动失败。\r\n{0}\r\n\r\n请检查 %APPDATA%\\LanBridge 下的配置和数据权限。", Wire.PublicMessage(e)),
                Lang.T("邻机"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
