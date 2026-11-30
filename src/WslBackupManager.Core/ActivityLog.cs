using System.Text;
using System.Text.Json;

namespace WslBackupManager.Core;

public sealed record ActivityRecord(
    DateTimeOffset TimestampUtc,
    string Operation,
    string Target,
    bool Success,
    string Message,
    string? Path = null);

/// <summary>
/// Append-only history of operations (JSON lines), shared by the GUI and the CLI so that
/// scheduled runs show up in the app. Logging never throws: losing a history line is
/// better than failing a backup.
/// </summary>
public sealed class ActivityLog(string filePath)
{
    private static readonly object Gate = new();

    public string FilePath { get; } = filePath;

    public void Append(ActivityRecord record)
    {
        var line = JsonSerializer.Serialize(record, WbmJson.Compact) + "\n";
        lock (Gate)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    stream.Write(Encoding.UTF8.GetBytes(line));
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(50);
                }
                catch (UnauthorizedAccessException)
                {
                    return;
                }
            }
        }
    }

    public IReadOnlyList<ActivityRecord> ReadRecent(int max = 200)
    {
        if (!File.Exists(FilePath))
            return [];

        List<string> lines;
        try
        {
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            lines = ReadLastLines(stream, max);
        }
        catch (IOException)
        {
            return [];
        }

        var records = new List<ActivityRecord>();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            try
            {
                // Valid JSON can still lack fields (`{}`, another version's schema); those would surface as nulls.
                if (JsonSerializer.Deserialize<ActivityRecord>(lines[i], WbmJson.Options) is { Operation: not null, Target: not null, Message: not null } record)
                    records.Add(record);
            }
            catch (JsonException)
            {
                // Skip a torn or hand-edited line rather than losing the whole history.
            }
        }
        // The app and a scheduled CLI run can append a moment out of order; OrderBy is stable, so ties keep file order.
        return records.OrderByDescending(r => r.TimestampUtc).Take(max).ToList();
    }

    /// <summary>
    /// The file's last lines: enough for <paramref name="wanted"/> records and a margin for ones appended out of order, read from the end
    /// (the history only grows; reading all of it for the newest 200 lines got slower every day). All of them for a large <paramref name="wanted"/>.
    /// </summary>
    private static List<string> ReadLastLines(FileStream stream, int wanted)
    {
        var want = wanted >= int.MaxValue / 2 ? int.MaxValue : wanted * 2 + 50;
        var chunk = 64 * 1024;
        while (true)
        {
            var start = Math.Max(0, stream.Length - chunk);
            stream.Position = start;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: start == 0, leaveOpen: true);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            // A chunk that doesn't start the file begins part way into a line: that piece isn't a line.
            if (start > 0 && lines.Count > 0)
                lines.RemoveAt(0);
            if (start == 0 || lines.Count >= want)
                return lines.Count > want ? lines[^want..] : lines;
            chunk *= 4;
        }
    }
}
