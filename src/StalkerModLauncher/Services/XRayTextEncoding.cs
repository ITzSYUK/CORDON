using System.Runtime.InteropServices;
using System.Text;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

internal static class XRayTextEncoding
{
    static XRayTextEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Config = Encoding.GetEncoding(
            1251,
            EncoderFallback.ExceptionFallback,
            DecoderFallback.ExceptionFallback);
    }

    public static Encoding Config { get; }

    public static Encoding GetSystemAnsiEncoding()
    {
        var codePage = checked((int)GetACP());
        if (codePage <= 0)
        {
            codePage = Config.CodePage;
        }

        return CreateStrictEncoding(codePage);
    }

    public static bool CanEncode(Encoding encoding, string value)
    {
        try
        {
            _ = encoding.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    public static bool CanEncodeAll(Encoding encoding, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (!CanEncode(encoding, line))
            {
                return false;
            }
        }

        return true;
    }

    public static void EnsurePathSupportedByConfig(string path, Encoding? systemAnsiOverride = null)
    {
        if (CanEncode(Config, path))
        {
            return;
        }

        var systemAnsi = systemAnsiOverride ?? GetSystemAnsiEncoding();
        if (CanEncode(systemAnsi, path))
        {
            return;
        }

        throw new InvalidDataException(
            LocalizedText.Format(
                Strings.Fsgame_DataPathEncodingUnsupportedFormat,
                $"CP{systemAnsi.CodePage}",
                path));
    }

    public static Encoding ResolveConfigWriteEncoding(
        IReadOnlyList<string> lines,
        string profileDataPath,
        Encoding? systemAnsiOverride = null)
    {
        if (CanEncode(Config, profileDataPath))
        {
            if (CanEncodeAll(Config, lines))
            {
                return Config;
            }

            var fallbackAnsi = systemAnsiOverride ?? GetSystemAnsiEncoding();
            if (fallbackAnsi.CodePage != Config.CodePage && CanEncodeAll(fallbackAnsi, lines))
            {
                return fallbackAnsi;
            }

            return CreateReplacementEncoding(Config.CodePage);
        }

        var systemAnsi = systemAnsiOverride ?? GetSystemAnsiEncoding();
        if (!CanEncode(systemAnsi, profileDataPath))
        {
            throw new InvalidDataException(
                LocalizedText.Format(
                    Strings.Fsgame_DataPathEncodingUnsupportedFormat,
                    $"CP{systemAnsi.CodePage}",
                    profileDataPath));
        }

        return CanEncodeAll(systemAnsi, lines)
            ? systemAnsi
            : CreateReplacementEncoding(systemAnsi.CodePage);
    }

    public static string[] ReadAllLines(string path, Encoding? systemAnsiOverride = null)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return SplitLines(Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        }

        try
        {
            return SplitLines(Config.GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            var systemAnsi = systemAnsiOverride ?? GetSystemAnsiEncoding();
            if (systemAnsi.CodePage != Config.CodePage)
            {
                try
                {
                    return SplitLines(systemAnsi.GetString(bytes));
                }
                catch (DecoderFallbackException)
                {
                }
            }

            try
            {
                var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                return SplitLines(strictUtf8.GetString(bytes));
            }
            catch (DecoderFallbackException)
            {
                return SplitLines(CreateReplacementEncoding(Config.CodePage).GetString(bytes));
            }
        }
    }

    private static Encoding CreateStrictEncoding(int codePage) =>
        codePage == Encoding.UTF8.CodePage
            ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            : Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static Encoding CreateReplacementEncoding(int codePage) =>
        codePage == Encoding.UTF8.CodePage
            ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false)
            : Encoding.GetEncoding(codePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);

    private static string[] SplitLines(string text)
    {
        var lines = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return lines.ToArray();
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();
}
