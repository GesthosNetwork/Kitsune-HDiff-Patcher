using System.Diagnostics;
using System.IO.Compression;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Patcher;

internal static class Patch
{
    private static readonly string[] GAME_FOLDERS =
    [
        "GenshinImpact_Data",
        "Genshin_Data",
        "YuanShen_Data",
        "StarRail_Data",
        "ZenlessZoneZero_Data",
        "ZenlessZoneZeroBeta_Data",
        "BH3_Data",
        "NexusAnima_Data",
        "Client"
    ];

    private static readonly HashSet<string> EXCLUDE_FILES =
    [
        "LICENSE.txt",
        "vulkan_gpu_list_config.txt",
        "ThirdPartyNotices.txt",
        "desc.txt",
        "nameTranslation.txt",
        "AppIdentity.txt",
        "AudioLaucherRecord.txt",
        "DownloadedFullAssets.txt",
        "BeyondAssets/BeyondAssistEditor/Resource/Font/README.md"
    ];

    private static readonly HashSet<string> EXCLUDE_FILES_LOWER =
        EXCLUDE_FILES.Select(NormalizeText).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex VERSION_REGEX =
        new(@"(\d+\.\d+(?:\.\d+)?)", RegexOptions.Compiled);

    private static readonly Regex VERSION_PAIR_REGEX =
        new(@"_(\d+\.\d+(?:\.\d+)?)_(\d+\.\d+(?:\.\d+)?)", RegexOptions.Compiled);

