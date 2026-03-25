namespace MDI_to_IQ;

class Program
{
    static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            PrintHelp();
            return 0;
        }

        if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
        {
            return SelfTestRunner.Run() ? 0 : 1;
        }

        ConversionOptions options;

        try
        {
            options = ArgumentParser.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Argument error: {ex.Message}");
            Console.Error.WriteLine("Use --help for usage.");
            return 1;
        }

        try
        {
            var result = MdiConverter.Convert(options);

            Console.WriteLine($"Converted {result.SampleCount:N0} IQ samples.");
            Console.WriteLine($"Input format: {result.DetectedInputFormat}");
            Console.WriteLine($"Header bytes skipped: {result.HeaderBytesSkipped}");
            Console.WriteLine($"Output file: {result.OutputPath}");
            Console.WriteLine($"Metadata: {result.MetadataPath}");

            if (!string.IsNullOrWhiteSpace(result.Warning))
            {
                Console.WriteLine($"Warning: {result.Warning}");
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Conversion failed: {ex.Message}");
            return 1;
        }
    }

    private static void PrintHelp()
    {
        Console.WriteLine("MDI to IQ converter");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  MDI_to_IQ --input <file.mdi> --output <file.iq> [options]");
        Console.WriteLine();
        Console.WriteLine("Required:");
        Console.WriteLine("  --input <path>         Input .mdi file path");
        Console.WriteLine("  --output <path>        Output IQ file path");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --input-format <auto,etsi-mdi>   Input sample format (default: auto)");
        Console.WriteLine("  --output-format <f32le,s16le,csv>        Output sample format (default: f32le)");
        Console.WriteLine("  --robustness-mode <a,b,c,d>      DRM robustness mode metadata (default: b)");
        Console.WriteLine("  --occupancy <4.5k,5k,9k,10k,18k,20k>    DRM occupancy metadata (default: 10k)");
        Console.WriteLine("  --profile <mvp,drm-rf>           Processing profile (default: mvp)");
        Console.WriteLine("  --validation <off,warn,strict>   Validation strictness (default: warn)");
        Console.WriteLine("  --streams <str0,str1,str2,str3>  Stream tags to extract (default: all)");
        Console.WriteLine("  --normalize             Normalize peak amplitude to 1.0 (currently unavailable in low-memory streaming mode)");
        Console.WriteLine("  --sample-rate <Hz>      Sample rate stored in metadata sidecar");
        Console.WriteLine("  --self-test             Run built-in synthetic conversion test");
        Console.WriteLine("  --help                  Show this help");
    }
}