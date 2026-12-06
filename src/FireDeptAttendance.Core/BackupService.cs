using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace FireDeptAttendance.Core;

public enum BackupType { Automatic, Monthly, Manual, PreUpdate, PreImport, PreRestore, PreDelete, Legacy }

public enum BackupInterval { Daily, Every3Days, Weekly }

public enum BackupStatus { Verified, NotVerified, Failed, Legacy }

/// <summary>One backup file shown in the history list.</summary>
public sealed record BackupEntry(
    string Path, BackupType Type, DateTime CreatedUtc, long Size, BackupStatus Status, string? AppVersion, string? Note)
{
    public string FileName => System.IO.Path.GetFileName(Path);
    public bool IsLegacy => Type == BackupType.Legacy;
    public DateTime CreatedLocal => CreatedUtc.ToLocalTime();
    public string CreatedText => CreatedLocal.ToString("g", CultureInfo.CurrentCulture);
    public string TypeText => BackupService.TypeText(Type);
    public string SizeText => BackupService.FormatSize(Size);
    public string StatusText => Status switch
    {
        BackupStatus.Verified => "Verified",
        BackupStatus.Failed => "Failed",
        BackupStatus.Legacy => string.IsNullOrEmpty(Note) ? "Legacy" : $"Legacy ({Note})",
        _ => "Not verified",
    };
}

/// <summary>Outcome of a backup / verify / restore. Operations never throw; they return one of these.</summary>
public sealed class BackupResult
{
    public bool Success { get; init; }
    /// <summary>Nothing was written because nothing changed (or a recent protective backup already covers it).</summary>
    public bool Skipped { get; init; }
    public string? Path { get; init; }
    public string? Error { get; init; }
    public string Message { get; init; } = "";
    /// <summary>The configured destination was unavailable and the default folder was used instead.</summary>
    public bool UsedFallback { get; init; }
    public string? FallbackReason { get; init; }
    /// <summary>Restore only: the Pre-Restore recovery point could not be created (restore aborted).</summary>
    public bool RecoveryPointFailed { get; init; }
    /// <summary>Restore only: where the data from before the restore was saved.</summary>
    public string? RecoveryPointPath { get; init; }
    /// <summary>Restore only: a failure happened during the file swap and the original files were put back.</summary>
    public bool RolledBack { get; init; }

    public static BackupResult Fail(string error, string? path = null) => new() { Error = error, Path = path, Message = error };
}

/// <summary>Persistent bookkeeping, stored as <c>backup_state.json</c> in the data folder (never in the database).</summary>
public sealed class BackupState
{
    public const string FileName = "backup_state.json";

