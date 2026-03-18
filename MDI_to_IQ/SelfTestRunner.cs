using System.Buffers.Binary;

namespace MDI_to_IQ;

internal static class SelfTestRunner
{
    public static bool Run()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "mdi_to_iq_selftest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var mdiPath = Path.Combine(tempDir, "input.mdi");
            var outputPath = Path.Combine(tempDir, "output.iq");

            const int headerBytes = 64;
            const int sampleCount = 4096;

            CreateSyntheticMdiS16(mdiPath, headerBytes, sampleCount);

            var options = new ConversionOptions
            {
                InputPath = mdiPath,
                OutputPath = outputPath,
                InputFormat = InputFormat.S16Le,
                OutputFormat = OutputFormat.F32Le,
                HeaderBytes = headerBytes,
                Normalize = false,
                SampleRate = 2_000_000
            };

            var result = MdiConverter.Convert(options);

            if (result.SampleCount != sampleCount)
            {
                Console.Error.WriteLine($"Self-test failed: expected {sampleCount} samples, got {result.SampleCount}.");
                return false;
            }

            var expectedBytes = sampleCount * 8;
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

    private static void CreateSyntheticMdiS16(string mdiPath, int headerBytes, int sampleCount)
    {
        var data = new byte[headerBytes + sampleCount * 4];

        var headerText = System.Text.Encoding.ASCII.GetBytes("MDI_SYNTHETIC_TEST_HEADER");
        Array.Copy(headerText, data, Math.Min(headerText.Length, headerBytes));

        for (var n = 0; n < sampleCount; n++)
        {
            var t = (float)n / sampleCount;
            var iSample = (short)Math.Round(Math.Sin(2 * Math.PI * 5 * t) * 30000);
            var qSample = (short)Math.Round(Math.Cos(2 * Math.PI * 5 * t) * 30000);
            var baseIx = headerBytes + n * 4;
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(baseIx, 2), iSample);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(baseIx + 2, 2), qSample);
        }

        File.WriteAllBytes(mdiPath, data);
    }
}

