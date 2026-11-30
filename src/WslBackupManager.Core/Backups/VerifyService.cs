using System.IO.Compression;
using WslBackupManager.Core.Infrastructure;

namespace WslBackupManager.Core.Backups;

public sealed record VerifyResult(bool Ok, string Summary)
{
    /// <summary>Null when the backup has no recorded checksum to compare against.</summary>
    public bool? ChecksumMatches { get; init; }

    /// <summary>
    /// Nothing was compared or read through (v0.16.4): no checksum is recorded, and the check asked for couldn't look inside. It isn't a
    /// failure (<see cref="Ok"/> stays true: the file is there and not empty), and it isn't recorded as a check that passed.
    /// </summary>
    public bool NotChecked { get; init; }

    public const string NotCheckedSummary = "Not checked: no checksum is recorded for it, so there is nothing to compare it with.";

    public long? EntryCount { get; init; }

    /// <summary>PRETTY_NAME from the archive's os-release, when a deep check found it.</summary>
    public string? OsName { get; init; }
}

/// <summary>
/// Checks a backup: its checksum against its note, and with deep, that every part of it reads (and, encrypted, opens) to the end.
/// </summary>
public sealed class VerifyService(ActivityLog? activity = null, TimeProvider? time = null, IBackupKeySource? keys = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <param name="deep">Also read the whole archive structure (tar formats only). Slower but catches damage in backups without a checksum.</param>
    public async Task<VerifyResult> VerifyAsync(BackupEntry entry, bool deep = false, IProgress<OperationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var reporter = new ProgressReporter(progress, _time);
        var result = await VerifyCoreAsync(entry, deep, reporter, cancellationToken);
        Remember(entry, result.Ok);
        if (result.Ok && entry.IsIncrement)
            result = await CheckChainAsync(entry, result, reporter, cancellationToken);
        else if (result.Ok && entry.NamedLikeAnIncrementWithoutChain)
            result = result with { Ok = false, Summary = $"{result.Summary} But it is named like an increment and its .json note with the chain information is missing or damaged, so it can't be restored." };
        if (File.Exists(entry.FilePath) && !result.NotChecked)
            Record(entry, result.Ok);
        activity?.Append(new ActivityRecord(_time.GetUtcNow(), "verify", entry.DistroName, result.Ok, result.Summary, entry.FilePath));
        return result;
    }

    /// <summary>
    /// An increment is only as good as the backups it follows: they must be there, be the ones it was made to follow, and be whole
    /// themselves (v0.16.3: their checksums are checked too; before, a damaged full backup left its increments "OK").
    /// </summary>
    private async Task<VerifyResult> CheckChainAsync(BackupEntry entry, VerifyResult result, ProgressReporter reporter, CancellationToken ct)
    {
        var resolution = BackupChains.Resolve(entry, new BackupCatalog(Path.GetDirectoryName(entry.FilePath)!).Scan());
        if (!resolution.Ok)
            return result with { Ok = false, Summary = $"{result.Summary} But it can't be restored: {resolution.Problem}" };
        foreach (var earlier in resolution.Members.Take(resolution.Members.Count - 1))
        {
            // One that failed its last check is checked again, all through: it may have been put right since (fetched back from the
            // off-site copy), and an old verdict mustn't fail everything after it for good. The links before it passed just now, so
            // what is recorded for it is about its own contents.
            var failedBefore = earlier.Metadata?.LastVerifyOk == false;
            if (failedBefore || Remembered(earlier) is not { } ok)
            {
                reporter.Stage(OperationStage.Verifying, $"Checking {earlier.FileName}, which it follows");
                var check = await VerifyCoreAsync(earlier, deep: failedBefore, reporter, ct);
                Remember(earlier, ok = check.Ok);
                if (!ok || failedBefore)
                    Record(earlier, ok);
            }
            if (!ok)
                return result with { Ok = false, Summary = $"{result.Summary} But it can't be restored: '{earlier.FileName}', which it follows, is damaged or was changed." };
        }
        return result with { Summary = $"{result.Summary} It follows {Format.Plural(resolution.Members.Count - 1, "earlier backup")} in its chain, all there and checked." };
    }

    // What was checked a moment ago isn't read again for every increment that follows it ("verify --all" over a long chain).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, DateTimeOffset At, bool Ok)> _checked = new(StringComparer.OrdinalIgnoreCase);

    private void Remember(BackupEntry entry, bool ok)
    {
        var file = new FileInfo(entry.FilePath);
        if (file.Exists)
            _checked[entry.FilePath] = (file.Length, file.LastWriteTimeUtc, _time.GetUtcNow(), ok);
    }

    private bool? Remembered(BackupEntry entry)
    {
        var file = new FileInfo(entry.FilePath);
        return file.Exists && _checked.TryGetValue(entry.FilePath, out var seen) && seen.Length == file.Length && seen.Written == file.LastWriteTimeUtc
               && _time.GetUtcNow() - seen.At < TimeSpan.FromMinutes(15)
            ? seen.Ok
            : null;
    }

    private void Record(BackupEntry entry, bool ok)
    {
        try
        {
            BackupCatalog.UpdateMetadata(entry, m => m with { LastVerifiedUtc = _time.GetUtcNow(), LastVerifyOk = ok });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WbmException)
        {
            // Read-only media, or a sidecar this can't safely rewrite: the verdict still stands, it just isn't recorded.
        }
    }

    private async Task<VerifyResult> VerifyCoreAsync(BackupEntry entry, bool deep, ProgressReporter reporter, CancellationToken ct)
    {
        if (!File.Exists(entry.FilePath))
            return new VerifyResult(false, "The backup file is missing.");
        var size = new FileInfo(entry.FilePath).Length;
        if (size == 0)
            return new VerifyResult(false, "The backup file is empty.");

        bool? checksumOk = null;
        if (entry.Metadata?.Sha256 is { Length: > 0 } expected)
        {
            reporter.Stage(OperationStage.Verifying, "Checking checksum");
            var actual = await Hashing.Sha256Async(entry.FilePath,
                n => reporter.Report(new OperationProgress(OperationStage.Verifying, "Checking checksum", n, size)), ct);
            checksumOk = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            if (checksumOk == false)
                return new VerifyResult(false, "Checksum mismatch: the file is damaged or was changed after the backup.") { ChecksumMatches = false };
        }

        var format = entry.Format;
        var encrypted = BackupEncryption.IsEncrypted(entry.FilePath);
        if (!encrypted && entry.IsEncrypted)
            return new VerifyResult(false, $"It should be encrypted (its {(entry.Metadata?.EncryptionKeyId is not null ? "note" : "name")} says so) but doesn't start like an encrypted backup: " +
                                           "it is damaged, or another file was put in its place.") { ChecksumMatches = checksumOk };
        // An encrypted backup of a format whose structure can't be read is still checked through: every part's seal is checked as it is
        // decrypted, which catches any change or damage, and that the key here is the one it needs.
        if (deep && encrypted && format is BackupFormat.TarXz or BackupFormat.Vhd)
        {
            try
            {
                await DecryptAllAsync(entry.FilePath, size, reporter, ct);
                return new VerifyResult(true, $"{(checksumOk == true ? "Checksum OK. " : "")}Decrypted and checked all through: every part is as it was sealed.") { ChecksumMatches = checksumOk };
            }
            catch (BackupKeyMissingException)
            {
                throw;
            }
            catch (WbmException ex)
            {
                return new VerifyResult(false, ex.Message) { ChecksumMatches = checksumOk };
            }
        }
        if (!deep || format is not (BackupFormat.Tar or BackupFormat.TarGz))
        {
            var note = checksumOk == true ? "Checksum OK." : VerifyResult.NotCheckedSummary;
            if (deep && format is BackupFormat.TarXz or BackupFormat.Vhd)
                note += $" A structure check isn't available for {format.Value.DisplayName()} backups.";
            else if (checksumOk is null)
                note += " A deep check reads it all through.";
            return new VerifyResult(checksumOk != false, note) { ChecksumMatches = checksumOk, NotChecked = checksumOk is null };
        }

        try
        {
            var (count, osName) = await ScanTarAsync(entry.FilePath, format.Value, size, reporter, ct, keys);
            if (count == 0)
                return new VerifyResult(false, "The archive contains no files, so it isn't a usable backup.") { ChecksumMatches = checksumOk, EntryCount = 0 };
            var summary = $"{(checksumOk == true ? "Checksum OK. " : "")}Archive readable: {count:N0} {(count == 1 ? "entry" : "entries")}{(osName is null ? "" : $", {osName}")}.";
            return new VerifyResult(true, summary) { ChecksumMatches = checksumOk, EntryCount = count, OsName = osName };
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or EndOfStreamException)
        {
            return new VerifyResult(false, $"The archive is damaged: {ex.Message}") { ChecksumMatches = checksumOk };
        }
        catch (WbmException ex) when (encrypted && ex is not BackupKeyMissingException)
        {
            // A part whose seal doesn't check out: changed or damaged since it was written.
            return new VerifyResult(false, ex.Message) { ChecksumMatches = checksumOk };
        }
    }

    private async Task DecryptAllAsync(string path, long size, ProgressReporter reporter, CancellationToken ct)
    {
        reporter.Stage(OperationStage.Verifying, "Decrypting and checking");
        await using var plain = BackupEncryption.OpenRead(path, keys,
            read => reporter.Report(new OperationProgress(OperationStage.Verifying, "Decrypting and checking", read, size)));
        await plain.CopyToAsync(Stream.Null, 1 << 20, ct);
    }

    internal static async Task<(long Count, string? OsName)> ScanTarAsync(string path, BackupFormat format, long size, ProgressReporter reporter, CancellationToken ct,
        IBackupKeySource? keys = null)
    {
        long fileRead = 0;
        await using var file = BackupEncryption.OpenRead(path, keys, read => fileRead = read);
        await using Stream archive = format == BackupFormat.TarGz ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: true) : file;
        await using var reader = new TarArchiveReader(archive, leaveOpen: true);

        long count = 0;
        string? osName = null;
        while (await reader.NextAsync(ct) is { } tarEntry)
        {
            count++;
            if (osName is null && tarEntry.Kind == TarKind.File && IsOsRelease(tarEntry.Name))
            {
                using var text = new StreamReader(tarEntry.Data, leaveOpen: true);
                osName = ParsePrettyName(await text.ReadToEndAsync(ct));
            }
            reporter.Report(new OperationProgress(OperationStage.Verifying, "Reading archive", fileRead, size));
        }
        // A deep check wants the end-of-archive marker: a tar cut short between two files reads as fine up to there, and with no checksum
        // to compare (a hand-copied backup) nothing else would notice.
        if (!reader.SawEndMarker)
            throw new InvalidDataException("it ends without tar's end-of-archive marker, so it was cut short");
        // The reader stops at the end-of-archive marker; read on to the gzip trailer so its CRC-32 gets checked.
        if (archive is GZipStream)
            await archive.CopyToAsync(Stream.Null, ct);
        // An encrypted one is read to its last part too: that is the one marked as the last, which says it wasn't cut short.
        if (file is DecryptingStream)
            await file.CopyToAsync(Stream.Null, ct);
        return (count, osName);
    }

    private static bool IsOsRelease(string name)
    {
        var normalized = name.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        normalized = normalized.TrimStart('/');
        return normalized is "etc/os-release" or "usr/lib/os-release";
    }

    internal static string? ParsePrettyName(string osRelease)
    {
        foreach (var line in osRelease.Split('\n'))
        {
            if (line.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                return line["PRETTY_NAME=".Length..].Trim().Trim('"', '\'');
        }
        return null;
    }
}
