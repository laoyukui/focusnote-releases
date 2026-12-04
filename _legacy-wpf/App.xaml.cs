using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace FocusNote;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Log(args.Exception);
            MessageBox.Show(args.Exception.ToString(), "焦点笔记 · 出错了",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log(args.ExceptionObject as Exception);
    }

    private static void Log(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "focusnote-crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{ex}\n\n");
        }
        catch
        {
            // 日志失败不能影响主流程
        }
    }
}
