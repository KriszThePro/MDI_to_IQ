using System.Buffers.Binary;
using System.Numerics;

namespace MDI_to_IQ;

internal static class SelfTestRunner
{
    public static bool Run()
    {
        if (!RunFftRoundTripSelfTest())
        {
            return false;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "mdi_to_iq_selftest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var mdiPath = Path.Combine(tempDir, "input.mdi");
            var outputPath = Path.Combine(tempDir, "output.iq");
            var rfOutputPath = Path.Combine(tempDir, "output_drm_rf.iq");

            const int payloadBytes = 4096;
            const int expectedSampleCount = payloadBytes * 4;

            CreateSyntheticEtsiMdi(mdiPath, payloadBytes);

            var options = new ConversionOptions
            {
                InputPath = mdiPath,
                OutputPath = outputPath,
                InputFormat = InputFormat.Auto,
                OutputFormat = OutputFormat.F32Le,
                Normalize = false,
                SampleRate = 2_000_000
            };

            var rfOptions = new ConversionOptions
            {
                InputPath = mdiPath,
                OutputPath = rfOutputPath,
                InputFormat = InputFormat.EtsiMdi,
                OutputFormat = OutputFormat.F32Le,
                Normalize = false,
                SampleRate = 48_000,
                Profile = ProcessingProfile.DrmRf,
                ValidationMode = ValidationMode.Warn
            };

            var result = MdiConverter.Convert(options);
            var rfResult = MdiConverter.Convert(rfOptions);

            if (result.SampleCount != expectedSampleCount)
            {
                Console.Error.WriteLine($"Self-test failed: expected {expectedSampleCount} samples, got {result.SampleCount}.");
                return false;
            }

            if (result.DetectedInputFormat != InputFormat.EtsiMdi)
            {
                Console.Error.WriteLine($"Self-test failed: expected detected format {InputFormat.EtsiMdi}, got {result.DetectedInputFormat}.");
                return false;
            }

            if (rfResult.SampleCount <= 0)
            {
                Console.Error.WriteLine("Self-test failed: drm-rf conversion produced no samples.");
                return false;
            }

            var expectedRfSamples = DrmRfPipeline.EstimateOutputSampleCount(payloadBytes, rfOptions);
            if (rfResult.SampleCount != expectedRfSamples)
            {
                Console.Error.WriteLine($"Self-test failed: expected {expectedRfSamples} drm-rf samples, got {rfResult.SampleCount}.");
                return false;
            }

            if (rfResult.Warning is null || !rfResult.Warning.Contains("inverse FFT", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("Self-test failed: drm-rf path did not report inverse FFT processing.");
                return false;
            }

            var expectedBytes = expectedSampleCount * 8;
            var outputBytes = new FileInfo(outputPath).Length;
            if (outputBytes != expectedBytes)
            {
                Console.Error.WriteLine($"Self-test failed: expected {expectedBytes} output bytes, got {outputBytes}.");
                return false;
            }

            Console.WriteLine("Self-test passed.");
            return true;
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, true);
            }
            catch
            {
                // Ignore temp cleanup failures.
            }
        }
    }

    private static bool RunFftRoundTripSelfTest()
    {
        var sizes = new[] { 256, 512, 1024 };
        foreach (var size in sizes)
        {
            var input = new Complex[size];
            for (var i = 0; i < input.Length; i++)
            {
                input[i] = new Complex(Math.Sin(i * 0.17), Math.Cos(i * 0.11));
            }

            var spectrum = FftRadix2.Forward(input);
            var reconstructed = FftRadix2.Inverse(spectrum);

            var maxError = 0.0;
            for (var i = 0; i < input.Length; i++)
            {
                var err = Complex.Abs(input[i] - reconstructed[i]);
                if (err > maxError)
                {
                    maxError = err;
                }
            }

            if (maxError > 1e-6)
            {
                Console.Error.WriteLine($"Self-test failed: FFT roundtrip max error {maxError} exceeds tolerance for size {size}.");
                return false;
            }
        }

        return true;
    }

    private static void CreateSyntheticEtsiMdi(string mdiPath, int payloadBytes)
    {
        var payload = new byte[payloadBytes];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 37 + 11) & 0xFF);
        }

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        writer.Write(System.Text.Encoding.ASCII.GetBytes("AF"));
        WriteTag(writer, "*ptr", BuildPtrPayload());
        WriteTag(writer, "dlfc", [0, 0, 0, 1]);
        WriteTag(writer, "str0", payload);

        File.WriteAllBytes(mdiPath, ms.ToArray());
    }

    private static byte[] BuildPtrPayload()
    {
        var payload = new byte[8];
        var ascii = System.Text.Encoding.ASCII.GetBytes("DMDI");
        Array.Copy(ascii, 0, payload, 0, ascii.Length);
        return payload;
    }

    private static void WriteTag(BinaryWriter writer, string tagName, byte[] value)
    {
        writer.Write(System.Text.Encoding.ASCII.GetBytes(tagName));

        Span<byte> lengthBuffer = stackalloc byte[4];
        var bitLength = checked((uint)value.Length * 8u);
        BinaryPrimitives.WriteUInt32BigEndian(lengthBuffer, bitLength);
        writer.Write(lengthBuffer);

        writer.Write(value);

        var pad = value.Length % 4;
        if (pad == 0)
        {
            return;
        }

        for (var i = pad; i < 4; i++)
        {
            writer.Write((byte)0);
        }
    }
}

