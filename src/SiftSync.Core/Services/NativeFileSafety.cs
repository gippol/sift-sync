using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SiftSync.Core.Services;

/// <summary>
/// Win32 handle-based filesystem safety primitives that resolve canonical paths
/// (including ancestor symlinks, junctions, 8.3 short names, and subst drives),
/// detect NTFS hard links, and modify attributes without following reparse points.
/// </summary>
internal static class NativeFileSafety
{
    private const uint FILE_READ_ATTRIBUTES = 0x00000080;
    private const uint FILE_WRITE_ATTRIBUTES = 0x00000100;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_NAME_NORMALIZED = 0x0;
    private const uint VOLUME_NAME_DOS = 0x0;

    private const uint FILE_ATTRIBUTE_READONLY = 0x00000001;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_DEVICE = 0x00000040;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;

    private const int FileBasicInfo = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_BASIC_INFO
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle hFile,
        char[] lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        ref FILE_BASIC_INFO fileInformation,
        uint dwBufferSize);

    /// <summary>
    /// Resolves an existing file or directory path to its canonical local DOS path via
    /// GetFinalPathNameByHandleW. Expands 8.3 short names, subst drives, mount points,
    /// and all intermediate/final symlinks and junctions. Fails closed on UNC or device targets.
    /// </summary>
    public static bool TryGetFinalLocalPath(string existingPath, out string canonicalLocalPath)
    {
        canonicalLocalPath = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var handle = CreateFileW(
            existingPath,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return false;
        }

        return TryGetFinalLocalPathFromHandle(handle, out canonicalLocalPath);
    }

    /// <summary>
    /// Resolves an already-opened SafeFileHandle to its canonical local DOS path.
    /// Fails closed on UNC shares (\\?\UNC\), Volume GUIDs, or non-local paths.
    /// </summary>
    public static bool TryGetFinalLocalPathFromHandle(SafeFileHandle handle, out string canonicalLocalPath)
    {
        canonicalLocalPath = string.Empty;
        if (!OperatingSystem.IsWindows() || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        var buffer = new char[512];
        var len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
        if (len == 0)
        {
            return false;
        }

        if (len >= buffer.Length)
        {
            buffer = new char[len + 1];
            len = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
            if (len == 0 || len >= buffer.Length)
            {
                return false;
            }
        }

        var raw = new string(buffer, 0, (int)len);

        // Fail closed on UNC paths (\\?\UNC\server\share)
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Strip extended-length prefix ONLY for local drive-letter paths (\\?\C:\...)
        if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var stripped = raw[4..];
            if (stripped.Length >= 3 &&
                char.IsAsciiLetter(stripped[0]) &&
                stripped[1] == ':' &&
                stripped[2] == '\\')
            {
                raw = stripped;
            }
            else
            {
                // Volume GUID or device namespace: fail closed
                return false;
            }
        }

        return PathNormalizer.TryNormalizeFullPath(raw, out canonicalLocalPath, out _);
    }

    /// <summary>
    /// Verifies an already-opened read file handle to mitigate path-based TOCTOU races
    /// and NTFS hard-link smuggling: confirms the opened file is a regular file with
    /// a single link (no hard links), not a reparse point, and whose canonical real path
    /// is strictly inside <paramref name="canonicalRootDir"/> (or equal to <paramref name="exactExpectedPath"/>).
    /// </summary>
    public static void VerifySafeReadHandle(
        SafeFileHandle handle,
        string? canonicalRootDir,
        string label,
        string? exactExpectedCanonicalPath = null,
        bool allowHardLinks = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (!GetFileInformationByHandle(handle, out var info))
        {
            throw new UnauthorizedAccessException($"{label}ファイル情報の検証に失敗したためブロックしました。");
        }

        if ((info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE)) != 0)
        {
            throw new UnauthorizedAccessException($"{label}がシンボリックリンクまたは特殊ファイルのためブロックしました。");
        }

        if (!allowHardLinks && info.nNumberOfLinks > 1)
        {
            throw new UnauthorizedAccessException($"{label}がハードリンク（複数リンクを持つファイル）のためセキュリティ保護によりブロックしました。");
        }

        if (!TryGetFinalLocalPathFromHandle(handle, out var actualPath))
        {
            throw new UnauthorizedAccessException($"{label}の実体パス検証に失敗したためブロックしました。");
        }

        if (!string.IsNullOrEmpty(exactExpectedCanonicalPath))
        {
            if (!PathNormalizer.IsSamePath(actualPath, exactExpectedCanonicalPath))
            {
                throw new UnauthorizedAccessException($"{label}の実体パスが期待値と一致しないためブロックしました。");
            }
        }
        else if (!string.IsNullOrEmpty(canonicalRootDir))
        {
            if (!PathNormalizer.IsSubPathOf(actualPath, canonicalRootDir))
            {
                throw new UnauthorizedAccessException($"{label}の実体パスが許可されたフォルダ外を指しているためブロックしました。");
            }
        }
    }

    /// <summary>
    /// Verifies an already-opened newly created temporary write handle is strictly inside
    /// <paramref name="canonicalWriteRoot"/> and is a normal non-reparse file.
    /// </summary>
    public static void VerifySafeWriteHandle(SafeFileHandle handle, string canonicalWriteRoot, string label)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (!GetFileInformationByHandle(handle, out var info))
        {
            throw new UnauthorizedAccessException($"{label}一時ファイルの検証に失敗したためブロックしました。");
        }

        if ((info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE)) != 0)
        {
            throw new UnauthorizedAccessException($"{label}一時ファイルが不正な属性のためブロックしました。");
        }

        if (!TryGetFinalLocalPathFromHandle(handle, out var actualPath) ||
            !PathNormalizer.IsSubPathOf(actualPath, canonicalWriteRoot))
        {
            throw new UnauthorizedAccessException($"{label}一時ファイルが許可されたフォルダ外に作成されたためブロックしました。");
        }
    }

    /// <summary>
    /// Checks whether a file has multiple NTFS hard links (nNumberOfLinks > 1) without following symlinks.
    /// Fails closed (returns true) if attributes cannot be read.
    /// </summary>
    public static bool IsHardLinkedOrUnsafeFile(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var handle = CreateFileW(
            filePath,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            return true;
        }

        if (!GetFileInformationByHandle(handle, out var info))
        {
            return true;
        }

        if ((info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE)) != 0)
        {
            return true;
        }

        return info.nNumberOfLinks > 1;
    }

    /// <summary>
    /// Safely verifies an existing destination file (opening with FILE_FLAG_OPEN_REPARSE_POINT
    /// so symlinks are NEVER followed) and clears its ReadOnly attribute via handle if needed.
    /// Refuses reparse points, directories, external paths, and hard-linked files.
    /// </summary>
    public static void VerifyAndClearReadOnlyByHandleIfExists(
        string canonicalWriteRoot,
        string targetPath,
        string label)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (File.Exists(targetPath))
            {
                var attrs = File.GetAttributes(targetPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException($"{label}ファイルがシンボリックリンクのため操作をブロックしました。");
                }
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(targetPath, attrs & ~FileAttributes.ReadOnly);
                }
            }
            return;
        }

        // First open with FILE_READ_ATTRIBUTES | FILE_FLAG_OPEN_REPARSE_POINT so we don't fail
        // on files where only read-attributes is needed and never follow a file symlink.
        using var readHandle = CreateFileW(
            targetPath,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (readHandle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            // ERROR_FILE_NOT_FOUND (2) or ERROR_PATH_NOT_FOUND (3): target does not exist yet
            if (err is 2 or 3)
            {
                return;
            }

            throw new UnauthorizedAccessException($"{label}ファイルの属性確認に失敗しました (Win32Error={err})。");
        }

        if (!GetFileInformationByHandle(readHandle, out var info))
        {
            throw new UnauthorizedAccessException($"{label}ファイル情報の取得に失敗したため操作をブロックしました。");
        }

        if ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            throw new UnauthorizedAccessException($"{label}ファイルがシンボリックリンクのため操作をブロックしました。");
        }

        if ((info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE)) != 0)
        {
            throw new UnauthorizedAccessException($"{label}に同名フォルダまたは特殊ファイルが存在するため操作をブロックしました。");
        }

        if (!TryGetFinalLocalPathFromHandle(readHandle, out var actualPath) ||
            !PathNormalizer.IsSubPathOf(actualPath, canonicalWriteRoot))
        {
            throw new UnauthorizedAccessException($"{label}の実体パスが許可されたフォルダ外を指しているため操作をブロックしました。");
        }

        if ((info.dwFileAttributes & FILE_ATTRIBUTE_READONLY) == 0)
        {
            return;
        }

        if (info.nNumberOfLinks > 1)
        {
            throw new UnauthorizedAccessException($"{label}の読み取り専用ファイルがハードリンクのため属性変更をブロックしました。");
        }

        using var writeHandle = CreateFileW(
            targetPath,
            FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (writeHandle.IsInvalid)
        {
            throw new UnauthorizedAccessException($"{label}ファイルの読み取り専用属性を解除できませんでした。");
        }

        if (!GetFileInformationByHandle(writeHandle, out var writeInfo) ||
            (writeInfo.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_DEVICE)) != 0 ||
            writeInfo.nNumberOfLinks > 1 ||
            !TryGetFinalLocalPathFromHandle(writeHandle, out var writeActualPath) ||
            !PathNormalizer.IsSubPathOf(writeActualPath, canonicalWriteRoot))
        {
            throw new UnauthorizedAccessException($"{label}ファイルの再検証に失敗したため属性変更をブロックしました。");
        }

        var newAttrs = writeInfo.dwFileAttributes & ~FILE_ATTRIBUTE_READONLY;
        if (newAttrs == 0)
        {
            newAttrs = FILE_ATTRIBUTE_NORMAL;
        }

        var basicInfo = new FILE_BASIC_INFO
        {
            FileAttributes = newAttrs
        };

        if (!SetFileInformationByHandle(writeHandle, FileBasicInfo, ref basicInfo, (uint)Marshal.SizeOf<FILE_BASIC_INFO>()))
        {
            throw new UnauthorizedAccessException($"{label}ファイルの読み取り専用属性の解除に失敗しました。");
        }
    }
}
