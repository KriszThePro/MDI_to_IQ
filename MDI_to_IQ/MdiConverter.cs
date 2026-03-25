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
            InputFormat.EtsiMdi => new ParseResult(ParseEtsiMdiToIq(raw), InputFormat.EtsiMdi, 0, "ETSI MDI payload was mapped to synthetic IQ symbols (MVP mode)."),
            _ => ParseAuto(raw)
        };
    }

    private static ParseResult ParseAuto(byte[] raw)
    {
        if (LooksLikeEtsiMdi(raw))
        {
            return new ParseResult(
                ParseEtsiMdiToIq(raw),
                InputFormat.EtsiMdi,
                0,
                "Auto-detected ETSI MDI stream; payload mapped to synthetic IQ symbols (MVP mode).");
        }

        throw new InvalidDataException("Auto-detection failed. Supported input is ETSI MDI packet stream (use --input-format etsi-mdi).");
    }

    private static List<IqSample> ParseEtsiMdiToIq(byte[] raw)
    {
        var normalized = NormalizeEtsiProbeBytes(raw);
        var streamPayload = ExtractEtsiStreamPayload(normalized);
        if (streamPayload.Length == 0)
        {
            throw new InvalidDataException("ETSI MDI stream detected, but no str0..str3 TAG payload was extracted.");
        }

        return MapBitsToQpskSymbols(streamPayload);
    }

    private static byte[] NormalizeEtsiProbeBytes(byte[] raw)
    {
        var dotCount = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'.')
            {
                dotCount++;
            }
        }

        // Some captures are exported with zero bytes visualized as '.'; convert back for TAG-length parsing.
        var dotRatio = (double)dotCount / raw.Length;
        if (dotRatio < 0.25)
        {
            return raw;
        }

        var restored = new byte[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            restored[i] = raw[i] == (byte)'.' ? (byte)0 : raw[i];
        }

        return restored;
    }

    private static byte[] ExtractEtsiStreamPayload(byte[] raw)
    {
        var output = new List<byte>(Math.Min(raw.Length, 1_048_576));
        foreach (var tag in EtsiMscTags)
        {
            AppendTagValues(raw, tag, output);
        }

        return output.ToArray();
    }

    private static void AppendTagValues(byte[] raw, string tagName, List<byte> output)
    {
        var tagBytes = Encoding.ASCII.GetBytes(tagName);
        var offset = 0;

        while (offset <= raw.Length - 8)
        {
            var idx = raw.AsSpan(offset).IndexOf(tagBytes);
            if (idx < 0)
            {
                break;
            }

            idx += offset;
            var lengthBits = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(idx + 4, 4));
            if (lengthBits == 0)
            {
                offset = idx + 4;
                continue;
            }

            var lengthBytes = checked((int)((lengthBits + 7u) / 8u));
            var payloadStart = idx + 8;
            if (lengthBytes < 0 || payloadStart > raw.Length || payloadStart + lengthBytes > raw.Length)
            {
                offset = idx + 1;
                continue;
            }

            output.AddRange(raw.AsSpan(payloadStart, lengthBytes).ToArray());
            offset = payloadStart + lengthBytes;
        }
    }

    private static List<IqSample> MapBitsToQpskSymbols(byte[] payload)
    {
        var samples = new List<IqSample>(payload.Length * 4);
        const float amp = 0.70710677f;

        foreach (var b in payload)
        {
            for (var shift = 6; shift >= 0; shift -= 2)
            {
                var bits = (b >> shift) & 0x03;
                samples.Add(bits switch
                {
                    0 => new IqSample(amp, amp),
                    1 => new IqSample(-amp, amp),
                    2 => new IqSample(amp, -amp),
                    _ => new IqSample(-amp, -amp)
                });
            }
        }

        return samples;
    }

    private static bool LooksLikeEtsiMdi(byte[] raw)
    {
        if (raw.Length < 32)
        {
            return false;
        }

        // AF + TAG container signature from ETSI TS 102 820 / TS 102 821 streams.
        if (raw[0] != (byte)'A' || raw[1] != (byte)'F')
        {
            return false;
        }

        var ascii = Encoding.ASCII.GetString(raw, 0, Math.Min(raw.Length, 8192));
        return ascii.Contains("*ptr", StringComparison.Ordinal) &&
               ascii.Contains("DMDI", StringComparison.Ordinal) &&
               ascii.Contains("dlfc", StringComparison.Ordinal);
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
    private static readonly string[] EtsiMscTags = ["str0", "str1", "str2", "str3"];
}