    private static readonly Regex MULTIPART_FIRST_001_REGEX =
        new(@"\.(7z|zip|rar)\.0*1$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MULTIPART_PART1_RAR_REGEX =
        new(@"\.part1\.rar$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MULTIPART_ANY_PART_REGEX =
        new(@"\.(7z|zip|rar)\.0*\d+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MULTIPART_ANY_RAR_PART_REGEX =
        new(@"\.part\d+\.rar$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SEVEN_ZIP_PROGRESS_LINE_REGEX =
        new(@"^\s*\d{1,3}%\s+(?<current>\d+)\b", RegexOptions.Compiled);

    private static bool pending_delete_for_migration = false;
    private static bool audio_migration_attempted = false;
    private static bool audio_migration_succeeded = true;

    private static readonly HashSet<string> deleteList = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> processedArchives = new();
    private static readonly Dictionary<string, List<ArchiveEntry>> archiveEntryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record ArchiveEntry(string Path, bool IsDirectory);
    private sealed record ArchiveJob(FileInfo Archive, bool IsMultipart, string LogicalName);

    public static IReadOnlyList<string> ProcessedArchives => processedArchives;
    public static bool HasAppliedPatches { get; private set; }

    private static string? HPATCHZ_PATH;
    private static string? SEVEN_ZIP_PATH;

    public static int Run(string[] args)
    {
        try
        {
            deleteList.Clear();
            processedArchives.Clear();
            archiveEntryCache.Clear();
            pending_delete_for_migration = false;
            audio_migration_attempted = false;
            audio_migration_succeeded = true;
            HasAppliedPatches = false;

            Program.SetTitle("Detecting game folder...");
            var gameFolder = DetectGameFolder();
            Logger.Info($"Game folder: {gameFolder.Name}");

            Program.SetTitle("Preparing tools...");
            CheckTools();

            bool patch_done = false;

            var cwd = Directory.GetCurrentDirectory();
            var multipartArchives = GetMultipartFirstParts();
            var candidates = new List<string>();
            candidates.AddRange(Directory.GetFiles(cwd, "*.zip", SearchOption.TopDirectoryOnly));
            candidates.AddRange(Directory.GetFiles(cwd, "*.7z", SearchOption.TopDirectoryOnly));
            candidates.AddRange(Directory.GetFiles(cwd, "*.rar", SearchOption.TopDirectoryOnly));
            candidates.AddRange(Directory.GetFiles(cwd, "*.tar.gz", SearchOption.TopDirectoryOnly));

            var filtered = candidates
                .Select(Path.GetFileName)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Cast<string>()
                .Where(x => !IsPartFileName(x))
                .ToList();

            var archiveJobs = multipartArchives
                .Select(first => new ArchiveJob(first, true, LogicalNameFromFirst(first)))
                .Concat(filtered.Select(name =>
                {
                    var archive = new FileInfo(name);
                    return new ArchiveJob(archive, false, name);
                }))
                .OrderBy(job => IsGameArchiveName(job.LogicalName) ? 0 : 1)
                .ThenBy(job => job.LogicalName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (ArchiveJob job in archiveJobs)
            {
                if (job.Archive.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    _ = GetArchiveEntries(job.Archive);
                }
                catch {}
            }

            int totalArchives = archiveJobs.Count;
            Logger.Info(totalArchives == 0
                ? "No update archives found."
                : $"Found {totalArchives} update archive(s).");

            int archiveIndex = 0;
            foreach (ArchiveJob job in archiveJobs)
            {
                archiveIndex++;
                Program.SetTitle($"Processing {ShortTitleText(job.Archive.Name)}");
                Logger.Archive(job.LogicalName, archiveIndex, totalArchives);

                try
                {
                    bool archivedPatched;
                    if (job.IsMultipart)
                    {
                        archivedPatched = ExtractMultipartAndProcess(job.Archive, gameFolder);
                    }
                    else
                    {
                        ExtractSingleArchive(job.Archive);
                        archivedPatched = ProcessLogicalArchive(job.LogicalName, gameFolder, job.Archive);
                    }

                    patch_done |= archivedPatched;
                    if (archivedPatched)
                    {
                        processedArchives.Add(job.LogicalName);
                    }
                }
                catch (Exception ex)
                {
                    string kind = job.IsMultipart ? "multipart archive" : "archive";
                    Logger.Error($"Error processing {kind} {job.Archive.Name}: {ex.Message}");
                    if (!job.IsMultipart)
                    {
                        throw;
                    }
                }
            }

            Program.SetTitle("Processing remaining HDiff patches...");
            if (HasHDiffInputs())
            {
                patch_done |= ApplyHDiff();
            }

            if (patch_done && pending_delete_for_migration && audio_migration_succeeded)
            {
                Program.SetTitle("Deleting obsolete files...");
                DeleteFiles();
            }
            else if (pending_delete_for_migration && !audio_migration_succeeded)
            {
                Logger.Warning("Obsolete-file cleanup was skipped because audio migration did not complete; the remaining source files were preserved.");
            }

            Program.SetTitle("Cleaning temporary files...");
            if (!CleanupAuxFiles(gameFolder))
            {
                throw new IOException("Cleanup did not complete successfully; verification was not started.");
            }

            Program.SetTitle("Removing empty directories...");
            CleanupEmptyDirs(gameFolder);
            CleanupEmptyDirsRoot();

            return 0;
        }
        catch (Exception ex)
        {
            Program.SetTitle("Failed");
            Logger.Error(ex.Message);
            return 1;
        }
    }

    private static bool HasHDiffInputs()
    {
        if (File.Exists("hdifffiles.txt") || File.Exists("hdiffmap.json"))
        {
            return true;
        }

        return Directory.EnumerateFiles(
            Directory.GetCurrentDirectory(), "*.hdiff", SearchOption.AllDirectories).Any();
    }

    private static string NormalizeText(string value)
    {
        return value
            .Replace('\\', '/').ToLowerInvariant().TrimStart('.', '/');
    }

    private static string NormalizeVersion(string v)
    {
        var parts = v.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2)
        {
            return $"{parts[0]}.{parts[1]}.0";
        }

        return v;
    }

    private static bool IsVersionLess(int major, int minor, int targetMajor, int targetMinor)
    {
        return major < targetMajor || (major == targetMajor && minor < targetMinor);
    }

    private static bool IsVersionAtLeast(int major, int minor, int targetMajor, int targetMinor)
    {
        return major > targetMajor || (major == targetMajor && minor >= targetMinor);
    }

    private static int[] ParseVersionParts(string version)
    {
        var parts = version.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(int.Parse)
            .ToArray();

        if (parts.Length == 0 || parts.Length > 3)
        {
            throw new FormatException($"Invalid version: {version}");
        }

        return [.. parts, .. Enumerable.Repeat(0, 3 - parts.Length)];
    }

    private static int CompareVersions(string left, string right)
    {
        var a = ParseVersionParts(left);
        var b = ParseVersionParts(right);

        for (int i = 0; i < 3; i++)
        {
            int comparison = a[i].CompareTo(b[i]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    private static bool SupportsAudioMigration(DirectoryInfo gameFolder)
    {
        return gameFolder.Name.Equals("GenshinImpact_Data", StringComparison.OrdinalIgnoreCase)
            || gameFolder.Name.Equals("Genshin_Data", StringComparison.OrdinalIgnoreCase)
            || gameFolder.Name.Equals("YuanShen_Data", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePathText(string path)
    {
        try
        {
            return NormalizeText(Path.GetFullPath(path));
        }
        catch
        {
            return NormalizeText(path);
        }
    }

    private static string ShortTitleText(string text, int maxLength = 64)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        text = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length <= maxLength)
        {
            return text;
        }

        return text[..(maxLength - 3)] + "...";
    }

    private static void SetFileTitle(string action, string path)
    {
        Program.SetTitle($"{action} {ShortTitleText(path)}");
    }

    private static bool IsExcluded(FileSystemInfo path)
    {
        string name_lower = path.Name.ToLowerInvariant();
        if (name_lower.EndsWith(".license.txt", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string candidate_text = NormalizePathText(path.FullName);

        if (EXCLUDE_FILES_LOWER.Contains(candidate_text))
        {
            return true;
        }

        foreach (var excluded in EXCLUDE_FILES_LOWER)
        {
            if (candidate_text.EndsWith("/" + excluded, StringComparison.OrdinalIgnoreCase) ||
                candidate_text == excluded)
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureWritable(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return;
        }

        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch {}
    }

    private static void MakeWritableRecursive(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return;
        }

        if (File.Exists(path))
        {
            EnsureWritable(path);
            return;
        }

        try
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    EnsureWritable(item);
                }
                catch {}
            }
        }
        catch {}

        EnsureWritable(path);
    }

    private static (int ExitCode, string Output) RunProcess(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Directory.GetCurrentDirectory(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi);

        if (process == null)
        {
            throw new Exception($"Failed start process: {exe}");
        }

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        Task.WaitAll(outputTask, errorTask);

        string output = string.Join(
            Environment.NewLine,
            new[] { outputTask.Result, errorTask.Result }
                .Where(value => !string.IsNullOrWhiteSpace(value)));

        return (process.ExitCode, output);
    }

    private static string FormatProcessFailure(int exitCode, string output)
    {
        string detail = output
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        if (detail.Length > 1200)
        {
            detail = detail[^1200..];
        }

        return string.IsNullOrWhiteSpace(detail)
            ? $"hpatchz exit code {exitCode}"
            : $"hpatchz exit code {exitCode}: {detail}";
    }

    private sealed class ArchiveProgressTracker
    {
        private readonly object sync = new();
        private readonly int totalFiles;
        private int processedFiles = -1;

        public ArchiveProgressTracker(int totalFiles)
        {
            this.totalFiles = totalFiles;
        }

        public void ReportSevenZipProgress(int? reportedFiles)
        {
            if (!reportedFiles.HasValue || totalFiles <= 0)
            {
                return;
            }

            lock (sync)
            {
                int nextFiles = Math.Clamp(reportedFiles.Value, 0, totalFiles);
                if (nextFiles <= processedFiles)
                {
                    return;
                }

                processedFiles = nextFiles;
                double percent = processedFiles / (double)totalFiles * 100d;
                Logger.ProgressPercent("ARCHIVE", percent, processedFiles, totalFiles);
            }
        }
    }

    private static int RunSevenZipProcess(
        string exe,
        IEnumerable<string> args,
        IReadOnlyCollection<ArchiveEntry> archiveEntries)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Directory.GetCurrentDirectory(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi);

        if (process == null)
        {
            throw new Exception($"Failed start process: {exe}");
        }

        int totalFiles = archiveEntries.Count(entry => !entry.IsDirectory);
        var progress = new ArchiveProgressTracker(totalFiles);

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = ReadSevenZipErrorAndProgressAsync(process.StandardError, progress);
        process.WaitForExit();

        Task.WaitAll(outputTask, errorTask);
        string output = outputTask.GetAwaiter().GetResult();
        string error = errorTask.GetAwaiter().GetResult();

        if (process.ExitCode != 0)
        {
            string detail = string.Join(Environment.NewLine,
                new[] { error.Trim(), output.Trim() }.Where(value => value.Length > 0));
            if (detail.Length > 1200)
            {
                detail = detail[^1200..];
            }

            string message = $"7z extraction failed with exit code {process.ExitCode}";
            if (!string.IsNullOrWhiteSpace(detail))
            {
                message += $": {detail}";
            }

            throw new Exception(message);
        }

        if (totalFiles > 0)
        {
            Logger.ProgressPercent("ARCHIVE", 100d, totalFiles, totalFiles);
            Logger.EndProgress();
        }

        return process.ExitCode;
    }

    private static async Task<string> ReadSevenZipErrorAndProgressAsync(
        StreamReader reader,
        ArchiveProgressTracker progress)
    {
        var buffer = new char[512];
        var line = new StringBuilder();
        var errorOutput = new StringBuilder();

        while (true)
        {
            int read = await reader.ReadAsync(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            for (int i = 0; i < read; i++)
            {
                char current = buffer[i];

                if (current is '\r' or '\n')
                {
                    ProcessSevenZipErrorLine(line.ToString(), progress, errorOutput);
                    line.Clear();
                }
                else if (!char.IsControl(current))
                {
                    line.Append(current);
                }
            }

            if (line.Length > 0)
            {
                ProcessSevenZipProgressSnapshot(line.ToString(), progress);
            }
        }

        if (line.Length > 0)
        {
            ProcessSevenZipErrorLine(line.ToString(), progress, errorOutput);
        }

        return errorOutput.ToString();
    }

    private static void ProcessSevenZipProgressSnapshot(
        string outputLine,
        ArchiveProgressTracker progress)
    {
        Match progressMatch = SEVEN_ZIP_PROGRESS_LINE_REGEX.Match(outputLine.Trim());
        if (!progressMatch.Success ||
            !int.TryParse(progressMatch.Groups["current"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int count))
        {
            return;
        }

        progress.ReportSevenZipProgress(count);
    }

    private static void ProcessSevenZipErrorLine(
        string outputLine,
        ArchiveProgressTracker progress,
        StringBuilder errorOutput)
    {
        string trimmed = outputLine.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        Match progressMatch = SEVEN_ZIP_PROGRESS_LINE_REGEX.Match(trimmed);
        if (progressMatch.Success)
        {
            ProcessSevenZipProgressSnapshot(trimmed, progress);
            return;
        }

        errorOutput.AppendLine(trimmed);
    }

    private static List<ArchiveEntry> GetArchiveEntries(FileInfo archive)
    {
        string archivePath = Path.GetFullPath(archive.FullName);
        if (archiveEntryCache.TryGetValue(archivePath, out List<ArchiveEntry>? cached))
        {
            return cached;
        }

        string sevenZip = SEVEN_ZIP_PATH ?? throw new InvalidOperationException("7z.exe not loaded.");
        (int exitCode, string output) = RunProcess(sevenZip, new[] { "l", "-slt", archivePath });

        if (exitCode != 0)
        {
            string detail = output.Trim();
            if (detail.Length > 1200)
            {
                detail = detail[^1200..];
            }

            throw new Exception(string.IsNullOrWhiteSpace(detail)
                ? $"Unable to read archive file list: {archive.Name}"
                : $"Unable to read archive file list: {archive.Name}: {detail}");
        }

        var entries = new List<ArchiveEntry>();
        bool entriesStarted = false;
        string? entryPath = null;
        bool isDirectory = false;

        void CommitEntry()
        {
            if (!string.IsNullOrWhiteSpace(entryPath))
            {
                entries.Add(new ArchiveEntry(entryPath, isDirectory));
            }

            entryPath = null;
            isDirectory = false;
        }

        using var stringReader = new StringReader(output);
        string? line;
        while ((line = stringReader.ReadLine()) != null)
        {
            if (!entriesStarted)
            {
                if (line.Trim() == "----------")
                {
                    entriesStarted = true;
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                CommitEntry();
                continue;
            }

            if (line.StartsWith("Path = ", StringComparison.Ordinal))
            {
                entryPath = line["Path = ".Length..];
            }
            else if (line.StartsWith("Folder = +", StringComparison.Ordinal))
            {
                isDirectory = true;
            }
            else if (line.StartsWith("Attributes = ", StringComparison.Ordinal))
            {
                string attributes = line["Attributes = ".Length..].TrimStart();
                if (attributes.StartsWith("D", StringComparison.OrdinalIgnoreCase))
                {
                    isDirectory = true;
                }
            }
        }

        CommitEntry();

        if (!entriesStarted)
        {
            throw new Exception($"Unrecognized 7z file listing format: {archive.Name}");
        }

        archiveEntryCache[archivePath] = entries;
        return entries;
    }

    private static string NormalizeArchivePath(string path)
    {
        string normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimStart('/');
    }

    private static bool TryResolveWorkingPath(string path, out string fullPath, out string relativePath)
    {
        fullPath = string.Empty;
        relativePath = string.Empty;

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string root = Path.GetFullPath(Directory.GetCurrentDirectory());
            string osPath = path.Trim()
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar);
            string combined = Path.IsPathRooted(osPath) ? osPath : Path.Combine(root, osPath);
            fullPath = Path.GetFullPath(combined);

            string relative = Path.GetRelativePath(root, fullPath);
            if (relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                Path.IsPathRooted(relative))
            {
                fullPath = string.Empty;
                return false;
            }

            relativePath = relative == "." ? string.Empty : NormalizeArchivePath(relative);
            return true;
        }
        catch
        {
            fullPath = string.Empty;
            relativePath = string.Empty;
            return false;
        }
    }

    private static string? TryReadArchiveTextEntry(FileInfo archive, string entryPath)
    {
        try
        {
            string sevenZip = SEVEN_ZIP_PATH ?? throw new InvalidOperationException("7z.exe not loaded.");
            (int exitCode, string output) = RunProcess(
                sevenZip,
                new[] { "e", "-so", "-bso0", "-bsp0", archive.FullName, entryPath });

            return exitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ReplaceTextInFile(string filepath)
    {
        if (!File.Exists(filepath))
        {
            return;
        }

        string text = File.ReadAllText(filepath, Encoding.UTF8);
        text = text.Replace("{\"remoteName\": \"", "").Replace("\"}", "").Replace("/", "\\");
        File.WriteAllText(filepath, text, new UTF8Encoding(false));
    }

    private static DirectoryInfo DetectGameFolder()
    {
        foreach (var folder in GAME_FOLDERS)
        {
            var dir = new DirectoryInfo(folder);
            if (dir.Exists)
            {
                return dir;
            }
        }

        throw new DirectoryNotFoundException($"No supported game folder found. Expected one of: {string.Join(", ", GAME_FOLDERS)}");
    }

    private static void CheckTools()
    {
        try
        {
            HPATCHZ_PATH = EmbeddedTools.Extract("hpatchz.exe");
            SEVEN_ZIP_PATH = EmbeddedTools.Extract("7z.exe");

            if (!File.Exists(HPATCHZ_PATH))
            {
                throw new FileNotFoundException("Failed extracting hpatchz.exe");
            }

            if (!File.Exists(SEVEN_ZIP_PATH))
            {
                throw new FileNotFoundException("Failed extracting 7z.exe");
            }
        }
        catch (Exception ex)
        {
            throw new Exception($"Tool extraction failed: {ex.Message}", ex);
        }
    }

    private static void DeleteFiles(bool defer = false)
    {
        Program.SetTitle("Deleting obsolete files...");

        string delete_txt = "deletefiles.txt";
        if (File.Exists(delete_txt))
        {
            ReplaceTextInFile(delete_txt);

            foreach (string raw in File.ReadAllLines(delete_txt, Encoding.UTF8)
                .Select(line => line.Trim())
                .Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                string target = raw;
                try
                {
                    target = Path.GetFullPath(raw);
                }
                catch {}

                deleteList.Add(target);
            }

            try
            {
                File.Delete(delete_txt);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to delete {delete_txt}: {ex.Message}");
            }
        }

        if (defer || deleteList.Count == 0)
        {
            return;
        }

        List<string> targets = deleteList
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        deleteList.Clear();

        int total = targets.Count;
        int processed = 0;
        int deleted = 0;
        int notFound = 0;
        var failures = new List<string>();

        Logger.Progress("DELETE", 0, total);

        foreach (string target in targets)
        {
            try
            {
                SetFileTitle("Deleting", target);

                if (!File.Exists(target) && !Directory.Exists(target))
                {
                    notFound++;
                    continue;
                }

                MakeWritableRecursive(target);

                if (File.Exists(target))
                {
                    File.Delete(target);
                }
                else
                {
                    Directory.Delete(target, true);
                }

                deleted++;
            }
            catch (Exception ex)
            {
                failures.Add($"Failed to delete '{target}': {ex.Message}");
            }
            finally
            {
                processed++;
                Logger.Progress("DELETE", processed, total);
            }
        }

        Logger.CompleteProgress("DELETE", total);
        Logger.Info($"Obsolete-file processing completed. Deleted: {deleted}; Not found: {notFound}; Failed: {failures.Count}.");

        foreach (string failure in failures)
        {
            Logger.Warning(failure);
        }
    }

    private static List<(FileInfo Source, FileInfo Patch, FileInfo Target)> ReadHdiffmapJson()
    {
        string hdiffmap = "hdiffmap.json";
        if (!File.Exists(hdiffmap))
        {
            return [];
        }

        try
        {
            string json = File.ReadAllText(hdiffmap, Encoding.UTF8);
            using var doc = JsonDocument.Parse(json);

            var results = new List<(FileInfo, FileInfo, FileInfo)>();

            if (!doc.RootElement.TryGetProperty("diff_map", out var diffMap) ||
                diffMap.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (var entry in diffMap.EnumerateArray())
            {
                string? source = entry.TryGetProperty("source_file_name", out var s) ? s.GetString() : null;
                string? patch = entry.TryGetProperty("patch_file_name", out var p) ? p.GetString() : null;
                string? target = entry.TryGetProperty("target_file_name", out var t) ? t.GetString() : null;

                if (string.IsNullOrWhiteSpace(source) ||
                    string.IsNullOrWhiteSpace(patch) ||
                    string.IsNullOrWhiteSpace(target))
                {
                    Logger.Warning($"Invalid diff_map entry: {entry}");
                    continue;
                }

                results.Add((new FileInfo(source), new FileInfo(patch), new FileInfo(target)));
            }

            return results;
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to parse hdiffmap.json: {ex.Message}");
            return [];
        }
    }

    private static void UpdatePatchProgress(ref int processed, int total)
    {
        if (total <= 0)
        {
            return;
        }

        processed++;
        Logger.Progress("PATCH", processed, total);
    }

    private static bool ApplyHDiff()
    {
        Logger.Info("Processing HDiff patches...");
        bool hasHdiffFiles = File.Exists("hdifffiles.txt");
        bool hasHdiffMap = File.Exists("hdiffmap.json");

        if (!hasHdiffFiles && !hasHdiffMap)
        {
            return ApplyHDiffWithoutMapping();
        }

        string hdifffilesTxt = "hdifffiles.txt";
        var targets = new List<string>();

        if (hasHdiffFiles)
        {
            Logger.Info("HDiff map: hdifffiles.txt");
            ReplaceTextInFile(hdifffilesTxt);
            targets = File.ReadAllLines(hdifffilesTxt, Encoding.UTF8)
                .Select(line => line.Trim())
                .Where(target => !string.IsNullOrWhiteSpace(target))
                .ToList();
        }

        List<(FileInfo Source, FileInfo Patch, FileInfo Target)> mapItems = hasHdiffMap
            ? ReadHdiffmapJson()
            : new List<(FileInfo Source, FileInfo Patch, FileInfo Target)>();

        if (hasHdiffMap)
        {
            Logger.Info("HDiff map: hdiffmap.json");
        }

        int total = targets.Count + mapItems.Count;
        int processed = 0;
        int applied = 0;
        int skipped = 0;
        int failed = 0;
        var warnings = new List<string>();

        if (total == 0)
        {
            Logger.Info("No HDiff patches found in the mapping files.");
            return false;
        }

        Logger.Progress("PATCH", 0, total);

        foreach (string target in targets)
        {
            string originalFile = target;
            string hdiff = $"{target}.hdiff";

            if (!File.Exists(originalFile))
            {
                skipped++;
                warnings.Add($"Target file not found: {originalFile}");
                UpdatePatchProgress(ref processed, total);
                continue;
            }

            if (!File.Exists(hdiff))
            {
                skipped++;
                warnings.Add($"Patch file not found: {hdiff}");
                UpdatePatchProgress(ref processed, total);
                continue;
            }

            EnsureWritable(originalFile);

            try
            {
                Program.SetTitle($"Patching {ShortTitleText(Path.GetFileName(originalFile))}");

                (int code, string output) = RunProcess(
                    HPATCHZ_PATH ?? throw new InvalidOperationException("hpatchz.exe not loaded."),
                    new[]
                    {
                        "-f",
                        Path.GetFullPath(originalFile),
                        Path.GetFullPath(hdiff),
                        Path.GetFullPath(originalFile)
                    });

                if (code != 0)
                {
                    throw new Exception(FormatProcessFailure(code, output));
                }

                applied++;
                HasAppliedPatches = true;
            }
            catch (Exception ex)
            {
                failed++;
                Logger.Error($"HDiff patching stopped. Applied: {applied}; Skipped: {skipped}; Failed: {failed}.");
                throw new Exception($"hpatchz failed for {originalFile}: {ex.Message}", ex);
            }

            try
            {
                File.Delete(hdiff);
            }
            catch {}

            UpdatePatchProgress(ref processed, total);
        }

        foreach (var item in mapItems)
        {
            var source = item.Source;
            var patch = item.Patch;
            var target = item.Target;

            if (!source.Exists)
            {
                skipped++;
                warnings.Add($"Source file not found: {source.FullName}");
                UpdatePatchProgress(ref processed, total);
                continue;
            }

            if (!patch.Exists)
            {
                skipped++;
                warnings.Add($"Patch file not found: {patch.FullName}");
                UpdatePatchProgress(ref processed, total);
                continue;
            }

            try
            {
                if (target.Directory != null)
                {
                    target.Directory.Create();
                }

                EnsureWritable(source.FullName);
                Program.SetTitle($"Patching {ShortTitleText(target.Name)}");

                (int code, string output) = RunProcess(
                    HPATCHZ_PATH ?? throw new InvalidOperationException("hpatchz.exe not loaded."),
                    new[] { "-f", source.FullName, patch.FullName, target.FullName });

                if (code != 0)
                {
                    throw new Exception(FormatProcessFailure(code, output));
                }

                applied++;
                HasAppliedPatches = true;

                if (!source.FullName.Equals(target.FullName, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        EnsureWritable(source.FullName);
                        File.Delete(source.FullName);
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"Failed to delete old source file {source.FullName}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                failed++;
                Logger.Error($"HDiff patching stopped. Applied: {applied}; Skipped: {skipped}; Failed: {failed}.");
                throw new Exception($"hpatchz failed for {source.FullName}: {ex.Message}", ex);
            }

            try
            {
                File.Delete(patch.FullName);
            }
            catch {}

            UpdatePatchProgress(ref processed, total);
        }

        Logger.CompleteProgress("PATCH", total);
        Logger.Info($"HDiff patching completed. Applied: {applied}; Skipped: {skipped}; Failed: {failed}.\n");

        foreach (string warning in warnings)
        {
            Logger.Warning(warning);
        }

        try
        {
            if (hasHdiffFiles && File.Exists(hdifffilesTxt))
            {
                File.Delete(hdifffilesTxt);
            }
        }
        catch {}

        try
        {
            if (hasHdiffMap && File.Exists("hdiffmap.json"))
            {
                File.Delete("hdiffmap.json");
            }
        }
        catch {}

        return applied > 0;
    }

    private static bool ApplyHDiffWithoutMapping()
    {
        bool patched = false;
        string root = Directory.GetCurrentDirectory();
        var hdiffFiles = Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(x => x.EndsWith(".hdiff", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int total = hdiffFiles.Count;
        if (total == 0)
        {
            return false;
        }

        int pairCount = hdiffFiles.Count(hdiff => File.Exists(hdiff[..^".hdiff".Length]));
        Logger.Info("No mapping file found; using adjacent HDiff detection.");
        Logger.Info($"Found {pairCount} adjacent HDiff pair(s).");

        int processed = 0;
        int applied = 0;
        int skipped = 0;
        int failed = 0;
        var warnings = new List<string>();

        Logger.Progress("PATCH", 0, total);

        foreach (string hdiff in hdiffFiles)
        {
            string source = hdiff[..^".hdiff".Length];

            if (!File.Exists(source))
            {
                skipped++;
                warnings.Add($"Source file not found: {source}");
                UpdatePatchProgress(ref processed, total);
                continue;
            }

            EnsureWritable(source);

            try
            {
                Program.SetTitle($"Patching {ShortTitleText(Path.GetFileName(source))}");

                (int code, string output) = RunProcess(
                    HPATCHZ_PATH ?? throw new InvalidOperationException("hpatchz.exe not loaded."),
                    new[]
                    {
                        "-f", Path.GetFullPath(source), Path.GetFullPath(hdiff), Path.GetFullPath(source)
                    });

                if (code != 0)
                {
                    throw new Exception(FormatProcessFailure(code, output));
                }

                patched = true;
                applied++;
                HasAppliedPatches = true;
            }
            catch (Exception ex)
            {
                failed++;
                Logger.Error($"HDiff patching stopped. Applied: {applied}; Skipped: {skipped}; Failed: {failed}.");
                throw new Exception($"hpatchz failed for {source}: {ex.Message}", ex);
            }

            try
            {
                File.Delete(hdiff);
            }
            catch {}

            UpdatePatchProgress(ref processed, total);
        }

        Logger.CompleteProgress("PATCH", total);
        Logger.Info($"HDiff patching completed. Applied: {applied}; Skipped: {skipped}; Failed: {failed}.\n");

        foreach (string warning in warnings)
        {
            Logger.Warning(warning);
        }

        return patched;
    }

    private static void ExtractWith7z(FileInfo archive)
    {
        if (archive.Name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            ExtractTarGzWith7z(archive);
            return;
        }

        ExtractArchiveWith7z(archive);
    }

    private static void ExtractTarGzWith7z(FileInfo archive)
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"Kitsune-TarGz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        string tarFileName = archive.Name[..^".gz".Length];
        string tarPath = Path.Combine(tempDirectory, tarFileName);

        try
        {
            using (var input = File.OpenRead(archive.FullName))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new FileStream(tarPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                gzip.CopyTo(output);
            }

            var tarArchive = new FileInfo(tarPath);
            List<ArchiveEntry> tarEntries = GetArchiveEntries(tarArchive);
            archiveEntryCache[Path.GetFullPath(archive.FullName)] = tarEntries;
            ExtractArchiveWith7z(tarArchive);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDirectory))
                {
                    Directory.Delete(tempDirectory, recursive: true);
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Unable to remove temporary TAR workspace: {ex.Message}");
            }
        }
    }

    private static void ExtractArchiveWith7z(FileInfo archive)
    {
        string sevenZip = SEVEN_ZIP_PATH ?? throw new InvalidOperationException("7z.exe not loaded.");
        List<ArchiveEntry> archiveEntries = GetArchiveEntries(archive);

        int code = RunSevenZipProcess(sevenZip,
            new[]
            {
                "x", archive.FullName, "-o.", "-y", "-bsp2", "-sccUTF-8"
            },
            archiveEntries);

        if (code != 0)
        {
            throw new Exception($"7z extraction failed: {archive.Name}");
        }
    }

    private static bool IsGameArchiveName(string archiveName)
    {
        return Path.GetFileName(archiveName).StartsWith("game_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMultipartFirst(FileInfo file)
    {
        string name = file.Name.ToLowerInvariant();

        if (MULTIPART_FIRST_001_REGEX.IsMatch(name))
        {
            return true;
        }

        if (MULTIPART_PART1_RAR_REGEX.IsMatch(name))
        {
            return true;
        }

        return false;
    }

    private static List<FileInfo> GetMultipartFirstParts()
    {
        var result = new List<FileInfo>();

        foreach (var file in Directory.GetFiles(Directory.GetCurrentDirectory()))
        {
            var info = new FileInfo(file);
            if (!info.Exists)
            {
                continue;
            }

            if (IsMultipartFirst(info))
            {
                result.Add(info);
            }
        }

        return result
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<FileInfo> CollectPartsForFirst(FileInfo first)
    {
        string name = first.Name;
        string lower = name.ToLowerInvariant();
        var result = new List<FileInfo>();

        var match = Regex.Match(lower, @"^(.*\.(?:7z|zip|rar))\.0*1$");
        if (match.Success)
        {
            string prefix = match.Groups[1].Value;

            foreach (var file in Directory.GetFiles(Directory.GetCurrentDirectory(), prefix + ".*"))
            {
                result.Add(new FileInfo(file));
            }

            return result.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        if (lower.EndsWith(".part1.rar", StringComparison.OrdinalIgnoreCase))
        {
            string prefix = name[..^".part1.rar".Length];

            foreach (var file in Directory.GetFiles(Directory.GetCurrentDirectory(), prefix + ".part*.rar"))
            {
                result.Add(new FileInfo(file));
            }

            return result.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        result.Add(first);
        return result;
    }

    private static string LogicalNameFromFirst(FileInfo first)
    {
        string name = first.Name;
        string lower = name.ToLowerInvariant();

        var match = Regex.Match(lower, @"^(.*\.(?:7z|zip|rar))\.0*1$");
        if (match.Success)
        {
            return match.Groups[1].Value;
        }

        if (lower.EndsWith(".part1.rar", StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        return name;
    }

    private static bool ExtractMultipartAndProcess(FileInfo first, DirectoryInfo gameFolder)
    {
        string logical = LogicalNameFromFirst(first);

        try
        {
            Program.SetTitle($"Extracting {ShortTitleText(first.Name)}");
            ExtractWith7z(first);
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to extract multipart {first}: {ex.Message}");
        }

        foreach (var part in CollectPartsForFirst(first))
        {
            try
            {
                if (!IsExcluded(part))
                {
                    part.Delete();
                }
            }
            catch {}
        }

        return ProcessLogicalArchive(logical, gameFolder, first);
    }

    private static bool IsPartFileName(string name)
    {
        string ln = name.ToLowerInvariant();

        if (MULTIPART_FIRST_001_REGEX.IsMatch(ln)) { return true; }
        if (MULTIPART_PART1_RAR_REGEX.IsMatch(ln)) { return true; }
        if (MULTIPART_ANY_PART_REGEX.IsMatch(ln)) { return true; }
        if (MULTIPART_ANY_RAR_PART_REGEX.IsMatch(ln)) { return true; }

        return false;
    }

    private static void ExtractSingleArchive(FileInfo archive)
    {
        Program.SetTitle($"Extracting {ShortTitleText(archive.Name)}");
        ExtractWith7z(archive);

        try
        {
            if (!IsExcluded(archive))
            {
                archive.Delete();
            }
        }
        catch {}
    }

    private static (string? From, string? To) ParseFromToVersionsFromName(string name)
    {
        var match = VERSION_PAIR_REGEX.Match(name);
        if (match.Success)
        {
            return (
                NormalizeVersion(match.Groups[1].Value),
                NormalizeVersion(match.Groups[2].Value)
            );
        }

        return (null, null);
    }

    private static bool MigrateAudioIfNeeded(DirectoryInfo gameFolder, string? versionFrom, string? versionTo)
    {
        if (versionTo == null || !SupportsAudioMigration(gameFolder))
        {
            return false;
        }

        Program.SetTitle("Migrating audio files...");

        try
        {
            if (CompareVersions(versionTo, "3.5.50") < 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        string oldPath = Path.Combine(gameFolder.FullName, "StreamingAssets", "Audio", "GeneratedSoundBanks", "Windows");
        string newPath = Path.Combine(gameFolder.FullName, "StreamingAssets", "AudioAssets");

        if (!Directory.Exists(oldPath))
        {
            Logger.Info("Legacy audio directory not found; migration is not required.");
            return true;
        }

        string[] audioFiles;
        try
        {
            audioFiles = Directory.GetFiles(oldPath, "*", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Unable to enumerate legacy audio files: {ex.Message}");
            return false;
        }

        Directory.CreateDirectory(newPath);
        Logger.Info("Migrating audio files...");

        int migrated = 0;
        int failed = 0;
        int processed = 0;

        if (audioFiles.Length > 0)
        {
            Logger.Progress("MIGRATE", 0, audioFiles.Length);
        }

        foreach (string file in audioFiles)
        {
            try
            {
                string relative = Path.GetRelativePath(oldPath, file);
                string destination = Path.Combine(newPath, relative);

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

                try
                {
                    File.Move(file, destination, true);
                }
                catch
                {
                    File.Copy(file, destination, true);
                }

                migrated++;
            }
            catch
            {
                failed++;
            }
            finally
            {
                processed++;
                if (audioFiles.Length > 0)
                {
                    Logger.Progress("MIGRATE", processed, audioFiles.Length);
                }
            }
        }

        if (audioFiles.Length > 0)
        {
            Logger.CompleteProgress("MIGRATE", audioFiles.Length);
        }

        Logger.Info($"Audio migration completed. Migrated: {migrated}; Failed: {failed}.");

        if (failed > 0)
        {
            Logger.Warning($"{failed} audio file(s) could not be migrated. The legacy audio directory was preserved.");
            return false;
        }

        try
        {
            Directory.Delete(oldPath, true);
        }
        catch (Exception ex)
        {
            Logger.Warning($"Unable to remove the legacy audio directory: {ex.Message}");
        }

        return true;
    }

    private static bool ProcessLogicalArchive(string archiveName, DirectoryInfo gameFolder, FileInfo archiveFile)
    {
        bool patched = false;
        var versions = ParseFromToVersionsFromName(archiveName);

        bool needsMigration = false;

        if (!audio_migration_attempted &&
            IsGameArchiveName(archiveName) &&
            SupportsAudioMigration(gameFolder) &&
            versions.From != null &&
            versions.To != null)
        {
            try
            {
                bool oldVersion = CompareVersions(versions.From, "3.5.50") < 0;
                bool newVersion = CompareVersions(versions.To, "3.5.50") >= 0;

                needsMigration = oldVersion && newVersion;
            }
            catch
            {
                needsMigration = false;
            }
        }

        if (needsMigration)
        {
            audio_migration_attempted = true;
            audio_migration_succeeded = MigrateAudioIfNeeded(gameFolder, versions.From, versions.To);

            if (!audio_migration_succeeded)
            {
                Logger.Warning("Audio migration indicated but did not complete; obsolete-file cleanup will be skipped to preserve remaining source files.");
            }

            pending_delete_for_migration = true;
        }

        if (pending_delete_for_migration)
        {
            DeleteFiles(defer: true);
        }
        else
        {
            DeleteFiles();
        }

        Program.SetTitle("Applying patch...");
        if (HasHDiffInputs() && ApplyHDiff())
        {
            patched = true;
        }

        return patched;
    }

    private static void CleanupEmptyDirs(DirectoryInfo gameFolder)
    {
        while (true)
        {
            bool removed = false;

            var dirs = Directory
                .GetDirectories(gameFolder.FullName, "*", SearchOption.AllDirectories)
                .OrderByDescending(x => x.Length)
                .ToList();

            foreach (var dir in dirs)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                        removed = true;
                    }
                }
                catch {}
            }

            if (!removed)
            {
                break;
            }
        }
    }

    private static void CleanupEmptyDirsRoot()
    {
        string root = Directory.GetCurrentDirectory();

        while (true)
        {
            bool removed = false;

            foreach (var dir in Directory.GetDirectories(root))
            {
                string name = Path.GetFileName(dir);

                if (GAME_FOLDERS.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                        removed = true;
                    }
                }
                catch {}
            }

            if (!removed)
            {
                break;
            }
        }
    }

    public static bool CleanupVerificationCaches()
    {
        string root = Directory.GetCurrentDirectory();
        string[] cacheDirectoryNames = ["SDKCaches", "webCaches"];
        var cacheDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool success = true;

        foreach (string directoryName in cacheDirectoryNames)
        {
            string path = Path.Combine(root, directoryName);
            if (Directory.Exists(path))
            {
                cacheDirectories.Add(path);
            }
        }

        var gameFolders = GAME_FOLDERS
            .Select(name => new DirectoryInfo(Path.Combine(root, name)))
            .Where(directory => directory.Exists)
            .ToList();

        var currentDirectory = new DirectoryInfo(root);
        if (GAME_FOLDERS.Contains(currentDirectory.Name, StringComparer.OrdinalIgnoreCase))
        {
            gameFolders.Add(currentDirectory);
        }

        foreach (DirectoryInfo gameFolder in gameFolders)
        {
            try
            {
                foreach (string directory in Directory.GetDirectories(
                    gameFolder.FullName, "*", SearchOption.AllDirectories))
                {
                    if (cacheDirectoryNames.Contains(
                        Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase))
                    {
                        cacheDirectories.Add(directory);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Failed to scan verification cache directories in {gameFolder.FullName}: {ex.Message}");
                success = false;
            }
        }

        foreach (string directory in cacheDirectories.OrderByDescending(path => path.Length))
        {
            if (!TryDeleteDirectory(directory, "verification cache directory"))
            {
                success = false;
            }
        }

        if (!success)
        {
            Logger.Error("Verification cache cleanup did not complete successfully.");
        }

        return success;
    }

    private static bool CleanupAuxFiles(DirectoryInfo gameFolder)
    {
        string root = Directory.GetCurrentDirectory();
        bool success = true;

        string[] exactFiles =
        [
            "deletefiles.txt",
            "hdifffiles.txt",
            "hdiffmap.json"
        ];

        foreach (string fileName in exactFiles)
        {
            string path = Path.Combine(root, fileName);
            if (!File.Exists(path))
            {
                continue;
            }

            if (!TryDeleteFile(path, "cleanup artifact"))
            {
                success = false;
            }
        }

        foreach (string file in Directory.EnumerateFiles(root, "*.hdiff", SearchOption.AllDirectories))
        {
            if (!TryDeleteFile(file, "hdiff artifact"))
            {
                success = false;
            }
        }

        string[] archivePatterns = [ "*.zip", "*.zip.*", "*.rar", "*.rar.*", "*.7z", "*.7z.*", "*.tar.gz" ];

        foreach (string pattern in archivePatterns)
        {
            foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(file);
                if (IsExcluded(info))
                {
                    continue;
                }

                if (!TryDeleteFile(file, "archive artifact"))
                {
                    success = false;
                }
            }
        }

        string[] rootTempPatterns = [ "*.tmp", "*.temp", "*.dmp", "*.bak", "*.aria2__temp" ];

        foreach (string pattern in rootTempPatterns)
        {
            foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(file);
                if (IsExcluded(info))
                {
                    continue;
                }

                if (!TryDeleteFile(file, "temporary artifact"))
                {
                    success = false;
                }
            }
        }

        string[] targets =
        [
            "Logs", "Log", "blob_storage", "ldiff", "launcherDownload", "kr_game_cache",
            "Rp", "Links", ".quality", "quality", "CrashSightLog", "pipe_client", "TQM64", "wesight"
        ];

        foreach (string dir in Directory.GetDirectories(root))
        {
            if (!targets.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryDeleteDirectory(dir, "root cleanup directory"))
            {
                success = false;
            }
        }

        foreach (string dir in Directory.GetDirectories(gameFolder.FullName, "*", SearchOption.AllDirectories))
        {
            if (!targets.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryDeleteDirectory(dir, "game cleanup directory"))
            {
                success = false;
            }
        }

        foreach (string fileName in exactFiles)
        {
            string path = Path.Combine(root, fileName);
            if (File.Exists(path))
            {
                Logger.Error($"Cleanup incomplete: {path}");
                success = false;
            }
        }

        if (Directory.EnumerateFiles(root, "*.hdiff", SearchOption.AllDirectories).Any())
        {
            Logger.Error("Cleanup incomplete: one or more .hdiff files remain.");
            success = false;
        }

        foreach (string pattern in archivePatterns)
        {
            foreach (string file in Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly))
            {
                if (!IsExcluded(new FileInfo(file)))
                {
                    Logger.Error($"Cleanup incomplete: archive artifact remains: {file}");
                    success = false;
                }
            }
        }

        foreach (string dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            if (targets.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase))
            {
                Logger.Error($"Cleanup incomplete: cleanup directory remains: {dir}");
                success = false;
            }
        }

        return success;
    }

    private static bool TryDeleteFile(string path, string reason)
    {
        try
        {
            if (!File.Exists(path))
            {
                return true;
            }

            EnsureWritable(path);
            SetFileTitle("Cleaning", Path.GetFileName(path));
            File.Delete(path);

            if (File.Exists(path))
            {
                Logger.Error($"Failed to delete {reason}: {path}");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to delete {reason} {path}: {ex.Message}");
            return false;
        }
    }

    private static bool TryDeleteDirectory(string path, string reason)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return true;
            }

            SetFileTitle("Deleting directory", Path.GetFileName(path));
            MakeWritableRecursive(path);
            Directory.Delete(path, true);

            if (Directory.Exists(path))
            {
                Logger.Error($"Failed to delete {reason}: {path}");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to delete {reason} {path}: {ex.Message}");
            return false;
        }
    }
}
