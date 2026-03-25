using System.Numerics;

namespace MDI_to_IQ;

internal static class DrmRfPipeline
{
    public static List<IqSample> GenerateIq(byte[] payload, ConversionOptions options)
    {
        var profile = GetProfile(options.Occupancy, options.RobustnessMode);
        var qpskSymbols = MapPayloadToQpskSymbols(payload);
        var ofdmSymbols = BuildOfdmSymbols(qpskSymbols, profile);
        var timeDomain = OfdmToTimeDomain(ofdmSymbols, profile.CyclicPrefixLength);

        var samples = new List<IqSample>(timeDomain.Count);
        foreach (var c in timeDomain)
        {
            samples.Add(new IqSample((float)c.Real, (float)c.Imaginary));
        }

        return samples;
    }

    public static DrmRfProfileSettings GetProfileSettings(ConversionOptions options)
    {
        return GetProfile(options.Occupancy, options.RobustnessMode);
    }

    public static int EstimateOutputSampleCount(int payloadByteCount, ConversionOptions options)
    {
        if (payloadByteCount <= 0)
        {
            return 0;
        }

        var profile = GetProfile(options.Occupancy, options.RobustnessMode);
        var qpskCount = payloadByteCount * 4;
        var symbolCount = (qpskCount + profile.DataCarriersPerSymbol - 1) / profile.DataCarriersPerSymbol;
        return checked(symbolCount * (profile.FftSize + profile.CyclicPrefixLength));
    }

    public static DrmRfStreamModulator CreateStreamModulator(ConversionOptions options, Action<IqSample> emitSample)
    {
        var profile = GetProfile(options.Occupancy, options.RobustnessMode);
        return new DrmRfStreamModulator(profile, emitSample);
    }

    private static DrmRfProfileSettings GetProfile(DrmOccupancy occupancy, DrmRobustnessMode mode)
    {
        var fftSize = occupancy switch
        {
            DrmOccupancy.Khz45 => 256,
            DrmOccupancy.Khz5 => 256,
            DrmOccupancy.Khz9 => 512,
            DrmOccupancy.Khz10 => 512,
            DrmOccupancy.Khz18 => 1024,
            DrmOccupancy.Khz20 => 1024,
            _ => 512
        };

        var activeCarriers = fftSize / 4;
        var pilotSpacing = 16;
        var pilotCount = Math.Max(1, activeCarriers / pilotSpacing);
        var dataCarriers = Math.Max(1, activeCarriers - pilotCount);
        var cpDiv = mode switch
        {
            DrmRobustnessMode.A => 4,
            DrmRobustnessMode.B => 8,
            DrmRobustnessMode.C => 16,
            _ => 32
        };

        var cpLength = Math.Max(1, fftSize / cpDiv);
        return new DrmRfProfileSettings(fftSize, activeCarriers, pilotSpacing, pilotCount, dataCarriers, cpLength);
    }

    private static List<Complex> MapPayloadToQpskSymbols(byte[] payload)
    {
        var symbols = new List<Complex>(payload.Length * 4);
        const double amp = 0.7071067811865476;

        foreach (var b in payload)
        {
            for (var shift = 6; shift >= 0; shift -= 2)
            {
                var bits = (b >> shift) & 0x03;
                symbols.Add(bits switch
                {
                    0 => new Complex(amp, amp),
                    1 => new Complex(-amp, amp),
                    2 => new Complex(amp, -amp),
                    _ => new Complex(-amp, -amp)
                });
            }
        }

        return symbols;
    }

    private static List<Complex[]> BuildOfdmSymbols(List<Complex> qpsk, DrmRfProfileSettings profile)
    {
        var symbols = new List<Complex[]>();
        var halfCarriers = profile.ActiveCarriers / 2;
        var idx = 0;
        var symbolIndex = 0;

        while (idx < qpsk.Count)
        {
            var freq = new Complex[profile.FftSize];
            var mappedThisSymbol = 0;

            for (var k = 0; k < halfCarriers; k++)
            {
                var bin = 1 + k;
                if (IsPilotCarrier(k, profile.PilotSpacing))
                {
                    freq[bin] = GetPilotValue(symbolIndex, k);
                    continue;
                }

                if (idx < qpsk.Count)
                {
                    // Positive frequency bins start at index 1 (DC is at index 0).
                    freq[bin] = qpsk[idx++];
                    mappedThisSymbol++;
                }
            }

            for (var k = 0; k < halfCarriers; k++)
            {
                var mirroredCarrierIndex = halfCarriers + k;
                var bin = profile.FftSize - halfCarriers + k;
                if (IsPilotCarrier(mirroredCarrierIndex, profile.PilotSpacing))
                {
                    freq[bin] = GetPilotValue(symbolIndex, mirroredCarrierIndex);
                    continue;
                }

                if (idx < qpsk.Count)
                {
                    // Negative frequencies are stored at the end of the FFT vector.
                    freq[bin] = qpsk[idx++];
                    mappedThisSymbol++;
                }
            }

            if (mappedThisSymbol == 0)
            {
                break;
            }

            symbols.Add(freq);
            symbolIndex++;
        }

        return symbols;
    }

