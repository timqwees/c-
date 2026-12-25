using Android.Util;
using System.Text;

namespace StudentVpn.Services;

public static class QtvLog
{
    static readonly object Sync = new();
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "qtv.log");

    public static void Info(string message) => Write("INFO", message, LogPriority.Info);

    public static void Error(string message, Exception? exception = null) =>
        Write("ERROR", exception is null ? message : $"{message}\n{exception}", LogPriority.Error);

    public static string Read()
    {
        lock (Sync)
            return File.Exists(FilePath) ? File.ReadAllText(FilePath) : "Журнал пока пуст.";
    }

    public static void Clear()
    {
        lock (Sync)
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
    }

    static void Write(string level, string message, LogPriority priority)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level}: {message}\n";
        lock (Sync)
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.AppendAllText(FilePath, line, Encoding.UTF8);
        }
        Log.WriteLine(priority, "QTV", message);
    }
}
