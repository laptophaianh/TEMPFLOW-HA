using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace TempflowHud;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            WriteStartupError(e.Exception);
            MessageBox.Show(
                "TEMPFLOW-HA gặp lỗi khi khởi động hoặc đang chạy. Nhật ký lỗi đã được lưu tại:\\n" + LogPath + "\\n\\n" + e.Exception.Message,
                "TEMPFLOW-HA – lỗi ứng dụng", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) WriteStartupError(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteStartupError(e.Exception);
            e.SetObserved();
        };
    }

    private static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TempflowHUD", "startup-error.log");

    private static void WriteStartupError(Exception exception)
    {
        try
        {
            var folder = Path.GetDirectoryName(LogPath)!;
            Directory.CreateDirectory(folder);
            File.AppendAllText(LogPath,
                "\\n================ " + DateTime.Now.ToString("O") + " ================\\n" +
                exception + "\\n");
        }
        catch { }
    }
}
