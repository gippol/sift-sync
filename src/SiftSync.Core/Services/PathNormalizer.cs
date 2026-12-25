namespace SiftSync.Core.Services;

public static class PathNormalizer
{
    private static readonly char[] InvalidSegmentChars = Path.GetInvalidFileNameChars();

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string NormalizeRelativePath(string path)
    {
        return TryNormalizeSafeRelativePath(path, out var normalized) ? normalized : string.Empty;
    }

    /// <summary>
    /// Normalizes a relative path using forward slashes and rejects traversal (".."),
    /// NTFS ADS (":"), reserved device names, and invalid filename characters.
    /// Returns "." for the root marker.
    /// </summary>
    public static bool TryNormalizeSafeRelativePath(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var raw = path.Trim().Replace('\\', '/');
        while (raw.StartsWith("./", StringComparison.Ordinal))
        {
            raw = raw[2..];
        }

        raw = raw.Trim('/');

        if (raw == ".")
        {
            normalized = ".";
            return true;
        }

        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        var segments = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == ".." ||
                segment.Contains(':') ||
                segment.IndexOfAny(InvalidSegmentChars) >= 0 ||
                IsReservedDeviceName(segment))
            {
                return false;
            }

            cleanSegments.Add(segment);
        }

        if (cleanSegments.Count == 0)
        {
            return false;
        }

        normalized = string.Join('/', cleanSegments);
        return true;
    }

    public static bool TryCombineUnderRoot(string rootDir, string relativePath, out string combinedFullPath)
    {
        combinedFullPath = string.Empty;

        if (!TryNormalizeFullPath(rootDir, out var normRoot, out _))
        {
            return false;
        }

        if (!TryNormalizeSafeRelativePath(relativePath, out var normRel) || normRel == ".")
        {
            return false;
        }

        var candidate = Path.Combine(normRoot, normRel.Replace('/', Path.DirectorySeparatorChar));
        if (!TryNormalizeFullPath(candidate, out var normCandidate, out _))
        {
            return false;
        }

        if (!IsSubPathOf(normCandidate, normRoot))
        {
            return false;
        }

        combinedFullPath = normCandidate;
        return true;
    }

    public static bool TryNormalizeFullPath(string? path, out string normalizedFullPath, out string? error)
    {
        normalizedFullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "パスが空です。";
            return false;
        }

        var trimmed = path.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            error = "パスに使用できない文字が含まれています。";
            return false;
        }

        // Reject wildcard characters in folder paths
        if (trimmed.Contains('*') || trimmed.Contains('?'))
        {
            error = "フォルダパスにワイルドカード (* や ?) は指定できません。";
            return false;
        }

        // Security: explicitly block UNC paths (\\server\share -> NTLM leak risk)
        // and Windows device / extended-length prefixes (\\?\, \\.\ -> protection bypass risk)
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "ネットワークパス (UNC) やデバイスパス (\\\\?\\ 等) は安全のため指定できません。ローカルドライブの絶対パスを指定してください。";
            return false;
        }

        // Require local drive-letter absolute path (e.g. "C:\..." or "D:/...")
        if (trimmed.Length < 3 ||
            !char.IsAsciiLetter(trimmed[0]) ||
            trimmed[1] != ':' ||
            (trimmed[2] != '\\' && trimmed[2] != '/'))
        {
            error = "ドライブ文字から始まる絶対パス（例: C:\\Projects\\App）を指定してください。";
            return false;
        }

        // Reject NTFS Alternate Data Streams (any colon after drive specifier)
        if (trimmed.IndexOf(':', 2) >= 0)
        {
            error = "パスに不正なコロン (:) が含まれています。";
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
            {
                error = "ドライブ文字から始まる絶対パスを指定してください。";
                return false;
            }

            var full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.IndexOf(':', 2) >= 0)
            {
                error = "無効なパス形式です。";
                return false;
            }

            var root = Path.GetPathRoot(full) ?? string.Empty;

            // Validate path segments after drive root against reserved device names
            var remainder = full.Length > root.Length ? full[root.Length..] : string.Empty;
            if (!string.IsNullOrEmpty(remainder))
            {
                var segments = remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                foreach (var seg in segments)
                {
                    if (IsReservedDeviceName(seg))
                    {
                        error = $"Windows 予約デバイス名（{seg}）はパスに使用できません。";
                        return false;
                    }
                }
            }

            // Preserve trailing separator for drive roots (e.g. "C:\") so we never turn "C:\" into "C:"
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                normalizedFullPath = full;
            }
            else
            {
                normalizedFullPath = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"無効なパス形式です: {ex.Message}";
            return false;
        }
    }

    public static string NormalizeFullPath(string path)
    {
        if (TryNormalizeFullPath(path, out var normalized, out var error))
        {
            return normalized;
        }

        throw new ArgumentException(error ?? "無効なパス形式です。", nameof(path));
    }

    public static bool IsSamePath(string pathA, string pathB)
    {
        if (!TryNormalizeFullPath(pathA, out var fullA, out _) ||
            !TryNormalizeFullPath(pathB, out var fullB, out _))
        {
            return false;
        }

        return string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if <paramref name="candidateChild"/> is strictly inside <paramref name="parentDir"/>.
    /// </summary>
    public static bool IsSubPathOf(string candidateChild, string parentDir)
    {
        if (!TryNormalizeFullPath(candidateChild, out var fullChild, out _) ||
            !TryNormalizeFullPath(parentDir, out var fullParent, out _))
        {
            return false;
        }

        if (string.Equals(fullChild, fullParent, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var prefix = fullParent.EndsWith(Path.DirectorySeparatorChar)
            ? fullParent
            : fullParent + Path.DirectorySeparatorChar;

        return fullChild.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks whether a target path is a drive root, critical OS/Startup directory,
    /// SiftSync's own config directory, or a sensitive user profile folder
    /// that must never be written to (to prevent catastrophic deletion, overwrite, or RCE).
    /// </summary>
    public static bool IsProtectedSystemOrRootPath(string fullPath, out string? reason, string targetLabel = "同期先")
    {
        reason = null;
        if (!TryNormalizeFullPath(fullPath, out var normalized, out _))
        {
            reason = "無効なパスです。";
            return true;
        }

        var root = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(root) && string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"ドライブのルートフォルダ自体は{targetLabel}に指定できません。専用サブフォルダを指定してください。";
            return true;
        }

        var protectedFolders = new (Environment.SpecialFolder Folder, string Label, bool BlockDescendants)[]
        {
            (Environment.SpecialFolder.Windows, "Windows システムフォルダ", true),
            (Environment.SpecialFolder.System, "System32 フォルダ", true),
            (Environment.SpecialFolder.SystemX86, "SysWOW64 フォルダ", true),
            (Environment.SpecialFolder.ProgramFiles, "Program Files フォルダ", true),
            (Environment.SpecialFolder.ProgramFilesX86, "Program Files (x86) フォルダ", true),
            (Environment.SpecialFolder.CommonProgramFiles, "Common Program Files フォルダ", true),
            (Environment.SpecialFolder.CommonProgramFilesX86, "Common Program Files (x86) フォルダ", true),
            (Environment.SpecialFolder.Startup, "スタートアップフォルダ", true),
            (Environment.SpecialFolder.CommonStartup, "共通スタートアップフォルダ", true),
            (Environment.SpecialFolder.StartMenu, "スタートメニューフォルダ", true),
            (Environment.SpecialFolder.CommonStartMenu, "共通スタートメニューフォルダ", true),
            (Environment.SpecialFolder.CommonApplicationData, "ProgramData フォルダ", false),
            (Environment.SpecialFolder.UserProfile, "ユーザーホームフォルダ直下", false),
            (Environment.SpecialFolder.DesktopDirectory, "デスクトップ直下", false),
            (Environment.SpecialFolder.MyDocuments, "ドキュメント直下", false),
            (Environment.SpecialFolder.ApplicationData, "AppData\\Roaming 直下", false),
            (Environment.SpecialFolder.LocalApplicationData, "AppData\\Local 直下", false)
        };

        foreach (var (folder, label, blockDescendants) in protectedFolders)
        {
            var specialPath = Environment.GetFolderPath(folder);
            if (string.IsNullOrWhiteSpace(specialPath)) continue;
            if (!TryNormalizeFullPath(specialPath, out var normSpecial, out _)) continue;

            if (string.Equals(normalized, normSpecial, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"安全のため「{label}」は{targetLabel}に指定できません。専用のサブフォルダを指定してください。";
                return true;
            }

            if (blockDescendants && IsSubPathOf(normalized, normSpecial))
            {
                reason = $"安全のため「{label}」配下は{targetLabel}に指定できません。";
                return true;
            }
        }

        // Protect SiftSync's own settings directory
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData) &&
            TryNormalizeFullPath(Path.Combine(appData, "SiftSync"), out var selfConfigDir, out _))
        {
            if (string.Equals(normalized, selfConfigDir, StringComparison.OrdinalIgnoreCase) ||
                IsSubPathOf(normalized, selfConfigDir))
            {
                reason = $"安全のため SiftSync 自身の設定保存フォルダは{targetLabel}に指定できません。";
                return true;
            }
        }

        // Protect sensitive credential folders under UserProfile (.ssh, .aws, .gnupg, .kube, .azure)
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string[] sensitiveDotDirs = [".ssh", ".aws", ".gnupg", ".kube", ".azure"];
            foreach (var dotDir in sensitiveDotDirs)
            {
                if (TryNormalizeFullPath(Path.Combine(userProfile, dotDir), out var sensitivePath, out _) &&
                    (string.Equals(normalized, sensitivePath, StringComparison.OrdinalIgnoreCase) ||
                     IsSubPathOf(normalized, sensitivePath)))
                {
                    reason = $"安全のため認証情報フォルダ（{dotDir}）は{targetLabel}に指定できません。";
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsSameOrDescendantRelative(string candidatePath, string ancestorPath)
    {
        var candidate = NormalizeRelativePath(candidatePath);
        var ancestor = NormalizeRelativePath(ancestorPath);

        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(ancestor))
        {
            return false;
        }

        if (ancestor == ".")
        {
            return true;
        }

        if (string.Equals(candidate, ancestor, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return candidate.StartsWith(ancestor + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Verifies that no existing path element from <paramref name="fullPath"/> up to (excluding) the drive root
    /// is a symbolic link or junction point. Fails closed on attribute read errors.
    /// </summary>
    public static bool HasReparsePointInPathOrAncestors(string fullPath)
    {
        if (!TryNormalizeFullPath(fullPath, out var normalized, out _))
        {
            return true;
        }

        var root = Path.GetPathRoot(normalized) ?? string.Empty;
        var current = normalized;

        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            if (Directory.Exists(current) || File.Exists(current))
            {
                try
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Fail closed when attributes cannot be verified
                    return true;
                }
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = parent;
        }

        return false;
    }

    /// <summary>
    /// Resolves the final real target path of an existing directory (or of its deepest existing ancestor
    /// combined with the remaining non-existent tail) so symlink/junction aliases can be compared reliably.
    /// </summary>
    public static bool TryResolveRealPath(string fullPath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!TryNormalizeFullPath(fullPath, out var normalized, out _))
        {
            return false;
        }

        var root = Path.GetPathRoot(normalized) ?? string.Empty;
        var tailSegments = new Stack<string>();
        var current = normalized;

        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, root, StringComparison.OrdinalIgnoreCase) &&
               !Directory.Exists(current) &&
               !File.Exists(current))
        {
            var leaf = Path.GetFileName(current);
            if (!string.IsNullOrEmpty(leaf))
            {
                tailSegments.Push(leaf);
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = parent;
        }

        var baseResolved = current;
        try
        {
            if (Directory.Exists(current))
            {
                var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null && TryNormalizeFullPath(target.FullName, out var normTarget, out _))
                {
                    baseResolved = normTarget;
                }
            }
            else if (File.Exists(current))
            {
                var target = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null && TryNormalizeFullPath(target.FullName, out var normTarget, out _))
                {
                    baseResolved = normTarget;
                }
            }
        }
        catch
        {
            return false;
        }

        var combined = baseResolved;
        while (tailSegments.Count > 0)
        {
            combined = Path.Combine(combined, tailSegments.Pop());
        }

        return TryNormalizeFullPath(combined, out resolvedPath, out _);
    }

    /// <summary>
    /// Verifies that no directory component strictly between <paramref name="rootDir"/> and <paramref name="targetPath"/>
    /// is a symbolic link or junction point. Fails closed on errors.
    /// </summary>
    public static bool HasReparsePointInRelativeAncestors(string rootDir, string targetPath)
    {
        if (!TryNormalizeFullPath(rootDir, out var normRoot, out _) ||
            !TryNormalizeFullPath(targetPath, out var normTarget, out _))
        {
            return true;
        }

        if (!IsSubPathOf(normTarget, normRoot))
        {
            return true;
        }

        var current = Path.GetDirectoryName(normTarget);
        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, normRoot, StringComparison.OrdinalIgnoreCase) &&
               IsSubPathOf(current, normRoot))
        {
            if (Directory.Exists(current))
            {
                try
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                }
                catch
                {
                    return true;
                }
            }

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = parent;
        }

        return false;
    }

    private static bool IsReservedDeviceName(string segment)
    {
        var trimmed = segment.TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        var dotIndex = trimmed.IndexOf('.');
        var baseName = dotIndex >= 0 ? trimmed[..dotIndex] : trimmed;
        return ReservedWindowsDeviceNames.Contains(baseName);
    }
}
