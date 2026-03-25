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

        var inputInfo = new FileInfo(options.InputPath);
        if (inputInfo.Length == 0)
        {
            throw new InvalidDataException("Input file is empty.");
        }

        if (options.Normalize)
        {
            throw new InvalidOperationException("--normalize is not supported in low-memory streaming mode yet.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath) ?? Directory.GetCurrentDirectory());

        using var inputStream = File.OpenRead(options.InputPath);
        var autoDetected = options.InputFormat == InputFormat.Auto;
        var detectedFormat = autoDetected ? DetectInputFormat(inputStream) : options.InputFormat;
        if (detectedFormat != InputFormat.EtsiMdi)
        {
            throw new InvalidDataException("Supported input is ETSI MDI packet stream.");
        }

        using var dataStream = File.OpenRead(options.InputPath);
        using var sink = new SampleSink(options.OutputPath, options.OutputFormat);
        var parseResult = StreamConvertEtsi(inputStream, dataStream, options, sink, autoDetected);

        if (sink.SampleCount == 0)
        {
            throw new InvalidDataException("No IQ samples were parsed from input.");
        }

        var rfProfile = options.Profile == ProcessingProfile.DrmRf
            ? DrmRfPipeline.GetProfileSettings(options)
            : (DrmRfProfileSettings?)null;

        var metadataPath = options.OutputPath + ".json";
        var metadata = new
        {
            InputFile = options.InputPath,
            OutputFile = options.OutputPath,
            SampleCount = sink.SampleCount,
            DetectedInputFormat = detectedFormat.ToString(),
            HeaderBytesSkipped = parseResult.HeaderBytesSkipped,
            InputFileBytes = inputInfo.Length,
            OutputFormat = options.OutputFormat.ToString(),
            SampleRate = options.SampleRate,
            DrmRobustnessMode = options.RobustnessMode.ToString(),
            DrmOccupancy = options.Occupancy.ToString(),
            ValidationMode = options.ValidationMode.ToString(),
            ProcessingProfile = options.Profile.ToString(),
            EnabledStreams = options.EnabledStreams,
            DrmRfFftSize = rfProfile?.FftSize,
            DrmRfActiveCarriers = rfProfile?.ActiveCarriers,
            DrmRfPilotSpacing = rfProfile?.PilotSpacing,
            DrmRfPilotCarrierCount = rfProfile?.PilotCarrierCount,
            DrmRfDataCarriersPerSymbol = rfProfile?.DataCarriersPerSymbol,
            DrmRfCyclicPrefixLength = rfProfile?.CyclicPrefixLength,
            Normalized = options.Normalize,
            TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };

        var metadataJson = JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(metadataPath, metadataJson, Encoding.UTF8);

        return new ConversionResult
        {
            OutputPath = options.OutputPath,
            MetadataPath = metadataPath,
            SampleCount = sink.SampleCount,
            DetectedInputFormat = detectedFormat,
            HeaderBytesSkipped = parseResult.HeaderBytesSkipped,
            Warning = parseResult.Warning
        };
    }

    private static InputFormat DetectInputFormat(Stream inputStream)
    {
        inputStream.Position = 0;
        var probeLength = (int)Math.Min(8192, inputStream.Length);
        if (probeLength <= 0)
        {
            throw new InvalidDataException("Input file is empty.");
        }

        var probe = new byte[probeLength];
        ReadExactly(inputStream, probe, 0, probe.Length);

        var dotCount = 0;
        for (var i = 0; i < probe.Length; i++)
        {
            if (probe[i] == (byte)'.')
            {
                dotCount++;
            }
        }

        var normalizeDots = (double)dotCount / probe.Length >= 0.25;
        if (normalizeDots)
        {
            for (var i = 0; i < probe.Length; i++)
            {
                if (probe[i] == (byte)'.')
                {
                    probe[i] = 0;
                }
            }
        }

        inputStream.Position = 0;
        if (LooksLikeEtsiMdi(probe))
        {
            return InputFormat.EtsiMdi;
        }

        throw new InvalidDataException("Auto-detection failed. Supported input is ETSI MDI packet stream (use --input-format etsi-mdi).");
    }

    private static ParseResult StreamConvertEtsi(Stream scanStream, Stream dataStream, ConversionOptions options, SampleSink sink, bool autoDetected)
    {
        var normalizeDots = ShouldNormalizeDots(scanStream);
        var rfModulator = options.Profile == ProcessingProfile.DrmRf
            ? DrmRfPipeline.CreateStreamModulator(options, sink.WriteSample)
            : null;

        var extractedPayloadBytes = 0L;
        foreach (var streamTag in options.EnabledStreams)
        {
            extractedPayloadBytes += ScanAndProcessStreamTag(
                scanStream,
                dataStream,
                streamTag,
                normalizeDots,
                (buffer, count) =>
                {
                    if (rfModulator is not null)
                    {
                        rfModulator.ConsumePayloadSpan(buffer.AsSpan(0, count));
                    }
                    else
                    {
                        MapPayloadChunkToMvpIq(buffer.AsSpan(0, count), sink);
                    }
                });
        }

        if (extractedPayloadBytes == 0)
        {
            var selected = string.Join(',', options.EnabledStreams);
            throw new InvalidDataException($"ETSI MDI stream detected, but no payload was extracted for selected stream tags: {selected}.");
        }

        rfModulator?.Complete();
        var warning = BuildEtsiWarning(options, autoDetected);
        return new ParseResult([], InputFormat.EtsiMdi, 0, warning);
    }

    private static long ScanAndProcessStreamTag(
        Stream scanStream,
        Stream dataStream,
        string streamTag,
        bool normalizeDots,
        Action<byte[], int> consume)
    {
        var tagBytes = Encoding.ASCII.GetBytes(streamTag);
        if (tagBytes.Length != 4)
        {
            throw new ArgumentException("ETSI stream TAG name must be 4 characters.", nameof(streamTag));
        }

        scanStream.Position = 0;
        var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
        var search = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024 + 3);
        Span<byte> lengthBuffer = stackalloc byte[4];
        var tailLength = 0;
        var scanOffset = 0L;
        var extractedBytes = 0L;

        try
        {
            while (true)
            {
                var read = scanStream.Read(chunk, 0, chunk.Length);
                if (read == 0)
                {
                    break;
                }

                Buffer.BlockCopy(chunk, 0, search, tailLength, read);
                var total = tailLength + read;
                var window = search.AsSpan(0, total);
                var cursor = 0;

                while (cursor <= total - tagBytes.Length)
                {
                    var idx = window[cursor..].IndexOf(tagBytes);
                    if (idx < 0)
                    {
                        break;
                    }

                    idx += cursor;
                    var tagAbsoluteOffset = scanOffset - tailLength + idx;
                    var lengthOffset = tagAbsoluteOffset + 4;
                    if (lengthOffset + 4 > dataStream.Length)
                    {
                        cursor = idx + 1;
                        continue;
                    }

                    dataStream.Position = lengthOffset;
                    ReadExactly(dataStream, lengthBuffer);
                    if (normalizeDots)
                    {
                        for (var i = 0; i < lengthBuffer.Length; i++)
                        {
                            lengthBuffer[i] = NormalizeByte(lengthBuffer[i], true);
                        }
                    }

                    var lengthBits = BinaryPrimitives.ReadUInt32BigEndian(lengthBuffer);
                    var lengthBytes = checked((long)((lengthBits + 7u) / 8u));
                    var payloadOffset = tagAbsoluteOffset + 8;
                    if (lengthBytes <= 0 || payloadOffset + lengthBytes > dataStream.Length)
                    {
                        cursor = idx + 1;
                        continue;
                    }

                    ProcessTagPayloadAtOffset(dataStream, payloadOffset, (int)lengthBytes, normalizeDots, consume);
                    extractedBytes += lengthBytes;
                    cursor = idx + 1;
                }

                tailLength = Math.Min(3, total);
                if (tailLength > 0)
                {
                    Buffer.BlockCopy(search, total - tailLength, search, 0, tailLength);
                }

                scanOffset += read;
            }
        }

        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
            System.Buffers.ArrayPool<byte>.Shared.Return(search);
        }

        return extractedBytes;
    }

    private static void MapPayloadChunkToMvpIq(ReadOnlySpan<byte> payload, SampleSink sink)
    {
        const float amp = 0.70710677f;
        foreach (var b in payload)
        {
            for (var shift = 6; shift >= 0; shift -= 2)
            {
                var bits = (b >> shift) & 0x03;
                switch (bits)
                {
                    case 0:
                        sink.WriteSample(new IqSample(amp, amp));
                        break;
                    case 1:
                        sink.WriteSample(new IqSample(-amp, amp));
                        break;
                    case 2:
                        sink.WriteSample(new IqSample(amp, -amp));
                        break;
                    default:
                        sink.WriteSample(new IqSample(-amp, -amp));
                        break;
                }
            }
        }
    }

    private static void ProcessTagPayloadAtOffset(Stream dataStream, long payloadOffset, int lengthBytes, bool normalizeDots, Action<byte[], int> consume)
    {
        dataStream.Position = payloadOffset;
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var remaining = lengthBytes;
            while (remaining > 0)
            {
                var toRead = Math.Min(remaining, rented.Length);
                ReadExactly(dataStream, rented, 0, toRead);
                if (normalizeDots)
                {
                    for (var i = 0; i < toRead; i++)
                    {
                        rented[i] = NormalizeByte(rented[i], true);
                    }
                }

                consume(rented, toRead);
                remaining -= toRead;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool ShouldNormalizeDots(Stream inputStream)
    {
        inputStream.Position = 0;
        var inspectLength = (int)Math.Min(65_536, inputStream.Length);
        if (inspectLength <= 0)
        {
            return false;
        }

        var sample = new byte[inspectLength];
        ReadExactly(inputStream, sample, 0, inspectLength);

        var dots = 0;
        for (var i = 0; i < sample.Length; i++)
        {
            if (sample[i] == (byte)'.')
            {
                dots++;
            }
        }

        inputStream.Position = 0;
        return (double)dots / sample.Length >= 0.25;
    }

    private static byte NormalizeByte(byte value, bool normalizeDots)
    {
        return normalizeDots && value == (byte)'.' ? (byte)0 : value;
    }

    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer[offset..]);
            if (read == 0)
            {
                return offset == 0;
            }

            offset += read;
        }

        return true;
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        if (!TryReadExactly(stream, buffer))
        {
            throw new EndOfStreamException("Unexpected end of ETSI stream while reading.");
        }
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
    {
        var remaining = count;
        while (remaining > 0)
        {
            var read = stream.Read(buffer, offset, remaining);
            if (read == 0)
            {
                throw new EndOfStreamException("Unexpected end of ETSI stream while reading.");
            }

            remaining -= read;
            offset += read;
        }
    }

    private static void SkipExactly(Stream stream, int count)
    {
        if (count <= 0)
        {
            return;
        }

        if (stream.CanSeek)
        {
            var target = stream.Position + count;
            if (target > stream.Length)
            {
                throw new EndOfStreamException("Unexpected end of ETSI stream while skipping payload.");
            }

            stream.Position = target;
            return;
        }

        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            var remaining = count;
            while (remaining > 0)
            {
                var toRead = Math.Min(remaining, rented.Length);
                ReadExactly(stream, rented, 0, toRead);
                remaining -= toRead;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static ParseResult ParseInput(byte[] raw, ConversionOptions options)
    {
        return options.InputFormat switch
        {
            InputFormat.EtsiMdi => ParseEtsi(raw, options, autoDetected: false),
            _ => ParseAuto(raw, options)
        };
    }

    private static ParseResult ParseAuto(byte[] raw, ConversionOptions options)
    {
        if (LooksLikeEtsiMdi(raw))
        {
            return ParseEtsi(raw, options, autoDetected: true);
        }

        throw new InvalidDataException("Auto-detection failed. Supported input is ETSI MDI packet stream (use --input-format etsi-mdi).");
    }

    private static ParseResult ParseEtsi(byte[] raw, ConversionOptions options, bool autoDetected)
    {
        var samples = ParseEtsiMdiToIq(raw, options);
        var warning = BuildEtsiWarning(options, autoDetected);
        return new ParseResult(samples, InputFormat.EtsiMdi, 0, warning);
    }

    private static List<IqSample> ParseEtsiMdiToIq(byte[] raw, ConversionOptions options)
    {
        var normalized = NormalizeEtsiProbeBytes(raw);
        var streamPayload = ExtractEtsiStreamPayload(normalized, options.EnabledStreams);
        if (streamPayload.Length == 0)
        {
            var selected = string.Join(',', options.EnabledStreams);
            throw new InvalidDataException($"ETSI MDI stream detected, but no payload was extracted for selected stream tags: {selected}.");
        }

        return options.Profile switch
        {
            ProcessingProfile.DrmRf => DrmRfPipeline.GenerateIq(streamPayload, options),
            _ => MapBitsToQpskSymbols(streamPayload)
        };
    }

    private static string BuildEtsiWarning(ConversionOptions options, bool autoDetected)
    {
        var warnings = new List<string>();
        if (autoDetected)
        {
            warnings.Add("Auto-detected ETSI MDI stream.");
        }

        if (options.Profile == ProcessingProfile.DrmRf)
        {
            warnings.Add("DRM RF profile enabled: OFDM waveform generated via inverse FFT with cyclic prefix.");
        }

        if (options.SampleRate is null)
        {
            const string sampleRateWarning = "No --sample-rate was provided; metadata will not include a physical output sample rate.";
            if (options.ValidationMode == ValidationMode.Strict)
            {
                throw new InvalidOperationException(sampleRateWarning);
            }

            if (options.ValidationMode == ValidationMode.Warn)
            {
                warnings.Add(sampleRateWarning);
            }
        }

        if (options.Profile == ProcessingProfile.Mvp)
        {
            warnings.Add("ETSI payload was mapped to synthetic IQ symbols (MVP mode).");
        }

        return string.Join(' ', warnings);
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

    private static byte[] ExtractEtsiStreamPayload(byte[] raw, IReadOnlyList<string> enabledStreams)
    {
        var output = new List<byte>(Math.Min(raw.Length, 1_048_576));
        foreach (var tag in enabledStreams)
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

    private sealed class SampleSink : IDisposable
    {
        private readonly OutputFormat _format;
        private readonly BinaryWriter? _binaryWriter;
        private readonly StreamWriter? _csvWriter;

        public int SampleCount { get; private set; }

        public SampleSink(string outputPath, OutputFormat format)
        {
            _format = format;
            switch (format)
            {
                case OutputFormat.F32Le:
                case OutputFormat.S16Le:
                    _binaryWriter = new BinaryWriter(File.Create(outputPath));
                    break;
                case OutputFormat.Csv:
                    _csvWriter = new StreamWriter(outputPath, false, Encoding.UTF8);
                    _csvWriter.WriteLine("I,Q");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported output format.");
            }
        }

        public void WriteSample(IqSample sample)
        {
            switch (_format)
            {
                case OutputFormat.F32Le:
                    _binaryWriter!.Write(sample.I);
                    _binaryWriter!.Write(sample.Q);
                    break;
                case OutputFormat.S16Le:
                    _binaryWriter!.Write(FloatToS16(sample.I));
                    _binaryWriter!.Write(FloatToS16(sample.Q));
                    break;
                case OutputFormat.Csv:
                    _csvWriter!.Write(sample.I.ToString("G9", CultureInfo.InvariantCulture));
                    _csvWriter!.Write(',');
                    _csvWriter!.WriteLine(sample.Q.ToString("G9", CultureInfo.InvariantCulture));
                    break;
            }

            SampleCount++;
        }

        public void Dispose()
        {
            _binaryWriter?.Dispose();
            _csvWriter?.Dispose();
        }
    }

    private sealed record ParseResult(List<IqSample> Samples, InputFormat DetectedFormat, int HeaderBytesSkipped, string? Warning);
}