    public DateTime? LastSuccessUtc { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    /// <summary>Last time the automatic schedule was satisfied (backup made, or skipped because nothing changed).</summary>
    public DateTime? LastAutoUtc { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastErrorUtc { get; set; }
    public string? LastFingerprint { get; set; }
    public string? LastBackupPath { get; set; }
    public DateTime? LastProtectiveUtc { get; set; }
    public bool UsedFallback { get; set; }
    public string? FallbackReason { get; set; }
    /// <summary>Verification results keyed by full path; valid while size + last-write time match.</summary>
    public Dictionary<string, VerifyRecord> Verified { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public sealed class VerifyRecord
    {
        public long Size { get; set; }
        public long WriteTicks { get; set; }
        public bool Ok { get; set; }
        public string? Error { get; set; }
        public DateTime CheckedUtc { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static BackupState Load(string dataDir)
    {
        try
        {
            var p = System.IO.Path.Combine(dataDir, FileName);
            if (File.Exists(p))
            {
                var s = JsonSerializer.Deserialize<BackupState>(File.ReadAllText(p), Json);
                if (s != null)
                {
                    s.Verified = new Dictionary<string, VerifyRecord>(s.Verified ?? new(), StringComparer.OrdinalIgnoreCase);
                    return s;
                }
            }
        }
        catch (Exception) { /* corrupt state = start fresh; it is only bookkeeping */ }
        return new BackupState();
    }

    public void Save(string dataDir)
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            var p = System.IO.Path.Combine(dataDir, FileName);
            var tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, p, overwrite: true);
        }
        catch (Exception) { /* bookkeeping only */ }
    }
}

/// <summary>
/// Full backups of the data folder: one .zip per backup with a consistent database snapshot (SQLite online
/// backup API), settings.json, signature images and a manifest.json with SHA-256 hashes. A backup only counts
/// as successful after the written zip was re-opened, every hash matched and the extracted database passed
/// <c>PRAGMA integrity_check</c>. Also lists/verifies/restores the old database-only <c>.db</c> backups.
/// All public operations return a <see cref="BackupResult"/> instead of throwing.
/// </summary>
public sealed class BackupService
{
    public const int ManifestFormat = 1;
    public const string ManifestName = "manifest.json";
    public const string FilePrefix = "FireDeptBackup_";

    private static readonly Regex OwnFile = new(
        @"^FireDeptBackup_(\d{8})_(\d{6})_(Automatic|Monthly|Manual|PreUpdate|PreImport|PreRestore|PreDelete)(?:_\d+)?\.zip$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SignatureName = new(@"^signature\.[A-Za-z0-9]{1,10}$", RegexOptions.CultureInvariant);
    private static readonly Regex PartialFile = new(@"^\.tmp_[0-9a-f]{32}\.zip\.partial$", RegexOptions.IgnoreCase);

    /// <summary>Only one backup / verify / restore at a time in this process.</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public string DataDir { get; }
    /// <summary>User-chosen destination ("" = default).</summary>
    public string ConfiguredDestination { get; }
    public string AppVersion { get; }
    public int RetentionDays { get; set; } = 30;
    public int MonthlyMonths { get; set; } = 12;
    /// <summary>Pre-Delete backups are skipped when one was made this recently and the data is unchanged.</summary>
    public TimeSpan ProtectiveThrottle { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>Clock (injectable for tests).</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    /// <summary>Test hook: called after each file is moved into place during a restore (throw to simulate a failure).</summary>
    public Action<string>? RestoreSwapHook { get; set; }

    public BackupService(string dataDir, string? configuredDestination, string appVersion)
    {
        DataDir = dataDir;
        ConfiguredDestination = (configuredDestination ?? "").Trim();
        AppVersion = string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion;
    }

    /// <summary>Convenience: build from the app settings.</summary>
    public static BackupService FromSettings(string dataDir, AppSettings s, string appVersion) =>
        new(dataDir, s.BackupDestination, appVersion)
        {
            RetentionDays = Math.Max(1, s.BackupRetentionDays),
            MonthlyMonths = Math.Max(1, s.BackupMonthlyMonths),
        };

    public string DefaultDestination => Path.Combine(DataDir, AppPaths.BackupsFolderName);

    public BackupState LoadState() => BackupState.Load(DataDir);

    // ------------------------------------------------------------------ helpers

    public static string TypeText(BackupType t) => t switch
    {
        BackupType.PreUpdate => "Pre-Update",
        BackupType.PreImport => "Pre-Import",
        BackupType.PreRestore => "Pre-Restore",
        BackupType.PreDelete => "Pre-Delete",
        BackupType.Legacy => "Legacy (database only)",
        _ => t.ToString(),
    };

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.##} MB",
    };

    public static bool IsProtective(BackupType t) =>
        t is BackupType.PreUpdate or BackupType.PreImport or BackupType.PreRestore or BackupType.PreDelete;

    public static TimeSpan IntervalLength(BackupInterval i) => i switch
    {
        BackupInterval.Every3Days => TimeSpan.FromDays(3),
        BackupInterval.Weekly => TimeSpan.FromDays(7),
        _ => TimeSpan.FromDays(1),
    };

    public static BackupInterval ParseInterval(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "every3days" or "3days" or "every_3_days" => BackupInterval.Every3Days,
        "weekly" => BackupInterval.Weekly,
        _ => BackupInterval.Daily,
    };

    public static string IntervalKey(BackupInterval i) => i switch
    {
        BackupInterval.Every3Days => "every3days",
        BackupInterval.Weekly => "weekly",
        _ => "daily",
    };

    /// <summary>True when an automatic backup is due (never run, or at least one interval has passed).</summary>
    public static bool IsDue(BackupInterval interval, DateTime? lastUtc, DateTime nowUtc) =>
        lastUtc is null || nowUtc - lastUtc.Value >= IntervalLength(interval);

    /// <summary>True when the schedule has fallen behind by more than a day beyond the interval.</summary>
    public static bool IsOverdue(BackupInterval interval, DateTime? lastUtc, DateTime nowUtc) =>
        lastUtc is not null && nowUtc - lastUtc.Value >= IntervalLength(interval) + TimeSpan.FromDays(1);

    /// <summary>Parse type + local timestamp from one of our file names (null if it isn't ours).</summary>
    public static (BackupType Type, DateTime Local)? ParseFileName(string fileName)
    {
        var m = OwnFile.Match(fileName);
        if (!m.Success) return null;
        if (!DateTime.TryParseExact(m.Groups[1].Value + m.Groups[2].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var local)) return null;
        if (!Enum.TryParse<BackupType>(m.Groups[3].Value, true, out var t)) return null;
        return (t, local);
    }

    private static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private string MakeTempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), $".fd_backup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(d);
        return d;
    }

    private static void TryDeleteDir(string? d)
    {
        if (d is null) return;
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch (Exception) { /* best effort */ }
    }

    private static void TryDelete(string? f)
    {
        try { if (f != null && File.Exists(f)) File.Delete(f); } catch (Exception) { /* best effort */ }
    }

    /// <summary>signature.* files in the data folder, plus an external signature referenced by an absolute path.</summary>
    private List<(string Source, string EntryName)> SignatureFiles()
    {
        var list = new List<(string, string)>();
        if (Directory.Exists(DataDir))
            foreach (var f in Directory.GetFiles(DataDir, "signature.*"))
                if (SignatureName.IsMatch(Path.GetFileName(f))) list.Add((f, Path.GetFileName(f)));
        // Older settings files may point at an image outside the data folder: store it as signature.<ext>.
        try
        {
            var s = AppSettings.Load(DataDir);
            if (Path.IsPathRooted(s.Signature) && File.Exists(s.Signature) &&
                !AppPaths.SamePath(Path.GetDirectoryName(s.Signature)!, DataDir))
            {
                var ext = Path.GetExtension(s.Signature).ToLowerInvariant();
                var name = "signature" + (ext.Length is > 1 and <= 11 ? ext : ".png");
                if (SignatureName.IsMatch(name) && list.All(x => !string.Equals(x.Item2, name, StringComparison.OrdinalIgnoreCase)))
                    list.Add((s.Signature, name));
            }
        }
        catch (Exception) { /* ignore */ }
        return list;
    }

    /// <summary>
    /// Content fingerprint: every table's rows (logical, so it does not depend on page layout), settings.json
    /// without its "backup" section, and the signature files.
    /// </summary>
    private string Fingerprint(string snapshotDb, string? settingsPath, List<(string Source, string EntryName)> sigs)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string s) => sha.AppendData(Encoding.UTF8.GetBytes(s + "\u001f"));
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = snapshotDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            conn.Open();
            var tables = new List<string>();
            using (var c = conn.CreateCommand())
            {
                c.CommandText = "SELECT name, sql FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
                using var r = c.ExecuteReader();
                while (r.Read()) { tables.Add(r.GetString(0)); Add(r.GetString(0)); Add(r.IsDBNull(1) ? "" : r.GetString(1)); }
            }
            foreach (var t in tables)
            {
                using var c = conn.CreateCommand();
                c.CommandText = $"SELECT * FROM \"{t.Replace("\"", "\"\"")}\" ORDER BY rowid";
                SqliteDataReader r;
                try { r = c.ExecuteReader(); }
                catch (SqliteException) { c.CommandText = $"SELECT * FROM \"{t.Replace("\"", "\"\"")}\""; r = c.ExecuteReader(); }
                using (r)
                    while (r.Read())
                    {
                        for (var i = 0; i < r.FieldCount; i++)
                        {
                            var v = r.GetValue(i);
                            Add(v switch
                            {
                                DBNull => "\u0000",
                                byte[] b => Convert.ToBase64String(b),
                                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                                _ => v.ToString() ?? "",
                            });
                        }
                        Add("\u001e");
                    }
            }
        }
        if (settingsPath != null && File.Exists(settingsPath))
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
                node?.Remove("backup");
                Add("settings:" + (node?.ToJsonString() ?? File.ReadAllText(settingsPath)));
            }
            catch (Exception) { Add("settings-raw:" + File.ReadAllText(settingsPath)); }
        }
        foreach (var (src, name) in sigs.OrderBy(x => x.EntryName, StringComparer.OrdinalIgnoreCase))
            Add(name + ":" + Sha256File(src));
        SqliteConnection.ClearAllPools();
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Configured destination if usable (writable, enough space), else the default folder.</summary>
    public (string? Dir, bool Fallback, string? Reason) ResolveDestination(long neededBytes = 0)
    {
        string? reason = null;
        if (ConfiguredDestination.Length > 0 && !AppPaths.SamePath(ConfiguredDestination, DefaultDestination))
        {
            reason = AppPaths.ValidateFolder(ConfiguredDestination);
            if (reason == null && !HasSpace(ConfiguredDestination, neededBytes))
                reason = "There is not enough free space on that drive.";
            if (reason == null) return (ConfiguredDestination, false, null);
            reason = $"The backup folder \"{ConfiguredDestination}\" is not available: {reason}";
        }
        var defErr = AppPaths.ValidateFolder(DefaultDestination);
        if (defErr == null && !HasSpace(DefaultDestination, neededBytes)) defErr = "There is not enough free space on the drive.";
        if (defErr != null)
            return (null, reason != null, (reason != null ? reason + " " : "") + $"The default backup folder can't be used either: {defErr}");
        return (DefaultDestination, reason != null, reason);
    }

    private static bool HasSpace(string dir, long needed)
    {
        if (needed <= 0) return true;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(dir));
            if (string.IsNullOrEmpty(root)) return true;
            return new DriveInfo(root).AvailableFreeSpace > needed + 1024 * 1024;
        }
        catch (Exception) { return true; } // unknown → let the write itself decide
    }

    // ------------------------------------------------------------------ create

    /// <summary>
    /// Create a backup. Automatic backups are skipped when nothing changed since the last backup in the same
    /// folder; Pre-Delete backups are skipped when one was made within <see cref="ProtectiveThrottle"/> and the
    /// data is unchanged. The first Automatic backup of each month is stored as a Monthly recovery point.
    /// Never throws. <paramref name="waitForOthers"/>=false returns "skipped" if another backup is running.
    /// </summary>
    public BackupResult Create(BackupType type, bool waitForOthers = true)
    {
        if (type == BackupType.Legacy) return BackupResult.Fail("Legacy backups can't be created.");
        if (!Gate.Wait(waitForOthers ? TimeSpan.FromMinutes(10) : TimeSpan.Zero))
            return new BackupResult { Skipped = true, Message = "Another backup is already running." };
        try { return CreateLocked(type); }
        catch (Exception ex) { return RecordFailure(BackupResult.Fail("The backup failed: " + ex.Message)); }
        finally { Gate.Release(); }
    }

    private BackupResult RecordFailure(BackupResult r)
    {
        var st = LoadState();
        st.LastAttemptUtc = UtcNow();
        st.LastError = r.Error;
        st.LastErrorUtc = UtcNow();
        st.Save(DataDir);
        return r;
    }

    private BackupResult CreateLocked(BackupType type)
    {
        var now = UtcNow();
        var liveDb = Path.Combine(DataDir, AppPaths.DbFileName);
        if (!File.Exists(liveDb)) return RecordFailure(BackupResult.Fail("There is no database to back up yet."));
        var settings = Path.Combine(DataDir, AppSettings.FileName);
        var sigs = SignatureFiles();
        var state = LoadState();

        string? work = null;
        try
        {
            work = MakeTempDir();
            var snap = Path.Combine(work, AppPaths.DbFileName);
            DataImport.SnapshotLive(liveDb, snap);
            var fp = Fingerprint(snap, settings, sigs);

            long needed = new FileInfo(snap).Length + sigs.Sum(s => new FileInfo(s.Source).Length) +
                          (File.Exists(settings) ? new FileInfo(settings).Length : 0);
            var (dest, fallback, reason) = ResolveDestination(needed);
            if (dest == null)
                return RecordFailure(new BackupResult { Error = reason, Message = reason ?? "", UsedFallback = fallback, FallbackReason = reason });

            var lastExistsHere = state.LastBackupPath != null && File.Exists(state.LastBackupPath) &&
                                 AppPaths.SamePath(Path.GetDirectoryName(state.LastBackupPath)!, dest);
            if (type == BackupType.Automatic && lastExistsHere && state.LastFingerprint == fp)
            {
                state.LastAutoUtc = now;
                state.LastAttemptUtc = now;
                state.LastError = null;
                state.UsedFallback = fallback; state.FallbackReason = reason;
                state.Save(DataDir);
                return new BackupResult
                {
                    Success = true, Skipped = true, Path = state.LastBackupPath, UsedFallback = fallback, FallbackReason = reason,
                    Message = "No changes since the last backup — nothing to do.",
                };
            }
            if (type == BackupType.PreDelete && lastExistsHere && state.LastFingerprint == fp &&
                state.LastProtectiveUtc is { } lp && now - lp < ProtectiveThrottle)
            {
                return new BackupResult
                {
                    Success = true, Skipped = true, Path = state.LastBackupPath, UsedFallback = fallback, FallbackReason = reason,
                    Message = "A protective backup of this exact data was made moments ago.",
                };
            }

            var effective = type;
            if (type == BackupType.Automatic && !List(dest, includeLegacy: false).Any(e =>
                    e.Type == BackupType.Monthly && e.CreatedLocal.Year == now.ToLocalTime().Year &&
                    e.CreatedLocal.Month == now.ToLocalTime().Month))
                effective = BackupType.Monthly;

            BackupResult r;
            try { r = WriteZip(dest, effective, now, snap, settings, sigs, fp); }
            catch (Exception ex) when (fallback == false && ConfiguredDestination.Length > 0 &&
                                       !AppPaths.SamePath(dest, DefaultDestination) &&
                                       ex is IOException or UnauthorizedAccessException)
            {
                // e.g. the USB drive filled up or was unplugged mid-write: fall back to the default folder.
                reason = $"Writing to \"{dest}\" failed: {ex.Message}";
                fallback = true;
                dest = DefaultDestination;
                Directory.CreateDirectory(dest);
                r = WriteZip(dest, effective, now, snap, settings, sigs, fp);
            }
            if (!r.Success) return RecordFailure(r);

            state = LoadState();
            state.LastSuccessUtc = now;
            state.LastAttemptUtc = now;
            state.LastError = null;
            state.LastFingerprint = fp;
            state.LastBackupPath = r.Path;
            state.UsedFallback = fallback; state.FallbackReason = reason;
            if (IsProtective(type)) state.LastProtectiveUtc = now;
            if (type == BackupType.Automatic) state.LastAutoUtc = now;
            var fi = new FileInfo(r.Path!);
            state.Verified[fi.FullName] = new BackupState.VerifyRecord
                { Size = fi.Length, WriteTicks = fi.LastWriteTimeUtc.Ticks, Ok = true, CheckedUtc = now };
            state.Save(DataDir);

            var msg = $"{TypeText(effective)} backup saved and verified: {r.Path}";
            if (type == BackupType.Automatic) ApplyRetention(dest);
            return new BackupResult { Success = true, Path = r.Path, UsedFallback = fallback, FallbackReason = reason, Message = msg };
        }
        finally { TryDeleteDir(work); }
    }

    private BackupResult WriteZip(string dest, BackupType type, DateTime nowUtc, string snap, string settings,
        List<(string Source, string EntryName)> sigs, string fingerprint)
    {
        var files = new List<(string Source, string Entry)> { (snap, AppPaths.DbFileName) };
        if (File.Exists(settings)) files.Add((settings, AppSettings.FileName));
        files.AddRange(sigs.Select(s => (s.Source, s.EntryName)));

        var entries = new JsonArray();
        var partial = Path.Combine(dest, $".tmp_{Guid.NewGuid():N}.zip.partial");
        try
        {
            using (var fs = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var (src, name) in files)
                {
                    // Read once into memory so the hash and the stored bytes are guaranteed identical.
                    byte[] bytes;
                    using (var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var ms = new MemoryStream()) { s.CopyTo(ms); bytes = ms.ToArray(); }
                    var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using (var es = e.Open()) es.Write(bytes);
                    entries.Add(new JsonObject
                    {
                        ["name"] = name, ["size"] = bytes.LongLength,
                        ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                    });
                }
                var manifest = new JsonObject
                {
                    ["format"] = ManifestFormat,
                    ["app"] = "FireDeptAttendance",
                    ["app_version"] = AppVersion,
                    ["created_utc"] = nowUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["type"] = type.ToString(),
                    ["data_fingerprint"] = fingerprint,
                    ["entries"] = entries,
                };
                var me = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                using var mw = new StreamWriter(me.Open(), new UTF8Encoding(false));
                mw.Write(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }

            var v = VerifyZip(partial);
            if (v != null) { TryDelete(partial); return BackupResult.Fail("The backup was written but failed verification: " + v); }

            var local = nowUtc.ToLocalTime();
            var baseName = $"{FilePrefix}{local:yyyyMMdd_HHmmss}_{type}";
            var final = Path.Combine(dest, baseName + ".zip");
            for (var i = 2; File.Exists(final); i++) final = Path.Combine(dest, $"{baseName}_{i}.zip");
            File.Move(partial, final); // same folder → atomic rename; never overwrites
            return new BackupResult { Success = true, Path = final };
        }
        catch (Exception)
        {
            TryDelete(partial);
            throw;
        }
    }

    // ------------------------------------------------------------------ verify

    /// <summary>Read the manifest of one of our zips (null if missing/unreadable).</summary>
    public static JsonObject? ReadManifest(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var m = zip.GetEntry(ManifestName);
            if (m == null) return null;
            using var sr = new StreamReader(m.Open());
            return JsonNode.Parse(sr.ReadToEnd()) as JsonObject;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Full verification of a backup zip. Returns null when OK, otherwise the reason.</summary>
    public static string? VerifyZip(string zipPath)
    {
        string? work = null;
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var me = zip.GetEntry(ManifestName);
            if (me == null) return "manifest.json is missing.";
            JsonObject? manifest;
            using (var sr = new StreamReader(me.Open())) manifest = JsonNode.Parse(sr.ReadToEnd()) as JsonObject;
            if (manifest == null) return "manifest.json is unreadable.";
            var format = manifest["format"]?.GetValue<int>() ?? 0;
            if (format < 1 || format > ManifestFormat) return $"Unsupported backup format ({format}).";
            if (manifest["entries"] is not JsonArray list || list.Count == 0) return "The manifest lists no files.";

            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in list)
            {
                var name = n?["name"]?.GetValue<string>() ?? "";
                var size = n?["size"]?.GetValue<long>() ?? -1;
                var hash = n?["sha256"]?.GetValue<string>() ?? "";
                if (!IsAllowedEntry(name)) return $"Unexpected file name in manifest: {name}";
                listed.Add(name);
                var e = zip.GetEntry(name);
                if (e == null) return $"{name} is missing from the backup.";
                if (e.Length != size) return $"{name} has the wrong size.";
                using var s = e.Open();
                var actual = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
                if (!string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase)) return $"{name} does not match its checksum.";
            }
            if (!listed.Contains(AppPaths.DbFileName)) return "The backup does not contain the database.";
            foreach (var e in zip.Entries)
                if (e.FullName != ManifestName && !listed.Contains(e.FullName)) return $"Unexpected file in backup: {e.FullName}";

            var se = zip.GetEntry(AppSettings.FileName);
            if (se != null)
            {
                using var sr = new StreamReader(se.Open());
                if (JsonNode.Parse(sr.ReadToEnd()) is not JsonObject) return "settings.json in the backup is not valid.";
            }

            work = Path.Combine(Path.GetTempPath(), $".fd_verify_{Guid.NewGuid():N}");
            Directory.CreateDirectory(work);
            var db = Path.Combine(work, AppPaths.DbFileName);
            zip.GetEntry(AppPaths.DbFileName)!.ExtractToFile(db);
            return DataImport.CheckIntegrity(db, DataImport.RequiredTables);
        }
        catch (InvalidDataException ex) { return "The zip file is damaged: " + ex.Message; }
        catch (Exception ex) { return "The backup could not be read: " + ex.Message; }
        finally { TryDeleteDir(work); }
    }

    private static bool IsAllowedEntry(string name) =>
        name == AppPaths.DbFileName || name == AppSettings.FileName || SignatureName.IsMatch(name);

    /// <summary>Verify a backup (zip or legacy .db) and remember the result for the history list.</summary>
    public BackupResult Verify(string path)
    {
        try
        {
            if (!File.Exists(path)) return BackupResult.Fail("The backup file no longer exists.", path);
            var legacy = path.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
            var err = legacy ? VerifyLegacy(path) : VerifyZip(path);
            if (Gate.Wait(TimeSpan.FromMinutes(10)))
                try
                {
                    var st = LoadState();
                    var fi = new FileInfo(path);
                    st.Verified[fi.FullName] = new BackupState.VerifyRecord
                        { Size = fi.Length, WriteTicks = fi.LastWriteTimeUtc.Ticks, Ok = err == null, Error = err, CheckedUtc = UtcNow() };
                    st.Save(DataDir);
                }
                finally { Gate.Release(); }
            return err == null
                ? new BackupResult { Success = true, Path = path, Message = "The backup is intact." }
                : BackupResult.Fail(err, path);
        }
        catch (Exception ex) { return BackupResult.Fail("Verification failed: " + ex.Message, path); }
    }

    private static string? VerifyLegacy(string path)
    {
        var p = DataImport.Inspect(path);
        if (!p.IsValid) return p.Error;
        return DataImport.CheckIntegrity(path, DataImport.MinimumTables, stage: true);
    }

    // ------------------------------------------------------------------ list

    /// <summary>Folders searched for backups: the configured destination (if any) and the default folder.</summary>
    public List<string> BackupFolders()
    {
        var l = new List<string>();
        if (ConfiguredDestination.Length > 0 && Directory.Exists(ConfiguredDestination)) l.Add(ConfiguredDestination);
        if (!l.Any(d => AppPaths.SamePath(d, DefaultDestination))) l.Add(DefaultDestination);
        return l;
    }

    /// <summary>All backups (zip + legacy .db) in the destination and default folders, newest first.</summary>
    public List<BackupEntry> ListAll()
    {
        var all = new List<BackupEntry>();
        foreach (var d in BackupFolders()) all.AddRange(List(d, includeLegacy: true));
        return all.GroupBy(e => Path.GetFullPath(e.Path), StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderByDescending(e => e.CreatedUtc).ToList();
    }

    public List<BackupEntry> List(string dir, bool includeLegacy)
    {
        var result = new List<BackupEntry>();
        try
        {
            if (!Directory.Exists(dir)) return result;
            var st = LoadState();
            BackupState.VerifyRecord? Cached(FileInfo fi) =>
                st.Verified.TryGetValue(fi.FullName, out var v) && v.Size == fi.Length && v.WriteTicks == fi.LastWriteTimeUtc.Ticks ? v : null;

            foreach (var f in Directory.GetFiles(dir, FilePrefix + "*.zip"))
            {
                var fi = new FileInfo(f);
                var parsed = ParseFileName(fi.Name);
                if (parsed == null) continue;
                var manifest = ReadManifest(f);
                var created = parsed.Value.Local.ToUniversalTime();
                if (manifest?["created_utc"]?.GetValue<string>() is { } cs &&
                    DateTime.TryParse(cs, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var c))
                    created = c.ToUniversalTime();
                var cache = Cached(fi);
                var status = manifest == null ? BackupStatus.Failed
                    : cache == null ? BackupStatus.NotVerified
                    : cache.Ok ? BackupStatus.Verified : BackupStatus.Failed;
                var note = manifest == null ? "manifest unreadable" : cache?.Error;
                result.Add(new BackupEntry(fi.FullName, parsed.Value.Type, created, fi.Length, status,
                    manifest?["app_version"]?.GetValue<string>(), note));
            }
            if (includeLegacy)
                foreach (var f in Directory.GetFiles(dir, "*.db"))
                {
                    if (AppPaths.SamePath(f, Path.Combine(DataDir, AppPaths.DbFileName))) continue; // the live database
                    var fi = new FileInfo(f);
                    var cache = Cached(fi);
                    result.Add(new BackupEntry(fi.FullName, BackupType.Legacy, fi.LastWriteTimeUtc, fi.Length, BackupStatus.Legacy,
                        null, cache == null ? null : cache.Ok ? "verified" : "failed: " + cache.Error));
                }
        }
        catch (Exception) { /* unreadable folder → whatever we have */ }
        return result.OrderByDescending(e => e.CreatedUtc).ToList();
    }

    // ------------------------------------------------------------------ retention

    /// <summary>
    /// Delete expired backups in <paramref name="dir"/>: Automatic and Pre-* older than <see cref="RetentionDays"/>,
    /// Monthly older than <see cref="MonthlyMonths"/> months. Manual backups, legacy .db files and any file whose
    /// name we don't recognise are never touched. The newest backup is always kept. Returns deleted paths.
    /// </summary>
    public List<string> ApplyRetention(string dir)
    {
        var deleted = new List<string>();
        try
        {
            if (!Directory.Exists(dir)) return deleted;
            var now = UtcNow().ToLocalTime();
            var ours = Directory.GetFiles(dir, FilePrefix + "*.zip")
                .Select(f => (Path: f, Info: ParseFileName(Path.GetFileName(f))))
                .Where(x => x.Info != null)
                .Select(x => (x.Path, x.Info!.Value.Type, x.Info!.Value.Local))
                .OrderByDescending(x => x.Local).ToList();
            var newest = ours.FirstOrDefault().Path;
            foreach (var (path, type, local) in ours)
            {
                if (path == newest || type == BackupType.Manual) continue;
                var expired = type == BackupType.Monthly
                    ? local < now.AddMonths(-MonthlyMonths)
                    : local < now.AddDays(-RetentionDays);
                if (!expired) continue;
                try { File.Delete(path); deleted.Add(path); } catch (Exception) { /* locked → try next time */ }
            }
            // Leftovers of interrupted writes (our own temp names only), older than a day.
            foreach (var f in Directory.GetFiles(dir, ".tmp_*.zip.partial"))
                if (PartialFile.IsMatch(Path.GetFileName(f)) && File.GetLastWriteTimeUtc(f) < UtcNow().AddDays(-1))
                    TryDelete(f);
        }
        catch (Exception) { /* never fail a backup because of cleanup */ }
        return deleted;
    }

    // ------------------------------------------------------------------ restore

    /// <summary>
    /// Restore a backup into the data folder. The app's database must be CLOSED by the caller.
    /// 1) verify the backup; 2) create a verified Pre-Restore recovery point (abort if that fails, unless
    /// <paramref name="allowWithoutRecoveryPoint"/>); 3) extract to a staging folder and migrate the database there;
    /// 4) rename the current files to *.before-restore; 5) move the staged files in; on any failure the new files
    /// are removed and the originals renamed back; 6) the *.before-restore files are deleted only after success.
    /// settings.json keeps the current "paths" and "backup" sections; location.json is never touched.
    /// </summary>
    public BackupResult Restore(string backupPath, bool allowWithoutRecoveryPoint = false)
    {
        if (!File.Exists(backupPath)) return BackupResult.Fail("The backup file no longer exists.", backupPath);
        var legacy = backupPath.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
        var verr = legacy ? VerifyLegacy(backupPath) : VerifyZip(backupPath);
        if (verr != null) return BackupResult.Fail("The backup failed verification, so nothing was changed: " + verr, backupPath);

        if (!Gate.Wait(TimeSpan.FromMinutes(10)))
            return BackupResult.Fail("Another backup operation is still running. Please try again in a moment.");
        string? recovery = null;
        string? staging = null;
        try
        {
            if (File.Exists(Path.Combine(DataDir, AppPaths.DbFileName)))
            {
                BackupResult rp;
                try { rp = CreateLocked(BackupType.PreRestore); }
                catch (Exception ex) { rp = BackupResult.Fail(ex.Message); }
                if (rp.Success) recovery = rp.Path;
                else if (!allowWithoutRecoveryPoint)
                    return new BackupResult
                    {
                        RecoveryPointFailed = true, Error = rp.Error,
                        Message = "A recovery point of your current data could not be created, so the restore was cancelled. " + rp.Error,
                    };
            }

            staging = Path.Combine(DataDir, $".restore_{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            var stagedDb = Path.Combine(staging, AppPaths.DbFileName);
            var stagedFiles = new List<string>();
            bool hasSettings = false;
            if (legacy)
            {
                DataImport.CopyDatabaseFile(backupPath, stagedDb);
            }
            else
            {
                using var zip = ZipFile.OpenRead(backupPath);
                foreach (var e in zip.Entries)
                {
                    if (e.FullName == ManifestName) continue;
                    if (!IsAllowedEntry(e.FullName)) throw new InvalidDataException($"Unexpected file in backup: {e.FullName}");
                    var target = Path.Combine(staging, e.FullName);
                    e.ExtractToFile(target);
                    if (e.FullName == AppSettings.FileName) hasSettings = true;
                    else if (e.FullName != AppPaths.DbFileName) stagedFiles.Add(target);
                }
            }
            using (new Database(stagedDb)) { } // schema migrations on the copy, before it goes live
            SqliteConnection.ClearAllPools();
            foreach (var sfx in new[] { "-wal", "-shm", "-journal" }) TryDelete(stagedDb + sfx);
            var integrity = DataImport.CheckIntegrity(stagedDb, DataImport.RequiredTables);
            if (integrity != null) throw new InvalidDataException(integrity);

            var liveSettings = Path.Combine(DataDir, AppSettings.FileName);
            if (hasSettings)
            {
                var stagedSettings = Path.Combine(staging, AppSettings.FileName);
                if (!DataImport.MergeSettings(stagedSettings, stagedSettings, liveSettings, "paths", "backup"))
                    throw new InvalidDataException("The settings in the backup could not be read.");
                FixSignaturePointer(stagedSettings, stagedFiles.Select(Path.GetFileName).ToList()!);
                stagedFiles.Add(stagedSettings);
            }
            stagedFiles.Insert(0, stagedDb);

            // Current files that will be replaced / removed.
            var current = new List<string>();
            foreach (var n in new[] { AppPaths.DbFileName, AppPaths.DbFileName + "-wal", AppPaths.DbFileName + "-shm", AppPaths.DbFileName + "-journal" })
                current.Add(Path.Combine(DataDir, n));
            if (hasSettings)
            {
                current.Add(liveSettings);
                current.AddRange(Directory.GetFiles(DataDir, "signature.*").Where(f => SignatureName.IsMatch(Path.GetFileName(f))));
            }
            current = current.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            SwapIn(stagedFiles, current);
            return new BackupResult
            {
                Success = true, Path = backupPath, RecoveryPointPath = recovery,
                Message = "The backup was restored." + (recovery != null ? $" Your previous data was saved to: {recovery}" : ""),
            };
        }
        catch (RestoreSwapException ex)
        {
            return new BackupResult
            {
                Error = ex.Message, RolledBack = ex.RolledBack, RecoveryPointPath = recovery, Path = backupPath,
                Message = (ex.RolledBack
                              ? "The restore failed and your original files were put back unchanged. "
                              : "The restore failed and the original files could not all be put back automatically. ") +
                          ex.Message + (recovery != null ? $" Recovery point: {recovery}" : ""),
            };
        }
        catch (Exception ex)
        {
            return new BackupResult
            {
                Error = ex.Message, RecoveryPointPath = recovery, Path = backupPath,
                Message = "The restore failed before any of your files were changed: " + ex.Message +
                          (recovery != null ? $" Recovery point: {recovery}" : ""),
            };
        }
        finally
        {
            TryDeleteDir(staging);
            Gate.Release();
        }
    }

    private sealed class RestoreSwapException : Exception
    {
        public bool RolledBack { get; }
        public RestoreSwapException(string message, bool rolledBack, Exception inner) : base(message, inner) => RolledBack = rolledBack;
    }

    /// <summary>Rename <paramref name="current"/> aside, move <paramref name="staged"/> in; roll back on failure.</summary>
    private void SwapIn(List<string> staged, List<string> current)
    {
        SqliteConnection.ClearAllPools();
        var asides = new List<(string Original, string Aside)>();
        var placed = new List<string>();
        try
        {
            foreach (var f in current)
            {
                var aside = f + ".before-restore";
                for (var i = 2; File.Exists(aside); i++) aside = $"{f}.before-restore{i}";
                File.Move(f, aside);
                asides.Add((f, aside));
            }
            foreach (var s in staged)
            {
                var dest = Path.Combine(DataDir, Path.GetFileName(s));
                File.Move(s, dest);
                placed.Add(dest);
                RestoreSwapHook?.Invoke(dest);
            }
        }
        catch (Exception ex)
        {
            var ok = true;
            foreach (var p in placed)
                try { File.Delete(p); } catch (Exception) { ok = false; }
            foreach (var (orig, aside) in Enumerable.Reverse(asides))
                try { File.Move(aside, orig, overwrite: true); } catch (Exception) { ok = false; }
            throw new RestoreSwapException(ex.Message, ok, ex);
        }
        foreach (var (_, aside) in asides) TryDelete(aside);
    }

    /// <summary>
    /// If the restored settings point at a signature by absolute path that doesn't exist on this machine but the
    /// backup contained the image, point at the restored copy instead.
    /// </summary>
    private static void FixSignaturePointer(string settingsPath, List<string> restoredSignatureNames)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(settingsPath)) is not JsonObject root) return;
            if (root["minutes"] is not JsonObject m || m["signature"] is not JsonValue v || !v.TryGetValue<string>(out var sig)) return;
            if (!Path.IsPathRooted(sig) || File.Exists(sig) || restoredSignatureNames.Count == 0) return;
            var ext = Path.GetExtension(sig);
            var pick = restoredSignatureNames.FirstOrDefault(n => string.Equals(Path.GetExtension(n), ext, StringComparison.OrdinalIgnoreCase))
                       ?? restoredSignatureNames[0];
            m["signature"] = pick;
            File.WriteAllText(settingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception) { /* leave as is */ }
    }
}
