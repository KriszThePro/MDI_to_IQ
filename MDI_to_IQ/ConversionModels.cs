using System.Globalization;

namespace MDI_to_IQ;

internal enum InputFormat
{
    Auto,
    Text,
    S16Le,
    F32Le
}

internal enum OutputFormat
{
    F32Le,
    S16Le,
    Csv
}

internal readonly record struct IqSample(float I, float Q);

internal sealed class ConversionOptions
{
    public required string InputPath { get; init; }
    public required string OutputPath { get; init; }
    public InputFormat InputFormat { get; init; } = InputFormat.Auto;
    public OutputFormat OutputFormat { get; init; } = OutputFormat.F32Le;
    public int HeaderBytes { get; init; } = 0;
    public bool Normalize { get; init; }
    public int? SampleRate { get; init; }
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

        var headerBytes = 0;
        if (map.TryGetValue("--header-bytes", out var hbv))
        {
            if (!int.TryParse(hbv, NumberStyles.Integer, CultureInfo.InvariantCulture, out headerBytes) || headerBytes < 0)
            {
                throw new ArgumentException("--header-bytes must be a non-negative integer.");
            }
        }

        int? sampleRate = null;
        if (map.TryGetValue("--sample-rate", out var srv))
        {
            if (!int.TryParse(srv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0)
            {
                throw new ArgumentException("--sample-rate must be a positive integer.");
            }

            sampleRate = parsed;
        }

        return new ConversionOptions
        {
            InputPath = Path.GetFullPath(inputPath),
            OutputPath = Path.GetFullPath(outputPath),
            InputFormat = inputFormat,
            OutputFormat = outputFormat,
            HeaderBytes = headerBytes,
            Normalize = flags.Contains("--normalize"),
            SampleRate = sampleRate
        };
    }

    private static InputFormat ParseInputFormat(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "auto" => InputFormat.Auto,
            "text" => InputFormat.Text,
            "s16le" => InputFormat.S16Le,
            "f32le" => InputFormat.F32Le,
            _ => throw new ArgumentException("--input-format must be auto, text, s16le, or f32le.")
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
}

