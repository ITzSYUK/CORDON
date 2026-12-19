using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32.SafeHandles;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public static class FileSystemSafety
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static void EnsureRelativePath(string relativePath, string displayName)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException(LocalizedText.Format(Strings.Safety_PathEmptyFormat, displayName));
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException(LocalizedText.Format(Strings.Safety_PathRelativeFormat, displayName));
        }

        var invalidPathChars = Path.GetInvalidPathChars();
        if (relativePath.Any(invalidPathChars.Contains))
        {
            throw new InvalidOperationException(LocalizedText.Format(Strings.Safety_PathInvalidCharsFormat, displayName));
        }

        var segments = relativePath.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
        {
            throw new InvalidOperationException(LocalizedText.Format(Strings.Safety_PathEscapesFormat, displayName));
        }

        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        foreach (var segment in segments)
        {
            if (segment.EndsWith(' ') ||
                segment.EndsWith('.') ||
                segment.IndexOfAny(invalidFileNameChars) >= 0 ||
                IsReservedDeviceName(segment))
            {
                throw new InvalidOperationException(LocalizedText.Format(Strings.Safety_PathInvalidCharsFormat, displayName));
            }
        }
    }

    internal static bool IsReservedDeviceName(string segment)
    {
        var dotIndex = segment.IndexOf('.');
        var stem = (dotIndex >= 0 ? segment[..dotIndex] : segment).TrimEnd(' ', '.');
        return ReservedDeviceNames.Contains(stem);
    }

    internal static string NormalizeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path.Contains(Path.AltDirectorySeparatorChar)
            ? path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            : path;
        return normalized.Length > 0 && normalized[0] == Path.DirectorySeparatorChar
            ? normalized.TrimStart(Path.DirectorySeparatorChar)
            : normalized;
    }

    public static string ResolvePathInside(string rootPath, string relativePath, string displayName)
    {
        EnsureRelativePath(relativePath, displayName);

        var fullRoot = Path.GetFullPath(rootPath);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!IsDirectoryInside(fullPath, fullRoot))
        {
            throw new InvalidOperationException(LocalizedText.Format(Strings.Safety_PathInsideFormat, displayName, fullRoot));
        }

        return fullPath;
    }

    public static void EnsureDirectoryInside(string childPath, string rootPath)
    {
        if (!IsDirectoryInside(childPath, rootPath))
        {
            throw new InvalidOperationException(LocalizedText.Format(
                Strings.Error_OutsideManagedWorkspaceFormat,
                Path.GetFullPath(childPath)));
        }
    }

    public static bool IsDirectoryInside(string childPath, string rootPath)
    {
        var fullChild = Path.GetFullPath(childPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return fullChild.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) ||
               fullChild.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSameDirectory(string leftPath, string rightPath)
    {
        var fullLeft = Path.GetFullPath(leftPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullRight = Path.GetFullPath(rightPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return fullLeft.Equals(fullRight, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsFileSystemRoot(string directoryPath)
    {
        var fullPath = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(Path.GetFullPath(directoryPath))?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return !string.IsNullOrWhiteSpace(root) && fullPath.Equals(root, StringComparison.OrdinalIgnoreCase);
    }

    public static void DeleteDirectoryContents(string directoryPath, string allowedRoot)
    {
        EnsureDirectoryInside(directoryPath, allowedRoot);
        EnsureNoDirectoryLinks(directoryPath);

        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        // Never change attributes here: workspace files can be hard links to original game files,
        // and NTFS attributes are shared by every hard link to the same file.
        AnomalyAppDataAlias.Detach(directoryPath);
        AnomalyAppDataAlias.Detach(Path.Combine(directoryPath, "current"));
        AnomalyAppDataAlias.Detach(Path.Combine(directoryPath, ".usvfs-bootstrap"));
        Directory.Delete(directoryPath, recursive: true);
    }

    public static string SanitizeName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var sanitized = new string(chars).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(sanitized) ? "Profile" : sanitized;
    }

    internal const uint IoReparseTagMountPoint = 0xA0000003;
    internal const uint IoReparseTagSymlink = 0xA000000C;

    internal static void EnsureNoDirectoryLinks(string path)
    {
        if (WorkspaceBuilder.HasDirectoryLinks(path))
            throw new InvalidOperationException(LocalizedText.Format(Strings.Safety_DirectoryLinkForbiddenFormat, path));
    }

    internal static bool IsReparsePoint(string path) => IsLinkReparsePoint(path);

    internal static bool IsLinkReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (IsFileSystemRoot(normalized))
            {
                return false;
            }

            var attributes = File.GetAttributes(normalized);
            if ((attributes & FileAttributes.ReparsePoint) == 0)
            {
                return false;
            }

            return !TryGetReparseTag(normalized, out var reparseTag) || IsLinkReparseTag(reparseTag);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal static bool IsLinkReparseTag(uint reparseTag) =>
        reparseTag == IoReparseTagMountPoint || reparseTag == IoReparseTagSymlink;

    internal static string ToWin32LongPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return path;
        }

        var fullPath = Path.GetFullPath(path);
        if (fullPath.Length < 248)
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }

    private static bool TryGetReparseTag(string path, out uint reparseTag)
    {
        reparseTag = 0;
        using var handle = FindFirstFileW(ToWin32LongPath(path), out var findData);
        if (handle.IsInvalid)
        {
            return false;
        }

        reparseTag = findData.Reserved0;
        return true;
    }

    internal static void ClearReadOnlyAttributesInDirectory(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directoryPath, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        }))
        {
            try
            {
                if (!IsLinkReparsePoint(file) &&
                    (!TryGetFileIdentity(file, out var identity) || identity.NumberOfLinks <= 1))
                {
                    ClearReadOnlyAttribute(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal static void ClearReadOnlyAttribute(string filePath)
    {
        var attributes = File.GetAttributes(filePath);
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            File.SetAttributes(filePath, attributes & ~FileAttributes.ReadOnly);
        }
    }

    internal static void DeleteFileSafely(string filePath)
    {
        if (!Path.Exists(filePath))
        {
            return;
        }

        if (TryDeletePosixIgnoreReadOnly(filePath))
        {
            return;
        }

        // Fall back carefully on filesystems without FileDispositionInfoEx:
        // never strip ReadOnly on symlinks or files shared across hard links.
        if (!IsReparsePoint(filePath) &&
            (!TryGetFileIdentity(filePath, out var identity) || identity.NumberOfLinks <= 1))
        {
            ClearReadOnlyAttribute(filePath);
        }

        File.Delete(filePath);
    }

    internal static void PrepareOverwriteTarget(string destinationFile)
    {
        if (!Path.Exists(destinationFile))
        {
            return;
        }

        if (IsReparsePoint(destinationFile) ||
            (TryGetFileIdentity(destinationFile, out var identity) && identity.NumberOfLinks > 1))
        {
            DeleteFileSafely(destinationFile);
            return;
        }

        ClearReadOnlyAttribute(destinationFile);
    }

    internal static bool TryGetFileIdentity(string filePath, out FileIdentity identity)
    {
        const uint readAttributes = 0x0080;
        const uint shareAll = 7;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;

        identity = default;
        using var handle = CreateFile(
            ToWin32LongPath(filePath),
            readAttributes,
            shareAll,
            IntPtr.Zero,
            openExisting,
            openReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
        {
            return false;
        }

        var fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        identity = new FileIdentity(info.VolumeSerialNumber, fileIndex, info.NumberOfLinks);
        return true;
    }

    internal static bool TryDeletePosixIgnoreReadOnly(string filePath)
    {
        const uint deleteAccess = 0x00010000;
        const uint shareAll = 7;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        const int fileDispositionInfoEx = 21;
        const uint deletePosixIgnoreReadOnly = 0x1 | 0x2 | 0x10;

        using var handle = CreateFile(
            ToWin32LongPath(filePath),
            deleteAccess,
            shareAll,
            IntPtr.Zero,
            openExisting,
            openReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return false;
        }

        var flags = deletePosixIgnoreReadOnly;
        return SetFileInformationByHandle(handle, fileDispositionInfoEx, ref flags, sizeof(uint));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string name,
        uint access,
        uint share,
        IntPtr security,
        uint creation,
        uint flags,
        IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle handle,
        int informationClass,
        ref uint flags,
        uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle handle,
        out ByHandleFileInformation fileInformation);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFindHandle FindFirstFileW(
        string fileName,
        out Win32FindData findFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr findHandle);

    internal readonly record struct FileIdentity(uint VolumeSerialNumber, ulong FileIndex, uint NumberOfLinks);

    private sealed class SafeFindHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeFindHandle() : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindData
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string AlternateFileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