    private static bool IsPilotCarrier(int carrierIndex, int pilotSpacing)
    {
        return carrierIndex % pilotSpacing == 0;
    }

    private static Complex GetPilotValue(int symbolIndex, int carrierIndex)
    {
        var parity = (symbolIndex + carrierIndex) & 1;
        return parity == 0 ? Complex.One : -Complex.One;
    }

    private static List<Complex> OfdmToTimeDomain(List<Complex[]> freqSymbols, int cpLength)
    {
        var output = new List<Complex>(freqSymbols.Count * (freqSymbols[0].Length + cpLength));

        foreach (var freq in freqSymbols)
        {
            var time = FftRadix2.Inverse(freq);
            var fftSize = time.Length;

            for (var i = fftSize - cpLength; i < fftSize; i++)
            {
                output.Add(time[i]);
            }

            output.AddRange(time);
        }

        return output;
    }
}

internal sealed class DrmRfStreamModulator
{
    private readonly DrmRfProfileSettings _profile;
    private readonly Action<IqSample> _emitSample;
    private readonly Complex[] _freq;
    private readonly int _halfCarriers;

    private int _symbolIndex;
    private int _carrierIndex;
    private int _mappedDataInCurrentSymbol;

    public DrmRfStreamModulator(DrmRfProfileSettings profile, Action<IqSample> emitSample)
    {
        _profile = profile;
        _emitSample = emitSample;
        _freq = new Complex[profile.FftSize];
        _halfCarriers = profile.ActiveCarriers / 2;
    }

    public void ConsumePayloadSpan(ReadOnlySpan<byte> payload)
    {
        foreach (var b in payload)
        {
            for (var shift = 6; shift >= 0; shift -= 2)
            {
                var bits = (b >> shift) & 0x03;
                var qpsk = bits switch
                {
                    0 => new Complex(0.7071067811865476, 0.7071067811865476),
                    1 => new Complex(-0.7071067811865476, 0.7071067811865476),
                    2 => new Complex(0.7071067811865476, -0.7071067811865476),
                    _ => new Complex(-0.7071067811865476, -0.7071067811865476)
                };

                AddDataCarrier(qpsk);
            }
        }
    }

    public void Complete()
    {
        if (_mappedDataInCurrentSymbol == 0)
        {
            return;
        }

        FillRemainingCarriersWithPilotsAndZeros();
        EmitCurrentSymbol();
    }

    private void AddDataCarrier(Complex value)
    {
        while (_carrierIndex < _profile.ActiveCarriers && IsPilotCarrier(_carrierIndex))
        {
            SetCarrier(_carrierIndex, GetPilotValue(_symbolIndex, _carrierIndex));
            _carrierIndex++;
        }

        if (_carrierIndex >= _profile.ActiveCarriers)
        {
            EmitCurrentSymbol();
        }

        while (_carrierIndex < _profile.ActiveCarriers && IsPilotCarrier(_carrierIndex))
        {
            SetCarrier(_carrierIndex, GetPilotValue(_symbolIndex, _carrierIndex));
            _carrierIndex++;
        }

        SetCarrier(_carrierIndex, value);
        _carrierIndex++;
        _mappedDataInCurrentSymbol++;

        if (_carrierIndex >= _profile.ActiveCarriers)
        {
            EmitCurrentSymbol();
        }
    }

    private void FillRemainingCarriersWithPilotsAndZeros()
    {
        while (_carrierIndex < _profile.ActiveCarriers)
        {
            if (IsPilotCarrier(_carrierIndex))
            {
                SetCarrier(_carrierIndex, GetPilotValue(_symbolIndex, _carrierIndex));
            }
            else
            {
                SetCarrier(_carrierIndex, Complex.Zero);
            }

            _carrierIndex++;
        }
    }

    private bool IsPilotCarrier(int carrierIndex)
    {
        return carrierIndex % _profile.PilotSpacing == 0;
    }

    private void SetCarrier(int carrierIndex, Complex value)
    {
        var bin = carrierIndex < _halfCarriers
            ? 1 + carrierIndex
            : _profile.FftSize - _halfCarriers + (carrierIndex - _halfCarriers);
        _freq[bin] = value;
    }

    private void EmitCurrentSymbol()
    {
        var time = FftRadix2.Inverse(_freq);

        for (var i = _profile.FftSize - _profile.CyclicPrefixLength; i < _profile.FftSize; i++)
        {
            _emitSample(new IqSample((float)time[i].Real, (float)time[i].Imaginary));
        }

        for (var i = 0; i < _profile.FftSize; i++)
        {
            _emitSample(new IqSample((float)time[i].Real, (float)time[i].Imaginary));
        }

        Array.Clear(_freq, 0, _freq.Length);
        _carrierIndex = 0;
        _mappedDataInCurrentSymbol = 0;
        _symbolIndex++;
    }

    private static Complex GetPilotValue(int symbolIndex, int carrierIndex)
    {
        return ((symbolIndex + carrierIndex) & 1) == 0 ? Complex.One : -Complex.One;
    }
}

internal readonly record struct DrmRfProfileSettings(
    int FftSize,
    int ActiveCarriers,
    int PilotSpacing,
    int PilotCarrierCount,
    int DataCarriersPerSymbol,
    int CyclicPrefixLength);


