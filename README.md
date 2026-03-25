# MDI to IQ Converter

Small .NET CLI tool that converts `.mdi` files into IQ sample files.

## What this converter supports

- ETSI TS 102 820 MDI packet streams (`etsi-mdi`) with `str0..str3` TAG payload extraction
- Optional output normalization (`--normalize`, currently disabled in low-memory streaming mode)
- `auto` mode is ETSI-focused and detects AF/TAG MDI streams
- Configurable DRM-side parameters via CLI: robustness mode, occupancy, profile, validation mode, selected stream tags, and sample rate metadata

Use `--input-format etsi-mdi` for explicit ETSI conversion, or `auto` for detection.

Note: ETSI DRM MDI streams are multiplex transport data, not native RF IQ. In `mvp` profile the tool maps extracted `str0..str3` payload bits to synthetic QPSK symbols. In `drm-rf` profile it builds an OFDM waveform with deterministic pilot carriers, runs inverse FFT (IFFT), and inserts cyclic prefix.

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
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\__TEST_FILES__\mf.pcap.kimenet.mdi --output .\output_etsi.iq --input-format etsi-mdi --output-format f32le --sample-rate 48000 --robustness-mode b --occupancy 10k --profile mvp --validation warn --streams str0,str1
```

Auto-detect ETSI example:

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\__TEST_FILES__\mf.pcap.kimenet.mdi --output .\output_auto.iq --input-format auto --output-format f32le
```

DRM RF profile example (OFDM + IFFT):

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --input .\__TEST_FILES__\mf.pcap.kimenet.mdi --output .\output_drm_rf.iq --input-format etsi-mdi --profile drm-rf --validation strict --sample-rate 48000 --robustness-mode b --occupancy 10k
```

## Self-test

```powershell
dotnet run --project .\MDI_to_IQ\MDI_to_IQ.csproj -- --self-test
```

The converter writes a sidecar metadata file next to output (for example `output.iq.json`). For `drm-rf`, metadata includes FFT size, active carriers, pilot spacing/count, data carriers per symbol, and cyclic prefix length.

