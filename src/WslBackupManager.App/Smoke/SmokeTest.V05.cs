using WslBackupManager.App.ViewModels;
using WslBackupManager.App.ViewModels.Dialogs;
using WslBackupManager.Core.Alerts;
using WslBackupManager.Core.Backups;
using WslBackupManager.Core.Scheduling;

namespace WslBackupManager.App.Smoke;

/// <summary>v0.5: backup options and live backups on the Distros page, the Schedules page, and container clean-up.</summary>
internal sealed partial class SmokeTest
{
    private async Task V05Async()
    {
        _log.Step("Distros: backup options");
        // The dialog on its own first: finding space-wasters is asynchronous, which a scripted dialog can't wait for.
        var options = new DistroOptionsDialogViewModel("Debian", new DistroOptions(), BackupMethod.Export,
            ct => ExclusionSuggestions.MeasureAsync(_main.Session.Services.Wsl, "Debian", ct));
        await options.FindSuggestionsCommand.ExecuteAsync(null);
        Check("Find space-wasters lists what's there, biggest first", options.Suggestions.Select(s => s.Pattern).SequenceEqual(["/home/*/.cache", "/var/cache/apt/archives/*.deb", "/tmp/*"])
            && options.Suggestions[0].SizeText == "512 MB", string.Join(", ", options.Suggestions.Select(s => $"{s.Pattern} {s.SizeText}")));
        options.Suggestions[0].Excluded = true;
        Check("ticking one adds it to the leave-out list", options.Exclusions.Trim() == "/home/*/.cache", options.Exclusions);
        options.Exclusions = "/tmp/*";
        Check("and typing keeps the ticks in step", !options.Suggestions[0].Excluded && options.Suggestions[2].Excluded);
        options.Exclusions = "tmp";
        Check("a path that isn't one is refused", !options.CanAccept && options.ValidationMessage?.Contains("starting with '/'", StringComparison.Ordinal) == true, options.ValidationMessage);

        _dialogs.Expect<DistroOptionsDialogViewModel>(d =>
        {
            d.SelectedMethod = d.Methods.First(m => m.Method == BackupMethod.Live);
            d.Exclusions = "/home/*/.cache";
            d.PreCommand = "echo before";
            d.PostCommand = "echo after";
        });
        Distros.BackupOptionsCommand.Execute(Require("Debian"));
        var saved = _main.Session.Settings.OptionsFor("Debian");
        Check("the options are saved for that distro", saved.Method == BackupMethod.Live && saved.Exclude.SequenceEqual(["/home/*/.cache"])
            && saved.PreCommand == "echo before" && saved.PostCommand == "echo after");

        _log.Step("Distros: a live backup of a running distro");
        _fake.SetRunning(DemoData.RunningDistro, true);
        _dialogs.Expect<BackupDialogViewModel>(d =>
        {
            Check("a running distro asks to be stopped, for an export", d.ShowsRunningWarning && !d.CanAccept);
            d.Live = true;
            Check("backing up live doesn't", !d.ShowsRunningWarning && d.CanAccept && d.MethodNote.Contains("keeps running", StringComparison.Ordinal));
        });
        await Distros.BackupCommand.ExecuteAsync(Require(DemoData.RunningDistro));
        Check("the live backup worked and the distro still runs", Operation.LastStatus == OperationStatus.Succeeded
            && Operation.ResultMessage?.Contains("live", StringComparison.Ordinal) == true && Require(DemoData.RunningDistro).IsRunning, Operation.ResultMessage);
        _dialogs.Expect<BackupDialogViewModel>(d => Check("Debian's dialog starts as live, from its options", d.Live));
        await Distros.BackupCommand.ExecuteAsync(Require("Debian"));
        var history = _main.Session.Services.Activity.ReadRecent(30);
        Check("its commands ran, and are in the history", history.Any(r => r.Operation == "pre-command" && r.Target == "Debian")
            && history.Any(r => r.Operation == "post-command" && r.Target == "Debian"));

        _log.Step("Schedules");
        var page = _main.Schedules;
        _main.CurrentPage = page;
        await page.RefreshAsync();
        Check("no schedules to begin with", page.Items.Count == 0 && page.IsEmpty && page.LoadError is null, page.LoadError);

        _dialogs.Expect<ScheduleDialogViewModel>(d =>
        {
            Check("a new one starts nightly at 03:00, all distros, skipping running ones, cleaning up",
                d.IsNew && d.Time == "03:00" && d.Daily && d.AllSources && d.SelectedRunning.Policy == RunningDistroPolicy.Skip && d.PruneAfter && d.Enabled);
            Check("it needs a name", !d.CanAccept);
            d.Name = "nightly";
            d.AddAlertCommand.Execute(null);
            Check("an alert needs a web address", !d.CanAccept && d.ValidationMessage?.Contains("web address", StringComparison.Ordinal) == true, d.ValidationMessage);
            d.Alerts[0].Url = "https://ntfy.sh/wbm-smoke";
        });
        await page.AddCommand.ExecuteAsync(null);
        var item = page.Items.SingleOrDefault();
        Check("it's listed: what, when, next run, its alert", item is { Name: "nightly", What: "all distros", When: "daily at 03:00", Enabled: true }
            && item.NextRun.Length > 0 && item.Details == "1 alert", item is null ? "none" : $"{item.What} | {item.When} | {item.NextRun} | {item.Details}");
        Check("its alert is saved by schedule name", _main.Session.Settings.AlertsFor("nightly") is [{ Kind: AlertKind.Ntfy, Url: "https://ntfy.sh/wbm-smoke" }]);

        // The dialog's test button, again outside a scripted dialog since it's asynchronous.
        var test = new ScheduleDialogViewModel(null, [new AlertTarget { Kind = AlertKind.Webhook, Url = "https://hooks.example/x" }], [], ["Debian"], [], [],
            target => _main.Session.Environment.TestAlertAsync(target), elevated: false);
        await test.TestAlertCommand.ExecuteAsync(test.Alerts[0]);
        Check("Send a test reports that it went (the demo sends nothing)", test.Alerts[0].TestResult?.StartsWith("Sent", StringComparison.Ordinal) == true, test.Alerts[0].TestResult);

        await page.RunNowCommand.ExecuteAsync(item);
        item = page.Items.Single();
        Check("Run now runs it through Task Scheduler, and it's recorded", item.LastRun != "Not yet" && item.Result == "succeeded", $"{item.LastRun} {item.Result}");

        await page.ToggleEnabledCommand.ExecuteAsync(item);
        Check("it can be turned off", page.Items.Single() is { Enabled: false, NextRun: "Off" });

        _dialogs.Expect<ScheduleDialogViewModel>(d =>
        {
            Check("changing it starts from what it is, with its alert", !d.IsNew && d.Name == "nightly" && !d.Enabled && d.Alerts.Count == 1);
            d.SelectedTarget = d.Targets.First(t => t.Target == ScheduleTarget.Containers);
            d.AllSources = true;
            d.Weekly = true;
            d.Days.First(x => x.Day == DayOfWeek.Saturday).IsChecked = true;
            d.Time = "04:15";
            d.Enabled = true;
        });
        await page.EditCommand.ExecuteAsync(page.Items.Single());
        Check("and saving changes it in place", page.Items.Single() is { Name: "nightly", What: "all containers", When: "Sat at 04:15", Enabled: true },
            $"{page.Items.Single().What} | {page.Items.Single().When}");
        var task = await _main.Session.Environment.CreateSchedules().FindAsync("nightly");
        Check("its task runs the app's container backup, with its name", task?.Arguments?.StartsWith("containers backup --all --scheduled --schedule nightly", StringComparison.Ordinal) == true,
            task?.Arguments);

        _dialogs.Expect<MessageDialogViewModel>(d => Check("removing asks first", d.Title == "Remove 'nightly'?"));
        await page.RemoveCommand.ExecuteAsync(page.Items.Single());
        Check("and it's gone, with its alerts", page.Items.Count == 0 && _main.Session.Settings.AlertsFor("nightly").Count == 0);

        _log.Step("Containers: clean-up");
        _main.CurrentPage = _main.Containers;
        await _main.Containers.RefreshAsync();
        Check("Clean up is offered", _main.Containers.CleanUpCommand.CanExecute(null));
        var mark = _dialogs.Shown.Count;
        _dialogs.Expect<ContainerPruneDialogViewModel>(d =>
            Check("it shows what the rules would delete, per container or image, before anything goes", d.Headline.Length > 0 && d.PolicyText.Contains("on its own", StringComparison.Ordinal), d.Headline),
            accept: false);
        await _main.Containers.CleanUpCommand.ExecuteAsync(null);
        Check("and cancelling deletes nothing", _dialogs.Shown.Count == mark + 1);
    }
}
