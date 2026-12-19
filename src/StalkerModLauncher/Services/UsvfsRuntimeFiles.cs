using System.Diagnostics;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public sealed record UsvfsRuntimeFileStatus(
    string Directory,
    string ControllerDllPath,
    string X64ProxyPath,
    string X86DllPath,
    string X86ProxyPath,
    string X86HostPath)
{
    private string[]? _missingFileNames;
    private string[]? _validationErrors;
    private string? _runtimeVersion;
    private bool _runtimeVersionComputed;

    public IReadOnlyList<string> MissingFileNames =>
        _missingFileNames ??= RuntimeFiles
            .Where(file => !File.Exists(file.Path))
            .Select(file => file.Name)
            .ToArray();

    public IReadOnlyList<string> ValidationErrors => _validationErrors ??= ValidateRuntimeFiles();

    private string[] ValidateRuntimeFiles()
    {
        var errors = new List<string>();
        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in RuntimeFiles)
        {
            var metadata = GetCachedFileMetadata(file.Path, file.IsUpstreamComponent);
            if (metadata is null)
            {
                continue;
            }

            if (metadata.Architecture != file.Architecture)
            {
                errors.Add(LocalizedText.Format(Strings.Usvfs_ArchitectureMismatchFormat, file.Name, FormatArchitecture(file.Architecture), FormatArchitecture(metadata.Architecture)));
            }

            if (!file.IsUpstreamComponent)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(metadata.FileVersion))
            {
                errors.Add(LocalizedText.Format(Strings.Usvfs_FileVersionMissingFormat, file.Name));
            }
            else
            {
                versions.Add(metadata.FileVersion);
            }
        }

        if (versions.Count > 1)
        {
            errors.Add(LocalizedText.Format(Strings.Usvfs_VersionMismatchFormat, string.Join(", ", versions)));
        }

        return errors.ToArray();
    }

    public string? RuntimeVersion
    {
        get
        {
            if (_runtimeVersionComputed)
            {
                return _runtimeVersion;
            }

            _runtimeVersion = IsReady
                ? GetCachedFileMetadata(ControllerDllPath, includeFileVersion: true)?.FileVersion
                : null;
            _runtimeVersionComputed = true;
            return _runtimeVersion;
        }
    }

    private static CachedRuntimeFileMetadata? GetCachedFileMetadata(string path, bool includeFileVersion)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            MetadataCache.TryRemove(path, out _);
            return null;
        }

        var length = info.Length;
        var creationTicks = info.CreationTimeUtc.Ticks;
        var lastWriteTicks = info.LastWriteTimeUtc.Ticks;
        if (MetadataCache.TryGetValue(path, out var cached) &&
            cached.Length == length &&
            cached.CreationTimeUtcTicks == creationTicks &&
            cached.LastWriteTimeUtcTicks == lastWriteTicks &&
            (!includeFileVersion || cached.HasFileVersion))
        {
            return cached;
        }

        var architecture = WindowsExecutableArchitectureDetector.Detect(path);
        var fileVersion = includeFileVersion ? FileVersionInfo.GetVersionInfo(path).FileVersion : null;
        var entry = new CachedRuntimeFileMetadata(
            length,
            creationTicks,
            lastWriteTicks,
            architecture,
            fileVersion,
            HasFileVersion: includeFileVersion);
        if (MetadataCache.Count > 64)
        {
            MetadataCache.Clear();
        }

        MetadataCache[path] = entry;
        return entry;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedRuntimeFileMetadata> MetadataCache =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedRuntimeFileMetadata(
        long Length,
        long CreationTimeUtcTicks,
        long LastWriteTimeUtcTicks,
        WindowsExecutableArchitecture Architecture,
        string? FileVersion,
        bool HasFileVersion);

    public bool IsX64Ready => IsReady;
    public bool IsX86Ready => IsReady;
    public bool IsReady => MissingFileNames.Count == 0 && ValidationErrors.Count == 0;

    public bool IsReadyFor(WindowsExecutableArchitecture architecture) =>
        architecture is WindowsExecutableArchitecture.X86 or WindowsExecutableArchitecture.X64 && IsReady;

    public string MissingFilesMessage(WindowsExecutableArchitecture architecture = WindowsExecutableArchitecture.Unknown)
    {
        if (IsReadyFor(architecture))
        {
            return string.Empty;
        }

        var problems = MissingFileNames
            .Select(name => LocalizedText.Format(Strings.Usvfs_FileMissingFormat, name))
            .Concat(ValidationErrors)
            .ToArray();
        var target = architecture switch
        {
            WindowsExecutableArchitecture.X86 => Strings.Usvfs_TargetX86,
            WindowsExecutableArchitecture.X64 => Strings.Usvfs_TargetX64,
            _ => Strings.Usvfs_TargetSelected
        };
        return LocalizedText.Format(Strings.Usvfs_RuntimeInvalidFormat, target, string.Join(" ", problems), Directory);
    }

    private IReadOnlyList<RuntimeFile> RuntimeFiles =>
    [
        new(UsvfsRuntimeFiles.ControllerDllFileName, ControllerDllPath, WindowsExecutableArchitecture.X64, true),
        new(UsvfsRuntimeFiles.X64ProxyFileName, X64ProxyPath, WindowsExecutableArchitecture.X64, true),
        new(UsvfsRuntimeFiles.X86DllFileName, X86DllPath, WindowsExecutableArchitecture.X86, true),
        new(UsvfsRuntimeFiles.X86ProxyFileName, X86ProxyPath, WindowsExecutableArchitecture.X86, true),
        new(UsvfsRuntimeFiles.X86HostFileName, X86HostPath, WindowsExecutableArchitecture.X86, false)
    ];

    private static string FormatArchitecture(WindowsExecutableArchitecture architecture) =>
        architecture switch
        {
            WindowsExecutableArchitecture.X86 => "x86",
            WindowsExecutableArchitecture.X64 => "x64",
            _ => Strings.Usvfs_ArchitectureUnknown
        };

    private sealed record RuntimeFile(
        string Name,
        string Path,
        WindowsExecutableArchitecture Architecture,
        bool IsUpstreamComponent);
}

public static class UsvfsRuntimeFiles
{
    public const string ControllerDllFileName = "usvfs_x64.dll";
    public const string X64ProxyFileName = "usvfs_proxy_x64.exe";
    public const string X86DllFileName = "usvfs_x86.dll";
    public const string X86ProxyFileName = "usvfs_proxy_x86.exe";
    public const string X86HostFileName = "StalkerModLauncher.UsvfsX86Host.exe";

    public const string DllFileName = ControllerDllFileName;
    public const string ProxyFileName = X64ProxyFileName;

    internal static void RequireVirtualExecutableHost(string hostPath)
    {
        var version = FileVersionInfo.GetVersionInfo(hostPath);
        if (version.InternalName != "CORDON USVFS x86 Host" || version.FileMajorPart != 3)
        {
            throw new InvalidOperationException(LocalizedText.Format(Strings.Usvfs_HostProtocolMismatchFormat, hostPath));
        }
    }

    public static UsvfsRuntimeFileStatus Check(string? directory = null)
    {
        var root = Path.GetFullPath(directory ?? AppContext.BaseDirectory);
        return new UsvfsRuntimeFileStatus(
            root,
            Path.Combine(root, ControllerDllFileName),
            Path.Combine(root, X64ProxyFileName),
            Path.Combine(root, X86DllFileName),
            Path.Combine(root, X86ProxyFileName),
            Path.Combine(root, X86HostFileName));
    }
}
