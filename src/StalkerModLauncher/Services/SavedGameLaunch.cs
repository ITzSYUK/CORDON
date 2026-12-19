using System.Text;
using System.Text.RegularExpressions;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class SavedGameLaunch
{
    private static readonly Regex StartupCommand = new(@"(?:^|\s)-(?:start|load)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SavModeArguments = new(@"(?:^|\s)-(?:shoc|soc|cs)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ScopModeArguments = new(@"(?:^|\s)-(?:cop|unlock_game_mode)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] PreferredTomlSections = ["launcher", "launch", "settings", "engine", "game"];

    public static string GetSaveName(SavedGameCatalog catalog, string filePath)
    {
        if (catalog.Extension is null)
            throw new InvalidOperationException(Strings.Saves_UseGameMenu);

        if (!catalog.Extension.Equals(Path.GetExtension(filePath), StringComparison.OrdinalIgnoreCase) || !catalog.Contains(filePath))
            throw new FileNotFoundException(Strings.Saves_FileUnavailable);

        var name = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() ||
            name.IndexOfAny(['(', ')']) >= 0 || name.Any(char.IsControl) || StartupCommand.IsMatch(name) ||
            Encoding.UTF8.GetByteCount(name) > 230)
        {
            throw new InvalidDataException(Strings.Saves_UnsupportedName);
        }

        return name;
    }

    public static string AppendArguments(string arguments, string saveName, string? engineCommandLinePath = null)
    {
        if (StartupCommand.IsMatch(GetEffectiveEngineArguments(arguments, engineCommandLinePath)))
            throw new InvalidOperationException(Strings.Saves_ConflictingArguments);

        var start = $"-start server({saveName}/single/alife/load) client(localhost)";
        return string.IsNullOrWhiteSpace(arguments) ? start : $"{arguments.TrimEnd()} {start}";
    }

    private static string GetEffectiveEngineArguments(string arguments, string? engineCommandLinePath) =>
        engineCommandLinePath is null ? arguments : $"{arguments} {string.Join(' ', File.ReadLines(engineCommandLinePath))}";

    internal static string? FindEngineCommandLine(
        string executable, string executablePath, string workingDirectory, Func<string, string?> findFile)
    {
        if (!IsAnomalyEngine(executable)) return null;

        var parent = Path.GetDirectoryName(Path.GetDirectoryName(executablePath));
        return (parent is null ? null : findFile(Path.Combine(parent, "commandline.txt")))
            ?? findFile(Path.Combine(workingDirectory, "commandline.txt"));
    }

    private static bool IsAnomalyEngine(string executable) =>
        AnomalyUsvfsEngineSelection.TryParseRelativePath(Path.Combine("bin", Path.GetFileName(executable)), out _, out _) ||
        System.Diagnostics.FileVersionInfo.GetVersionInfo(executable).FileDescription?.Contains("X-Ray Monolith", StringComparison.OrdinalIgnoreCase) == true;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedBinaryMarkers> BinaryMarkerCache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static string? ResolveSaveExtension(string executable, string? modulePath, string arguments, Func<string?>? findOpenXrayConfig = null)
    {
        if (IsAnomalyEngine(executable)) return ".scop";

        var exeMarkers = ScanBinaryMarkers(executable);
        var isOpenXRay = exeMarkers.IsOpenXRay;
        var hasSav = exeMarkers.HasSav;
        var hasScop = exeMarkers.HasScop;
        if (!hasSav && !hasScop && modulePath is not null &&
            (exeMarkers.ReferencesXrGame ||
             System.Diagnostics.FileVersionInfo.GetVersionInfo(executable).FileDescription?.Contains("X-Ray", StringComparison.OrdinalIgnoreCase) == true))
        {
            var moduleMarkers = ScanBinaryMarkers(modulePath);
            hasSav = moduleMarkers.HasSav;
            hasScop = moduleMarkers.HasScop;
            isOpenXRay = isOpenXRay || moduleMarkers.IsOpenXRay;
        }

        if (hasSav && hasScop)
        {
            // OpenXRay includes both formats and selects one at startup.
            if (!isOpenXRay) return null;
            if (SavModeArguments.IsMatch(arguments)) return ".sav";
            if (ScopModeArguments.IsMatch(arguments)) return ".scop";
            if (findOpenXrayConfig?.Invoke() is { } openXrayConfig)
            {
                var mode = File.ReadLines(openXrayConfig, XRayTextEncoding.Config)
                    .Select(line => line.Split(';', 2)[0].Trim())
                    .SkipWhile(line => !line.Equals("[compatibility]", StringComparison.OrdinalIgnoreCase))
                    .Skip(1)
                    .TakeWhile(line => !line.StartsWith('['))
                    .Select(line => Regex.Match(line, @"^game_mode\s*=\s*(\w+)", RegexOptions.IgnoreCase))
                    .FirstOrDefault(match => match.Success)?.Groups[1].Value.ToLowerInvariant();
                return mode is "soc" or "shoc" or "cs" ? ".sav" : ".scop";
            }
            return ".scop";
        }

        return hasSav ? ".sav" : hasScop ? ".scop" : null;
    }

    private static BinaryMarkers ScanBinaryMarkers(string path)
    {
        var info = new FileInfo(path);
        var length = info.Length;
        var lastWriteTicks = info.LastWriteTimeUtc.Ticks;
        if (BinaryMarkerCache.TryGetValue(path, out var cached) &&
            cached.Length == length &&
            cached.LastWriteTimeUtcTicks == lastWriteTicks)
        {
            return cached.Markers;
        }

        const int chunkSize = 64 * 1024;
        const int overlap = 16; // Exceeds the longest marker length (11 bytes) so cross-chunk matches are preserved.
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkSize + overlap);
        bool isOpenXRay = false, hasSav = false, hasScop = false, referencesXrGame = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, chunkSize, FileOptions.SequentialScan);
            var carry = 0;
            while (true)
            {
                var read = stream.Read(buffer, carry, chunkSize);
                if (read == 0)
                {
                    break;
                }

                var total = carry + read;
                var span = buffer.AsSpan(0, total);
                if (!isOpenXRay && span.IndexOf("OpenXRay"u8) >= 0) isOpenXRay = true;
                if (!hasSav && (span.IndexOf("\0.sav\0"u8) >= 0 || span.IndexOf("\0*.sav\0"u8) >= 0)) hasSav = true;
                if (!hasScop && (span.IndexOf("\0.scop\0"u8) >= 0 || span.IndexOf("\0*.scop\0"u8) >= 0)) hasScop = true;
                if (!referencesXrGame &&
                    (span.IndexOf("xrGame.dll\0"u8) >= 0 || span.IndexOf("xrgame.dll\0"u8) >= 0 || span.IndexOf("\0xrGame\0"u8) >= 0))
                {
                    referencesXrGame = true;
                }

                if (isOpenXRay && hasSav && hasScop && referencesXrGame)
                {
                    break;
                }

                if (read < chunkSize)
                {
                    break;
                }

                Buffer.BlockCopy(buffer, total - overlap, buffer, 0, overlap);
                carry = overlap;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        var markers = new BinaryMarkers(isOpenXRay, hasSav, hasScop, referencesXrGame);
        if (BinaryMarkerCache.Count > 64)
        {
            BinaryMarkerCache.Clear();
        }

        BinaryMarkerCache[path] = new CachedBinaryMarkers(length, lastWriteTicks, markers);
        return markers;
    }

    private readonly record struct BinaryMarkers(bool IsOpenXRay, bool HasSav, bool HasScop, bool ReferencesXrGame);
    private sealed record CachedBinaryMarkers(long Length, long LastWriteTimeUtcTicks, BinaryMarkers Markers);

    public static string? TryResolveAnomalyEngine(Func<string, string?> findFile)
    {
        var settingsPath = findFile("launcherconfig.toml");
        if (settingsPath is not null)
        {
            var sections = ParseTomlSections(settingsPath);
            if (sections.TryGetValue(string.Empty, out var rootSettings) &&
                TryCreateAnomalyEnginePath(rootSettings, out var rootEngine))
            {
                return rootEngine;
            }

            foreach (var sectionName in PreferredTomlSections)
            {
                if (sections.TryGetValue(sectionName, out var preferredSettings) &&
                    TryCreateAnomalyEnginePath(preferredSettings, out var preferredEngine))
                {
                    return preferredEngine;
                }
            }

            foreach (var section in sections.Values)
            {
                if (TryCreateAnomalyEnginePath(section, out var sectionEngine))
                {
                    return sectionEngine;
                }
            }
        }

        var legacyPath = findFile("AnomalyLauncher.cfg");
        if (legacyPath is not null)
        {
            var settings = File.ReadLines(legacyPath).Take(2).Select(line => line.Trim()).ToArray();
            if (settings.Length == 2 && AnomalyUsvfsEngineSelection.Renderers.Contains(settings[0], StringComparer.OrdinalIgnoreCase))
                return AnomalyUsvfsEngineSelection.CreateRelativePath(settings[0], settings[1].Equals("AVX", StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private static bool TryCreateAnomalyEnginePath(
        Dictionary<string, string> settings,
        out string relativePath)
    {
        relativePath = string.Empty;
        if (!settings.TryGetValue("renderer", out var renderer) ||
            !AnomalyUsvfsEngineSelection.Renderers.Contains(renderer, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var avx = settings.TryGetValue("use_avx", out var useAvx) &&
                  useAvx.Equals("true", StringComparison.OrdinalIgnoreCase);
        relativePath = AnomalyUsvfsEngineSelection.CreateRelativePath(renderer, avx);
        return true;
    }

    private static Dictionary<string, Dictionary<string, string>> ParseTomlSections(string settingsPath)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var currentSection = string.Empty;

        foreach (var rawLine in File.ReadLines(settingsPath))
        {
            var line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSection = line.Trim('[', ']').Trim();
                continue;
            }

            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0)
            {
                continue;
            }

            if (!sections.TryGetValue(currentSection, out var sectionValues))
            {
                sectionValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                sections[currentSection] = sectionValues;
            }

            sectionValues[parts[0]] = TrimTomlQuotes(parts[1]);
        }

        return sections;
    }

    private static string StripTomlComment(string line)
    {
        var inDoubleQuotes = false;
        var inSingleQuotes = false;
        var escaped = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (ch == '\\' && inDoubleQuotes)
            {
                escaped = true;
                continue;
            }

            if (ch == '"' && !inSingleQuotes)
            {
                inDoubleQuotes = !inDoubleQuotes;
                continue;
            }

            if (ch == '\'' && !inDoubleQuotes)
            {
                inSingleQuotes = !inSingleQuotes;
                continue;
            }

            if (ch == '#' && !inDoubleQuotes && !inSingleQuotes)
            {
                return line[..i];
            }
        }

        return line;
    }

    private static string TrimTomlQuotes(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') ||
             (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1];
        }

        return value.Trim('"');
    }

    public static string ResolvePhysicalEngine(LaunchPlan plan, bool allowUnconfiguredLauncher = false)
    {
        var executable = plan.ExecutablePath;
        if (AnomalyLauncherLocator.IsLauncherExecutable(executable) ||
            AnomalyLauncherLocator.IsBaseGameLauncher(plan.WorkingDirectory, executable))
        {
            var root = Path.GetDirectoryName(executable)!;
            var relative = TryResolveAnomalyEngine(path => SavedGameCatalog.ExistingFile(Path.Combine(root, path)));
            if (relative is null)
                return allowUnconfiguredLauncher ? executable : throw new InvalidOperationException(Strings.Saves_AnomalyEngineUnknown);

            var engine = Path.Combine(root, relative);
            if (File.Exists(engine)) return engine;
            if (!allowUnconfiguredLauncher)
                throw new FileNotFoundException(LocalizedText.Format(Strings.Ready_ExecutableMissingFormat, engine));
        }
        return executable;
    }

    public static LaunchPlan ApplyToPhysicalPlan(LaunchPlan plan, string savePath)
    {
        var executable = ResolvePhysicalEngine(plan);
        var catalog = SavedGameCatalog.ForPhysicalPlan(plan, executable);
        var saveName = GetSaveName(catalog, savePath);
        var commandLine = FindEngineCommandLine(executable, executable, plan.WorkingDirectory, SavedGameCatalog.ExistingFile);
        return new LaunchPlan(
            plan.BackendKind, executable, AppendArguments(plan.Arguments, saveName, commandLine), plan.WorkingDirectory,
            plan.RuntimeLease, plan.ProcessStarter, plan.RuntimeCompletion, plan.ActiveProcessIds);
    }
}
