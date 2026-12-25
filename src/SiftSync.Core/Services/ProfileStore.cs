using System.Text.Json;
using SiftSync.Core.Models;

namespace SiftSync.Core.Services;

public sealed class ProfileStore
{
    private const long MaxSettingsFileBytes = 10 * 1024 * 1024;
    private const int MaxProfiles = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _ioLock = new();

    public string SettingsFilePath { get; }

    public ProfileStore(string? customSettingsFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customSettingsFilePath))
        {
            SettingsFilePath = customSettingsFilePath;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            SettingsFilePath = Path.Combine(appData, "SiftSync", "settings.json");
        }
    }

    public AppSettings Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(SettingsFilePath))
            {
                return new AppSettings();
            }

            try
            {
                var dir = Path.GetDirectoryName(SettingsFilePath);
                if (!string.IsNullOrEmpty(dir) && PathNormalizer.HasReparsePointInPathOrAncestors(dir))
                {
                    return new AppSettings();
                }

                var info = new FileInfo(SettingsFilePath);
                if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0 ||
                    info.Length > MaxSettingsFileBytes)
                {
                    return new AppSettings();
                }

                string? canonicalDir = null;
                if (!string.IsNullOrEmpty(dir) && PathNormalizer.TryResolveRealPath(dir, out var resolvedDir))
                {
                    canonicalDir = resolvedDir;
                }

                using var stream = new FileStream(
                    SettingsFilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 16384);

                NativeFileSafety.VerifySafeReadHandle(stream.SafeFileHandle, canonicalDir, "設定ファイル");

                using var ms = new MemoryStream();
                var buffer = new byte[16384];
                long totalRead = 0;
                int bytesRead;
                while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalRead += bytesRead;
                    if (totalRead > MaxSettingsFileBytes)
                    {
                        return new AppSettings();
                    }
                    ms.Write(buffer, 0, bytesRead);
                }

                ms.Position = 0;
                var settings = JsonSerializer.Deserialize<AppSettings>(ms, JsonOptions);
                return Sanitize(settings ?? new AppSettings());
            }
            catch
            {
                TryBackupCorruptedSettingsFile();
                return new AppSettings();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_ioLock)
        {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                if (PathNormalizer.HasReparsePointInPathOrAncestors(dir))
                {
                    throw new UnauthorizedAccessException("設定フォルダにシンボリックリンクが検出されたため保存をブロックしました。");
                }

                Directory.CreateDirectory(dir);
            }

            if (File.Exists(SettingsFilePath) &&
                (File.GetAttributes(SettingsFilePath) & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException("設定ファイルがシンボリックリンクのため保存をブロックしました。");
            }

            var tempPath = $"{SettingsFilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                string? canonicalDir = null;
                if (!string.IsNullOrEmpty(dir) && PathNormalizer.TryResolveRealPath(dir, out var resolvedDir))
                {
                    canonicalDir = resolvedDir;
                }

                var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);
                using (var tempStream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 16384))
                {
                    if (!string.IsNullOrEmpty(canonicalDir))
                    {
                        NativeFileSafety.VerifySafeWriteHandle(tempStream.SafeFileHandle, canonicalDir, "設定ファイル");
                    }

                    tempStream.Write(jsonBytes, 0, jsonBytes.Length);
                    tempStream.Flush();
                }

                if (File.Exists(SettingsFilePath) &&
                    (File.GetAttributes(SettingsFilePath) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException("設定ファイルがシンボリックリンクに置換されたため保存をブロックしました。");
                }

                File.Move(tempPath, SettingsFilePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup
                }
                throw;
            }
        }
    }

    private void TryBackupCorruptedSettingsFile()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return;
            }

            var info = new FileInfo(SettingsFilePath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxSettingsFileBytes)
            {
                return;
            }

            var backupPath = $"{SettingsFilePath}.corrupt.{DateTime.Now:yyyyMMddHHmmss}.bak";
            File.Copy(SettingsFilePath, backupPath, overwrite: false);
        }
        catch
        {
            // Best-effort backup
        }
    }

    private static AppSettings Sanitize(AppSettings settings)
    {
        settings.Profiles ??= new List<SyncProfile>();
        settings.Profiles.RemoveAll(p => p is null);
        if (settings.Profiles.Count > MaxProfiles)
        {
            settings.Profiles = settings.Profiles.Take(MaxProfiles).ToList();
        }

        var seenIds = new HashSet<Guid>();

        foreach (var profile in settings.Profiles)
        {
            if (profile.Id == Guid.Empty || !seenIds.Add(profile.Id))
            {
                profile.Id = Guid.NewGuid();
                seenIds.Add(profile.Id);
            }

            profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? "プロファイル" : profile.Name.Trim();
            profile.SourcePath ??= string.Empty;
            profile.DestinationPath ??= string.Empty;

            profile.IncludedPaths = SanitizeRelativePathList(profile.IncludedPaths);
            profile.ExcludedPaths = SanitizeRelativePathList(profile.ExcludedPaths);

            if (profile.ExcludePatterns is null)
            {
                profile.ExcludePatterns = SyncProfile.CreateDefaultExcludePatterns();
            }
            else
            {
                profile.ExcludePatterns = profile.ExcludePatterns
                    .Where(p => ExclusionMatcher.ValidateUserPattern(p, out _))
                    .Select(p => p.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(ExclusionMatcher.MaxRulesPerScope)
                    .ToList();
            }
        }

        if (settings.SelectedProfileId.HasValue && !seenIds.Contains(settings.SelectedProfileId.Value))
        {
            settings.SelectedProfileId = null;
        }

        return settings;
    }

    private static List<string> SanitizeRelativePathList(List<string>? paths)
    {
        if (paths is null)
        {
            return new List<string>();
        }

        var sanitized = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in paths)
        {
            if (PathNormalizer.TryNormalizeSafeRelativePath(raw, out var norm) && seen.Add(norm))
            {
                sanitized.Add(norm);
            }
        }

        return sanitized;
    }
}
