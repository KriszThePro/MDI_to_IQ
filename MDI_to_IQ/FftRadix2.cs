using System.Numerics;

namespace MDI_to_IQ;

internal static class FftRadix2
{
    public static Complex[] Forward(IReadOnlyList<Complex> input)
    {
        return Transform(input, inverse: false);
    }

    public static Complex[] Inverse(IReadOnlyList<Complex> input)
    {
        return Transform(input, inverse: true);
    }

    private static Complex[] Transform(IReadOnlyList<Complex> input, bool inverse)
    {
        var n = input.Count;
        if (n <= 0 || (n & (n - 1)) != 0)
        {
            throw new ArgumentException("FFT length must be a power of two.", nameof(input));
        }

        var data = new Complex[n];
        for (var i = 0; i < n; i++)
        {
            data[BitReverse(i, n)] = input[i];
        }

        var sign = inverse ? 1.0 : -1.0;

        for (var len = 2; len <= n; len <<= 1)
        {
            var half = len >> 1;
            var angleStep = sign * 2.0 * Math.PI / len;

            for (var baseIx = 0; baseIx < n; baseIx += len)
            {
                for (var k = 0; k < half; k++)
                {
                    var angle = k * angleStep;
                    var twiddle = new Complex(Math.Cos(angle), Math.Sin(angle));
                    var even = data[baseIx + k];
                    var odd = data[baseIx + k + half] * twiddle;
                    data[baseIx + k] = even + odd;
                    data[baseIx + k + half] = even - odd;
                }
            }
        }

        if (inverse)
        {
            var invN = 1.0 / n;
            for (var i = 0; i < n; i++)
            {
                data[i] *= invN;
            }
        }

        return data;
    }

    private static int BitReverse(int value, int n)
    {
        var bits = 0;
        while ((1 << bits) < n)
        {
            bits++;
        }

        var reversed = 0;
        for (var i = 0; i < bits; i++)
        {
            reversed = (reversed << 1) | ((value >> i) & 1);
        }

        return reversed;
    }
}

