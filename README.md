# MDI to IQ Converter

Small .NET CLI tool that converts `.mdi` files into IQ sample files.

## What this converter supports

- ETSI TS 102 820 MDI packet streams (`etsi-mdi`) with `str0..str3` TAG payload extraction
- Optional output normalization (`--normalize`)
- `auto` mode is ETSI-focused and detects AF/TAG MDI streams

Use `--input-format etsi-mdi` for explicit ETSI conversion, or `auto` for detection.

Note: ETSI DRM MDI streams are multiplex transport data, not native RF IQ. In `etsi-mdi` (or `auto` when detected), this tool currently generates an MVP synthetic IQ stream by mapping extracted `str0..str3` payload bits to QPSK symbols.

## Build

```powershell
dotnet build .\MDI_to_IQ.sln
```

## Usage

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\input.mdi --output .\output.iq
```

Explicit ETSI format example:

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\__TEST_FILES__\mf.pcap.kimenet.mdi --output .\output_etsi.iq --input-format etsi-mdi --output-format f32le
```

Auto-detect ETSI example:

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\__TEST_FILES__\mf.pcap.kimenet.mdi --output .\output_auto.iq --input-format auto --output-format f32le
```

CSV output example:

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\input.mdi --output .\output.csv --input-format text --output-format csv
```

## Self-test

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --self-test
```

The converter writes a sidecar metadata file next to output (for example `output.iq.json`). In MVP mode, ETSI payload bits are mapped to synthetic QPSK-like IQ symbols.

