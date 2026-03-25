using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MDI_to_IQ;

internal static class MdiConverter
{
    public static ConversionResult Convert(ConversionOptions options)
    {
        if (!File.Exists(options.InputPath))
        {
            throw new FileNotFoundException("Input file does not exist.", options.InputPath);
        }

        var raw = File.ReadAllBytes(options.InputPath);
        if (raw.Length == 0)
        {
            throw new InvalidDataException("Input file is empty.");
        }

        var parseResult = ParseInput(raw, options);
        if (parseResult.Samples.Count == 0)
        {
            throw new InvalidDataException("No IQ samples were parsed from input.");
        }

        if (options.Normalize)
        {
            Normalize(parseResult.Samples);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath) ?? Directory.GetCurrentDirectory());
        WriteOutput(options.OutputPath, options.OutputFormat, parseResult.Samples);

        var metadataPath = options.OutputPath + ".json";
        var metadata = new
        {
            InputFile = options.InputPath,
            OutputFile = options.OutputPath,
            SampleCount = parseResult.Samples.Count,
            DetectedInputFormat = parseResult.DetectedFormat.ToString(),
            HeaderBytesSkipped = parseResult.HeaderBytesSkipped,
            InputFileBytes = raw.Length,
            OutputFormat = options.OutputFormat.ToString(),
            SampleRate = options.SampleRate,
            Normalized = options.Normalize,
            TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };

        var metadataJson = JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(metadataPath, metadataJson, Encoding.UTF8);

