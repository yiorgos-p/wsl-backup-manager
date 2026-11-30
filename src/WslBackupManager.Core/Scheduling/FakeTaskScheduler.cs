using System.Text;
using System.Xml;
using System.Xml.Linq;
using WslBackupManager.Core.Wsl;

namespace WslBackupManager.Core.Scheduling;

/// <summary>
/// Stand-in for schtasks.exe, for tests and the CLI's demo mode. Understands the calls
/// <see cref="ScheduleService"/> makes (/Create /XML, /Query /XML ONE, /Delete, /Run, /Change) and
/// answers like the real tool: XML on success, exit code 1 and an error line otherwise.
/// With a <paramref name="storageDirectory"/>, tasks persist across processes as XML files.
/// </summary>
public sealed class FakeTaskScheduler(string? storageDirectory = null) : IProcessRunner
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastRuns = new(StringComparer.OrdinalIgnoreCase);

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Every call, e.g. <c>schtasks /Delete /TN "\WSL Backup Manager\Nightly" /F</c>.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Paths of tasks started with /Run.</summary>
    public List<string> Runs { get; } = [];

    /// <summary>Task path to XML, as stored.</summary>
    public IReadOnlyDictionary<string, string> Tasks
    {
        get
        {
            lock (_gate)
            {
                Load();
                return new Dictionary<string, string>(_tasks, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            Calls.Add(spec.ToString());
            Load();
            var args = spec.Arguments;
            var result = args.Count == 0 ? Error("Invalid syntax.") : args[0].ToUpperInvariant() switch
            {
                "/CREATE" => Create(args),
                "/QUERY" => Query(args),
                "/DELETE" => Delete(args),
                "/RUN" => Run(args),
                "/CHANGE" => Change(args),
                _ => Error($"Invalid argument/option - '{args[0]}'."),
            };
            return Task.FromResult(result);
        }
    }

    private ProcessResult Create(IReadOnlyList<string> args)
    {
        if (Value(args, "/TN") is not { } path || Value(args, "/XML") is not { } file)
            return Error("Invalid syntax. Mandatory option '/TN' or '/XML' is missing.");
        path = Normalize(path);
        if (_tasks.ContainsKey(path) && !Has(args, "/F"))
            return Error($"Cannot create a file when that file already exists. ({path})");
        if (!File.Exists(file))
            return Error("The system cannot find the file specified.");
        XElement task;
        try
        {
            // File.ReadAllText honours the byte-order mark, as Task Scheduler does.
            task = XDocument.Parse(File.ReadAllText(file)).Root!;
        }
        catch (XmlException ex)
        {
            return Error($"The task XML is malformed. {ex.Message}");
        }
        if (task.Name != XName.Get("Task", ScheduleTaskXml.Namespace))
            return Error("The task XML contains an unexpected node.");
        _tasks[path] = task.ToString();
        Save();
        return Success($"SUCCESS: The scheduled task \"{Name(path)}\" has successfully been created.");
    }

    private ProcessResult Query(IReadOnlyList<string> args)
    {
        if (!Has(args, "/XML"))
            return Error("FakeTaskScheduler only answers /Query /XML.");
        var filter = Value(args, "/TN");
        IEnumerable<KeyValuePair<string, string>> matches = _tasks;
        if (filter is not null)
        {
            var normalized = Normalize(filter);
            // Like the real tool: one named task comes back as a bare <Task> document, not inside <Tasks>.
            if (!normalized.EndsWith('\\'))
            {
                return _tasks.TryGetValue(normalized, out var single)
                    ? Success("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" + single + "\n")
                    : Error("The system cannot find the file specified.");
            }
            matches = _tasks.Where(t => t.Key.StartsWith(normalized, StringComparison.OrdinalIgnoreCase) && t.Key.IndexOf('\\', normalized.Length) < 0);
            if (!matches.Any())
                return Error("The system cannot find the file specified.");
        }
        var output = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n<Tasks>\n");
        foreach (var (path, xml) in matches.OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase))
            output.Append("<!-- ").Append(path).Append(" -->\n").Append(xml).Append('\n');
        return Success(output.Append("</Tasks>\n").ToString());
    }

    private ProcessResult Delete(IReadOnlyList<string> args)
    {
        if (Value(args, "/TN") is not { } path)
            return Error("Invalid syntax. Mandatory option '/TN' is missing.");
        if (!_tasks.Remove(Normalize(path)))
            return Error("The system cannot find the file specified.");
        Save();
        return Success($"SUCCESS: The scheduled task \"{Name(path)}\" was successfully deleted.");
    }

    private ProcessResult Run(IReadOnlyList<string> args)
    {
        if (Value(args, "/TN") is not { } path || !_tasks.TryGetValue(Normalize(path), out var xml))
            return Error("The system cannot find the file specified.");
        if (!IsEnabled(XElement.Parse(xml)))
            return Error("The task is disabled. (0x80041326)");
        Runs.Add(Normalize(path));
        _lastRuns[Normalize(path)] = Time.GetLocalNow();
        return Success($"SUCCESS: Attempted to run the scheduled task \"{Name(path)}\".");
    }

    private ProcessResult Change(IReadOnlyList<string> args)
    {
        if (Value(args, "/TN") is not { } path || !_tasks.TryGetValue(Normalize(path), out var xml))
            return Error("The system cannot find the file specified.");
        if (Has(args, "/ENABLE") == Has(args, "/DISABLE"))
            return Error("FakeTaskScheduler only supports /Change with /ENABLE or /DISABLE.");
        var task = XElement.Parse(xml);
        var ns = task.Name.Namespace;
        var settings = task.Element(ns + "Settings") ?? new XElement(ns + "Settings");
        if (settings.Parent is null)
            task.Add(settings);
        settings.SetElementValue(ns + "Enabled", Has(args, "/ENABLE") ? "true" : "false");
        _tasks[Normalize(path)] = task.ToString();
        Save();
        return Success($"SUCCESS: The parameters of scheduled task \"{Name(path)}\" have been changed.");
    }

    /// <summary>What Task Scheduler would report: a task started with /Run counts as having just run successfully.</summary>
    public TaskRunInfo? GetRunInfo(string taskPath)
    {
        lock (_gate)
        {
            Load();
            var path = Normalize(taskPath);
            if (!_tasks.TryGetValue(path, out var xml))
                return null;
            var schedule = ScheduleTaskXml.Parse(path, XElement.Parse(xml)).Schedule;
            var now = Time.GetLocalNow();
            var next = schedule is { Enabled: true } ? new DateTimeOffset(schedule.Trigger.NextAfter(now.DateTime), now.Offset) : (DateTimeOffset?)null;
            return _lastRuns.TryGetValue(path, out var last)
                ? new TaskRunInfo { LastRun = last, LastResult = 0, NextRun = next }
                : new TaskRunInfo { NextRun = next };
        }
    }

    private static bool IsEnabled(XElement task) =>
        task.Element(task.Name.Namespace + "Settings")?.Element(task.Name.Namespace + "Enabled")?.Value is not "false";

    private static string? Value(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static bool Has(IReadOnlyList<string> args, string flag) => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string Normalize(string path) => path.StartsWith('\\') ? path : "\\" + path;

    private static string Name(string path) => path.TrimEnd('\\')[(path.TrimEnd('\\').LastIndexOf('\\') + 1)..];

    private static ProcessResult Success(string output) => new(0, output, "");

    private static ProcessResult Error(string message) => new(1, "", "ERROR: " + message + "\n");

    // ---- persistence (demo mode) ----

    private void Load()
    {
        if (storageDirectory is null || !Directory.Exists(storageDirectory))
            return;
        _tasks.Clear();
        foreach (var file in Directory.EnumerateFiles(storageDirectory, "*.xml"))
            _tasks[Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(file))] = File.ReadAllText(file);
    }

    private void Save()
    {
        if (storageDirectory is null)
            return;
        Directory.CreateDirectory(storageDirectory);
        foreach (var file in Directory.EnumerateFiles(storageDirectory, "*.xml"))
        {
            if (!_tasks.ContainsKey(Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(file))))
                File.Delete(file);
        }
        foreach (var (path, xml) in _tasks)
            File.WriteAllText(Path.Combine(storageDirectory, Uri.EscapeDataString(path) + ".xml"), xml);
    }
}
