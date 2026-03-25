# MDI to IQ Converter

Small .NET CLI tool that converts `.mdi` files into IQ sample files.

## What this converter supports

- Text `.mdi` containing `I,Q` (or whitespace/semicolon separated) pairs
- Binary interleaved `int16` IQ (`s16le`)
- Binary interleaved `float32` IQ (`f32le`)
- Optional fixed header skipping with `--header-bytes`
- Optional output normalization (`--normalize`)
- Safer `auto` mode: text is only accepted when enough valid IQ lines are parsed, otherwise binary alignment candidates are tried

Because `.mdi` is not a universal standard, you may need to set `--input-format` and `--header-bytes` for your device's exact layout.

## Build

```powershell
dotnet build .\MDI_to_IQ.sln
```

## Usage

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\input.mdi --output .\output.iq
```

Explicit format example:

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\input.mdi --output .\output.iq --input-format s16le --header-bytes 64 --output-format f32le --normalize --sample-rate 2000000
```

CSV output example:

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\input.mdi --output .\output.csv --input-format text --output-format csv
```

## Self-test

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --self-test
```

The converter writes a sidecar metadata file next to output (for example `output.iq.json`).