        return new ConversionResult
        {
            OutputPath = options.OutputPath,
            MetadataPath = metadataPath,
            SampleCount = parseResult.Samples.Count,
            DetectedInputFormat = parseResult.DetectedFormat,
            HeaderBytesSkipped = parseResult.HeaderBytesSkipped,
            Warning = parseResult.Warning
        };
    }

    private static ParseResult ParseInput(byte[] raw, ConversionOptions options)
    {
        return options.InputFormat switch
        {
            InputFormat.Text => new ParseResult(ParseText(raw), InputFormat.Text, options.HeaderBytes, null),
            InputFormat.S16Le => new ParseResult(ParseS16(raw, options.HeaderBytes), InputFormat.S16Le, options.HeaderBytes, null),
            InputFormat.F32Le => new ParseResult(ParseF32(raw, options.HeaderBytes), InputFormat.F32Le, options.HeaderBytes, null),
            _ => ParseAuto(raw, options.HeaderBytes)
        };
    }

    private static ParseResult ParseAuto(byte[] raw, int configuredHeaderBytes)
    {
        if (LooksLikeText(raw))
        {
            var textProbe = ProbeTextConfidence(raw);
            if (textProbe.IsConfident)
            {
                return new ParseResult(textProbe.Samples, InputFormat.Text, 0, "Auto-detected text-based IQ data.");
            }
        }

        var headersToTry = GetHeaderCandidates(raw, configuredHeaderBytes);

        foreach (var headerBytes in headersToTry)
        {
            var f32Candidates = (raw.Length - headerBytes) / 8;
            if (f32Candidates > 0 && (raw.Length - headerBytes) % 8 == 0 && LooksLikeReasonableFloatData(raw, headerBytes))
            {
                return new ParseResult(ParseF32(raw, headerBytes), InputFormat.F32Le, headerBytes, "Auto-detected binary float32 IQ data.");
            }
        }

        foreach (var headerBytes in headersToTry)
        {
            var s16Candidates = (raw.Length - headerBytes) / 4;
            if (s16Candidates > 0 && (raw.Length - headerBytes) % 4 == 0)
            {
                return new ParseResult(ParseS16(raw, headerBytes), InputFormat.S16Le, headerBytes, "Auto-detected binary int16 IQ data.");
            }
        }

        throw new InvalidDataException("Auto-detection failed. Try --input-format text|s16le|f32le and/or --header-bytes N.");
    }

    private static List<int> GetHeaderCandidates(byte[] raw, int configuredHeaderBytes)
    {
        if (configuredHeaderBytes > 0)
        {
            return [configuredHeaderBytes];
        }

        var candidates = new List<int> { 0 };
        var guessed = GuessHeaderBytes(raw);
        if (guessed > 0 && guessed < raw.Length)
        {
            candidates.Add(guessed);
        }

        var f32Alignment = raw.Length % 8;
        if (f32Alignment > 0)
        {
            candidates.Add(f32Alignment);
        }

        var s16Alignment = raw.Length % 4;
        if (s16Alignment > 0)
        {
            candidates.Add(s16Alignment);
        }

        return candidates
            .Where(h => h >= 0 && h < raw.Length)
            .Distinct()
            .OrderBy(h => h)
            .ToList();
    }

    private static TextProbeResult ProbeTextConfidence(byte[] raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var samples = new List<IqSample>(Math.Min(lines.Length, 4096));
        var candidateLineCount = 0;

        foreach (var line in lines)
        {
            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            candidateLineCount++;

            if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var iVal) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var qVal))
            {
                continue;
            }

            samples.Add(new IqSample(iVal, qVal));

            if (candidateLineCount >= 4096)
            {
                break;
            }
        }

        var parseRatio = candidateLineCount == 0 ? 0.0 : (double)samples.Count / candidateLineCount;
        var isConfident = samples.Count >= 64 && parseRatio >= 0.5;
        return new TextProbeResult(samples, isConfident);
    }

    private static int GuessHeaderBytes(byte[] raw)
    {
        var markers = new[] { "DATA", "data", "IQ", "iq" };
        foreach (var marker in markers)
        {
            var markerBytes = Encoding.ASCII.GetBytes(marker);
            var idx = raw.AsSpan().IndexOf(markerBytes);
            if (idx >= 0)
            {
                var candidate = idx + markerBytes.Length;
                var aligned = candidate + ((4 - (candidate % 4)) % 4);
                if (aligned < raw.Length)
                {
                    return aligned;
                }
            }
        }

        return 0;
    }

    private static bool LooksLikeText(byte[] raw)
    {
        var inspect = Math.Min(raw.Length, 4096);
        var printable = 0;
        var delimiters = 0;

        for (var i = 0; i < inspect; i++)
        {
            var b = raw[i];
            if (b is 9 or 10 or 13 || (b >= 32 && b <= 126))
            {
                printable++;
            }

            if (b is (byte)',' or (byte)';' or (byte)' ' or (byte)'\t' or (byte)'\n')
            {
                delimiters++;
            }
        }

        if (inspect == 0)
        {
            return false;
        }

        var printableRatio = (double)printable / inspect;
        var delimiterRatio = (double)delimiters / inspect;
        return printableRatio > 0.95 && delimiterRatio > 0.08;
    }

    private static bool LooksLikeReasonableFloatData(byte[] raw, int headerBytes)
    {
        var payload = raw.Length - headerBytes;
        if (payload < 8 || payload % 8 != 0)
        {
            return false;
        }

        var samplePairs = Math.Min(payload / 8, 10000);
        var finiteCount = 0;

        for (var i = 0; i < samplePairs; i++)
        {
            var baseIx = headerBytes + i * 8;
            var iVal = BitConverter.ToSingle(raw, baseIx);
            var qVal = BitConverter.ToSingle(raw, baseIx + 4);

            if (float.IsFinite(iVal) && float.IsFinite(qVal) && Math.Abs(iVal) <= 1_000_000f && Math.Abs(qVal) <= 1_000_000f)
            {
                finiteCount++;
            }
        }

        return samplePairs > 0 && ((double)finiteCount / samplePairs) > 0.98;
    }

    private static List<IqSample> ParseS16(byte[] raw, int headerBytes)
    {
        if (headerBytes >= raw.Length)
        {
            throw new InvalidDataException("Header bytes exceed input file size.");
        }

        var payload = raw.Length - headerBytes;
        if (payload % 4 != 0)
        {
            throw new InvalidDataException("s16le payload size must be divisible by 4 (I and Q int16). Use --header-bytes to fix alignment.");
        }

        var sampleCount = payload / 4;
        var samples = new List<IqSample>(sampleCount);

        for (var i = 0; i < sampleCount; i++)
        {
            var baseIx = headerBytes + i * 4;
            var iRaw = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(baseIx, 2));
            var qRaw = BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(baseIx + 2, 2));
            samples.Add(new IqSample(iRaw / 32768f, qRaw / 32768f));
        }

        return samples;
    }

    private static List<IqSample> ParseF32(byte[] raw, int headerBytes)
    {
        if (headerBytes >= raw.Length)
        {
            throw new InvalidDataException("Header bytes exceed input file size.");
        }

        var payload = raw.Length - headerBytes;
        if (payload % 8 != 0)
        {
            throw new InvalidDataException("f32le payload size must be divisible by 8 (I and Q float32). Use --header-bytes to fix alignment.");
        }

        var sampleCount = payload / 8;
        var samples = new List<IqSample>(sampleCount);

        for (var i = 0; i < sampleCount; i++)
        {
            var baseIx = headerBytes + i * 8;
            var iRaw = BitConverter.ToSingle(raw, baseIx);
            var qRaw = BitConverter.ToSingle(raw, baseIx + 4);
            samples.Add(new IqSample(iRaw, qRaw));
        }

        return samples;
    }

    private static List<IqSample> ParseText(byte[] raw)
    {
        var text = Encoding.UTF8.GetString(raw);
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var samples = new List<IqSample>(lines.Length);

        foreach (var line in lines)
        {
            if (line.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
            {
                continue;
            }

            if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var iVal) ||
                !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var qVal))
            {
                continue;
            }

            samples.Add(new IqSample(iVal, qVal));
        }

        return samples;
    }

    private static void Normalize(List<IqSample> samples)
    {
        if (samples.Count == 0)
        {
            return;
        }

        var max = 0f;
        foreach (var sample in samples)
        {
            max = Math.Max(max, Math.Max(Math.Abs(sample.I), Math.Abs(sample.Q)));
        }

        if (max <= 0f)
        {
            return;
        }

        var inv = 1f / max;
        for (var i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            samples[i] = new IqSample(s.I * inv, s.Q * inv);
        }
    }

    private static void WriteOutput(string outputPath, OutputFormat format, List<IqSample> samples)
    {
        switch (format)
        {
            case OutputFormat.F32Le:
                WriteF32(outputPath, samples);
                return;
            case OutputFormat.S16Le:
                WriteS16(outputPath, samples);
                return;
            case OutputFormat.Csv:
                WriteCsv(outputPath, samples);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
        }
    }

    private static void WriteF32(string outputPath, List<IqSample> samples)
    {
        using var fs = File.Create(outputPath);
        using var writer = new BinaryWriter(fs);
        foreach (var sample in samples)
        {
            writer.Write(sample.I);
            writer.Write(sample.Q);
        }
    }

    private static void WriteS16(string outputPath, List<IqSample> samples)
    {
        using var fs = File.Create(outputPath);
        using var writer = new BinaryWriter(fs);
        foreach (var sample in samples)
        {
            writer.Write(FloatToS16(sample.I));
            writer.Write(FloatToS16(sample.Q));
        }
    }

    private static short FloatToS16(float value)
    {
        var clamped = Math.Clamp(value, -1f, 1f);
        var scaled = (int)Math.Round(clamped * 32767f, MidpointRounding.AwayFromZero);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }

    private static void WriteCsv(string outputPath, List<IqSample> samples)
    {
        using var writer = new StreamWriter(outputPath, false, Encoding.UTF8);
        writer.WriteLine("I,Q");
        foreach (var sample in samples)
        {
            writer.Write(sample.I.ToString("G9", CultureInfo.InvariantCulture));
            writer.Write(',');
            writer.WriteLine(sample.Q.ToString("G9", CultureInfo.InvariantCulture));
        }
    }

    private sealed record ParseResult(List<IqSample> Samples, InputFormat DetectedFormat, int HeaderBytesSkipped, string? Warning);
    private sealed record TextProbeResult(List<IqSample> Samples, bool IsConfident);
}


