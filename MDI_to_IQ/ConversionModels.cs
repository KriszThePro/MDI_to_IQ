using System.Globalization;

namespace MDI_to_IQ;

internal enum InputFormat
{
    Auto,
    EtsiMdi
}

internal enum OutputFormat
{
    F32Le,
    S16Le,
    Csv
}

internal enum DrmRobustnessMode
{
    A,
    B,
    C,
    D
}

internal enum DrmOccupancy
{
    Khz45,
    Khz5,
    Khz9,
    Khz10,
    Khz18,
    Khz20
}

internal enum ValidationMode
{
    Off,
    Warn,
    Strict
}

internal enum ProcessingProfile
{
    Mvp,
    DrmRf
}

internal readonly record struct IqSample(float I, float Q);

internal sealed class ConversionOptions
{
    public required string InputPath { get; init; }
    public required string OutputPath { get; init; }
    public InputFormat InputFormat { get; init; } = InputFormat.Auto;
    public OutputFormat OutputFormat { get; init; } = OutputFormat.F32Le;
    public bool Normalize { get; init; }
    public int? SampleRate { get; init; }
    public DrmRobustnessMode RobustnessMode { get; init; } = DrmRobustnessMode.B;
    public DrmOccupancy Occupancy { get; init; } = DrmOccupancy.Khz10;
    public ValidationMode ValidationMode { get; init; } = ValidationMode.Warn;
    public ProcessingProfile Profile { get; init; } = ProcessingProfile.Mvp;
    public IReadOnlyList<string> EnabledStreams { get; init; } = ["str0", "str1", "str2", "str3"];
}

internal sealed class ConversionResult
{
    public required string OutputPath { get; init; }
    public required string MetadataPath { get; init; }
    public required int SampleCount { get; init; }
    public required InputFormat DetectedInputFormat { get; init; }
    public required int HeaderBytesSkipped { get; init; }
    public string? Warning { get; init; }
}

internal static class ArgumentParser
{
    public static ConversionOptions Parse(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument '{arg}'.");
            }

            var isLast = i == args.Length - 1;
            var nextIsValue = !isLast && !args[i + 1].StartsWith("--", StringComparison.Ordinal);

            if (nextIsValue)
            {
                map[arg] = args[i + 1];
                i++;
            }
            else
            {
                flags.Add(arg);
            }
        }

        if (!map.TryGetValue("--input", out var inputPath) || string.IsNullOrWhiteSpace(inputPath))
        {
            throw new ArgumentException("Missing required --input <path>.");
        }

        if (!map.TryGetValue("--output", out var outputPath) || string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Missing required --output <path>.");
        }

        var inputFormat = ParseInputFormat(map.TryGetValue("--input-format", out var ifv) ? ifv : "auto");
        var outputFormat = ParseOutputFormat(map.TryGetValue("--output-format", out var ofv) ? ofv : "f32le");
        var robustnessMode = ParseRobustnessMode(map.TryGetValue("--robustness-mode", out var rbv) ? rbv : "b");
        var occupancy = ParseOccupancy(map.TryGetValue("--occupancy", out var occv) ? occv : "10k");
        var validationMode = ParseValidationMode(map.TryGetValue("--validation", out var vmv) ? vmv : "warn");
        var profile = ParseProfile(map.TryGetValue("--profile", out var pfv) ? pfv : "mvp");
        var enabledStreams = ParseEnabledStreams(map.TryGetValue("--streams", out var sv) ? sv : "str0,str1,str2,str3");

        int? sampleRate = null;
        if (map.TryGetValue("--sample-rate", out var srv))
        {
            if (!int.TryParse(srv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            {
                throw new ArgumentException("--sample-rate must be a positive integer.");
            }

            sampleRate = parsed;
        }

        if (validationMode == ValidationMode.Strict && sampleRate is null)
        {
            throw new ArgumentException("--sample-rate is required when --validation strict is used.");
        }

        return new ConversionOptions
        {
            InputPath = Path.GetFullPath(inputPath),
            OutputPath = Path.GetFullPath(outputPath),
            InputFormat = inputFormat,
            OutputFormat = outputFormat,
            Normalize = flags.Contains("--normalize"),
            SampleRate = sampleRate,
            RobustnessMode = robustnessMode,
            Occupancy = occupancy,
            ValidationMode = validationMode,
            Profile = profile,
            EnabledStreams = enabledStreams
        };
    }

    private static InputFormat ParseInputFormat(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "auto" => InputFormat.Auto,
            "etsi-mdi" => InputFormat.EtsiMdi,
            _ => throw new ArgumentException("--input-format must be auto or etsi-mdi.")
        };
    }

    private static OutputFormat ParseOutputFormat(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "f32le" => OutputFormat.F32Le,
            "s16le" => OutputFormat.S16Le,
            "csv" => OutputFormat.Csv,
            _ => throw new ArgumentException("--output-format must be f32le, s16le, or csv.")
        };
    }

    private static DrmRobustnessMode ParseRobustnessMode(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "a" => DrmRobustnessMode.A,
            "b" => DrmRobustnessMode.B,
            "c" => DrmRobustnessMode.C,
            "d" => DrmRobustnessMode.D,
            _ => throw new ArgumentException("--robustness-mode must be a, b, c, or d.")
        };
    }

    private static DrmOccupancy ParseOccupancy(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "4.5k" => DrmOccupancy.Khz45,
            "5k" => DrmOccupancy.Khz5,
            "9k" => DrmOccupancy.Khz9,
            "10k" => DrmOccupancy.Khz10,
            "18k" => DrmOccupancy.Khz18,
            "20k" => DrmOccupancy.Khz20,
            _ => throw new ArgumentException("--occupancy must be 4.5k, 5k, 9k, 10k, 18k, or 20k.")
        };
    }

    private static ValidationMode ParseValidationMode(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "off" => ValidationMode.Off,
            "warn" => ValidationMode.Warn,
            "strict" => ValidationMode.Strict,
            _ => throw new ArgumentException("--validation must be off, warn, or strict.")
        };
    }

    private static ProcessingProfile ParseProfile(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "mvp" => ProcessingProfile.Mvp,
            "drm-rf" => ProcessingProfile.DrmRf,
            _ => throw new ArgumentException("--profile must be mvp or drm-rf.")
        };
    }

    private static IReadOnlyList<string> ParseEnabledStreams(string value)
    {
        var streamSet = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (streamSet.Length == 0)
        {
            throw new ArgumentException("--streams must contain at least one stream tag (str0,str1,str2,str3).");
        }

        foreach (var stream in streamSet)
        {
            if (stream is not ("str0" or "str1" or "str2" or "str3"))
            {
                throw new ArgumentException("--streams values must be from str0,str1,str2,str3.");
            }
        }

        return streamSet;
    }
}

