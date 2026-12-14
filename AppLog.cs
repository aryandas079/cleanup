using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CleanApp;

/// <summary>
/// Small local error log at %LOCALAPPDATA%\CleanApp\logs\app.log. Nothing leaves the machine.
/// The file rolls over to app.old.log at 1 MB so it never grows without bound.
/// </summary>
internal static class AppLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly Lock Gate = new();

    public static string Folder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanApp", "logs");

    public static string FilePath => Path.Combine(Folder, "app.log");

    public static void Error(Exception ex, string context) => Write("ERROR", $"{context}: {ex}");

    public static void Info(string message) => Write("INFO", message);

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes)
                    File.Move(file.FullName, Path.Combine(Folder, "app.old.log"), overwrite: true);
                File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never be the reason the app fails.
        }
    }

    /// <summary>Routes every kind of unhandled exception to the log.</summary>
    public static void Install(Microsoft.UI.Xaml.Application app)
    {
        // Exceptions from UI event handlers (including async void handlers). Marking them handled keeps
        // one failed button click from closing the whole app; the error is still recorded.
        app.UnhandledException += (_, e) =>
        {
            Error(e.Exception, "Unhandled UI exception");
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex) Error(ex, e.IsTerminating ? "Fatal exception" : "Unhandled exception");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Error(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };
    }
}
