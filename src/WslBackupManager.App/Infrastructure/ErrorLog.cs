using System.Globalization;
using System.Text;

namespace WslBackupManager.App.Infrastructure;

/// <summary>Appends unexpected exceptions to a text file so there's something to attach to a bug report. Never throws.</summary>
public static class ErrorLog
{
    private static readonly object Gate = new();

    public static string FilePath { get; set; } = Path.Combine(Path.GetTempPath(), "WslBackupManager-gui-errors.log");

    public static void Write(Exception error, string context = "")
    {
        var entry = new StringBuilder()
            .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture))
            .Append(context.Length > 0 ? $" [{context}]" : "")
            .AppendLine()
            .AppendLine(error.ToString())
            .AppendLine()
            .ToString();
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
