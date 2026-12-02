using System.Threading.Tasks;

// The open sea of the Water component: a wind-driven wave spectrum turned into a moving surface with fast Fourier
// transforms (Tessendorf's method).
//
// The spectrum says how much energy the sea has at each wave length and direction. It is the JONSWAP spectrum of a
// wind sea: most energy near one peak wave length, a long tail of shorter and shorter waves, spread around the wind.
// Every cell of a grid in wave-number space is one wave, so a single layer holds thousands of them. Each frame the
// waves are advanced to the current time, and inverse FFTs add them all up into a square tile of water that repeats
// without seams. Several layers of different sizes are added together: a big one for the swells and smaller ones for
// chop, so no repetition can be seen.
//
// Part of the Water package.
sealed class WaterOcean
{
    private const float Gravity = 9.81f;

    // One tile of water: its waves, and this frame's surface.
    public sealed class Layer
    {
        public int N;                    // grid points along each side (a power of two)
        public float Size;               // world units the tile covers before it repeats
        public float WaveLength;         // a typical wave length in this layer, for how soon shallow water stills it

        internal float[] H0Re = [], H0Im = [];     // each wave's starting height and phase
        internal float[] H0cRe = [], H0cIm = [];   // the same for the wave travelling the opposite way, conjugated
        internal float[] Omega = [];               // how fast each wave's phase turns
        internal float[] Kx = [], Kz = [], KInv = [];
        internal readonly float[][] Re = new float[4][], Im = new float[4][];

        // This frame's surface, one entry per grid point. A: height, sideways shift along x, along z, slope along x.
        // B: slope along z, then how much the sideways shift squeezes the surface along x, along z, and across.
        public Vector4[] A = [], B = [];
    }

    public readonly Layer[] Layers;
    public readonly float HeightRms;   // the typical height of the surface above still water
    public readonly float PinchRms;    // the typical squeeze of the surface, before choppiness
    public readonly float PeakLength;

    private readonly float[] _twiddleRe, _twiddleIm;
    private readonly int[] _reversed;

    // peakLength: the wave length carrying the most energy. heightRms: the typical height. windAngle: radians.
    // depth: the water's typical depth, which slows long waves in shallow water.
    public WaterOcean(int n, int layers, float peakLength, float heightRms, float windAngle, float depth, int seed)
    {
        PeakLength = peakLength;
        var random = new Random(seed);

        // The tiles: each about a fifth of the one before, with an uneven ratio so their repeats never line up.
        var sizes = new float[layers];
        for (int i = 0; i < layers; i++) sizes[i] = peakLength * 8f / MathF.Pow(4.7f, i);

        Layers = new Layer[layers];
        double energy = 0.0;
        for (int li = 0; li < layers; li++)
        {
            // Each layer takes its own band of wave lengths, so no wave is counted twice.
            float lowest = li == 0 ? 0f : MathF.Tau * 6f / sizes[li];
            float highest = li == layers - 1 ? float.MaxValue : MathF.Tau * 6f / sizes[li + 1];
            Layers[li] = MakeLayer(n, sizes[li], lowest, highest, peakLength, windAngle, depth, random, ref energy);
            Layers[li].WaveLength = li == 0 ? peakLength : sizes[li] / 6f;
        }

        // Scale the waves so the surface has exactly the asked-for typical height.
        float scale = energy > 0.0 ? (float)(heightRms / Math.Sqrt(energy)) : 0f;
        HeightRms = heightRms;
        double squeeze = 0.0;
        foreach (var layer in Layers)
            for (int i = 0; i < layer.H0Re.Length; i++)
            {
                layer.H0Re[i] *= scale; layer.H0Im[i] *= scale;
                layer.H0cRe[i] *= scale; layer.H0cIm[i] *= scale;
                float k = layer.KInv[i] > 0f ? 1f / layer.KInv[i] : 0f;
                squeeze += (double)k * k * (layer.H0Re[i] * layer.H0Re[i] + layer.H0Im[i] * layer.H0Im[i] +
                                            layer.H0cRe[i] * layer.H0cRe[i] + layer.H0cIm[i] * layer.H0cIm[i]);
            }
        PinchRms = (float)Math.Sqrt(squeeze);

        _twiddleRe = new float[n / 2];
        _twiddleIm = new float[n / 2];
        for (int i = 0; i < n / 2; i++) (_twiddleIm[i], _twiddleRe[i]) = MathF.SinCos(MathF.Tau * i / n);
        _reversed = new int[n];
        int bits = System.Numerics.BitOperations.Log2((uint)n);
        for (int i = 0; i < n; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++) r |= ((i >> b) & 1) << (bits - 1 - b);
            _reversed[i] = r;
        }
    }

    private static Layer MakeLayer(int n, float size, float lowest, float highest, float peakLength, float windAngle,
        float depth, Random random, ref double energy)
    {
        int count = n * n;
        var layer = new Layer
        {
            N = n, Size = size,
            H0Re = new float[count], H0Im = new float[count], H0cRe = new float[count], H0cIm = new float[count],
            Omega = new float[count], Kx = new float[count], Kz = new float[count], KInv = new float[count],
            A = new Vector4[count], B = new Vector4[count],
        };
        for (int i = 0; i < 4; i++)
        {
            layer.Re[i] = new float[count];
            layer.Im[i] = new float[count];
        }

        var re = new float[count];
        var im = new float[count];
        float dk = MathF.Tau / size;
        float peakOmega = MathF.Sqrt(Gravity * MathF.Tau / peakLength);
        for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            {
                int i = z * n + x;
                int mx = x < n / 2 ? x : x - n, mz = z < n / 2 ? z : z - n;
                float kx = mx * dk, kz = mz * dk;
                float k = MathF.Sqrt(kx * kx + kz * kz);
                // Random numbers are drawn for every cell, so a layer looks the same whatever its band.
                float a = Gaussian(random), b = Gaussian(random);
                // The middle row and column of the grid have no mirror image; leaving them out keeps the surface real.
                if (k <= 0f || x == n / 2 || z == n / 2) continue;
                layer.Kx[i] = kx;
                layer.Kz[i] = kz;
                layer.KInv[i] = 1f / k;
                layer.Omega[i] = MathF.Sqrt(Gravity * k * MathF.Tanh(MathF.Min(k * depth, 20f)));
                if (k < lowest || k >= highest) continue;

                float variance = Spectrum(k, MathF.Atan2(kz, kx) - windAngle, peakOmega) * dk * dk;
                float amplitude = MathF.Sqrt(variance / 4f);
                re[i] = a * amplitude;
                im[i] = b * amplitude;
            }

        for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            {
                int i = z * n + x, opposite = (n - z) % n * n + (n - x) % n;
                layer.H0Re[i] = re[i];
                layer.H0Im[i] = im[i];
                layer.H0cRe[i] = re[opposite];
                layer.H0cIm[i] = -im[opposite];
                energy += re[i] * re[i] + im[i] * im[i] + re[opposite] * re[opposite] + im[opposite] * im[opposite];
            }
        return layer;
    }

    // The energy at one wave number and angle from the wind: the JONSWAP spectrum with the usual spreading, narrow
    // for the longest waves and wider for short ones. Only its shape matters; the heights are scaled afterwards.
    private static float Spectrum(float k, float angle, float peakOmega)
    {
        float omega = MathF.Sqrt(Gravity * k);
        float ratio = omega / peakOmega;
        float sigma = ratio <= 1f ? 0.07f : 0.09f;
        float near = MathF.Exp(-(ratio - 1f) * (ratio - 1f) / (2f * sigma * sigma));
        float frequency = MathF.Pow(omega, -5f) * MathF.Exp(-1.25f * MathF.Pow(ratio, -4f)) * MathF.Pow(3.3f, near);

        float spread = Math.Clamp(10f * MathF.Pow(ratio, ratio <= 1f ? 5f : -2.5f), 1f, 10f);
        float half = MathF.Abs(MathF.Cos(angle * 0.5f));
        float direction = MathF.Sqrt(spread + 0.28f) * MathF.Pow(half, 2f * spread);

        // From energy per frequency and angle to energy per square of wave number.
        float result = frequency * direction * (Gravity / (2f * omega)) / k;
        return float.IsFinite(result) ? result : 0f;
    }

    private static float Gaussian(Random random)
    {
        double u = 1.0 - random.NextDouble(), v = random.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u)) * Math.Cos(Math.Tau * v));
    }

    // Works out every layer's surface at a time, in seconds.
    public void Update(double time)
    {
        foreach (var layer in Layers)
        {
            Spectra(layer, time);
            var l = layer;
            Parallel.For(0, 4, field => Inverse(l.Re[field], l.Im[field], l.N));

            var a = layer.A;
            var b = layer.B;
            for (int i = 0; i < a.Length; i++)
            {
                a[i] = new Vector4(layer.Re[0][i], layer.Im[0][i], layer.Re[1][i], layer.Im[1][i]);
                b[i] = new Vector4(layer.Re[2][i], layer.Im[2][i], layer.Re[3][i], layer.Im[3][i]);
            }
        }
    }

    // Advances each wave to the time, and from its height writes down what the sideways shift, slopes and squeeze are
    // made of. Every result is a real number, so two share each transform: one in the real part, one in the imaginary.
    private static void Spectra(Layer layer, double time)
    {
        int n = layer.N;
        float[] re0 = layer.Re[0], im0 = layer.Im[0], re1 = layer.Re[1], im1 = layer.Im[1];
        float[] re2 = layer.Re[2], im2 = layer.Im[2], re3 = layer.Re[3], im3 = layer.Im[3];
        Parallel.For(0, n, z =>
        {
            for (int i = z * n; i < (z + 1) * n; i++)
            {
                var (sin, cos) = MathF.SinCos((float)(layer.Omega[i] * time % Math.Tau));
                // h = h0 e^(-i w t) + h0c e^(i w t)
                float hr = layer.H0Re[i] * cos + layer.H0Im[i] * sin + layer.H0cRe[i] * cos - layer.H0cIm[i] * sin;
                float hi = layer.H0Im[i] * cos - layer.H0Re[i] * sin + layer.H0cIm[i] * cos + layer.H0cRe[i] * sin;

                float kx = layer.Kx[i], kz = layer.Kz[i], inv = layer.KInv[i];
                float ux = kx * inv, uz = kz * inv;
                // height h, shift (i k/|k| h), slope (i k h), squeeze (-k k/|k| h)
                float dxr = -ux * hi, dxi = ux * hr;
                float dzr = -uz * hi, dzi = uz * hr;
                float sxr = -kx * hi, sxi = kx * hr;
                float szr = -kz * hi, szi = kz * hr;
                float xx = -kx * ux, zz = -kz * uz, xz = -kx * uz;
                float xxr = xx * hr, xxi = xx * hi;
                float zzr = zz * hr, zzi = zz * hi;
                float xzr = xz * hr, xzi = xz * hi;

                re0[i] = hr - dxi; im0[i] = hi + dxr;
                re1[i] = dzr - sxi; im1[i] = dzi + sxr;
                re2[i] = szr - xxi; im2[i] = szi + xxr;
                re3[i] = zzr - xzi; im3[i] = zzi + xzr;
            }
        });
    }

    // An inverse FFT of a square grid, without dividing by its size: each output is the sum of every wave there.
    private void Inverse(float[] re, float[] im, int n)
    {
        for (int row = 0; row < n; row++) AlongRow(re, im, row * n, n);
        DownColumns(re, im, n);
    }

    private void AlongRow(float[] re, float[] im, int start, int n)
    {
        for (int i = 0; i < n; i++)
        {
            int j = _reversed[i];
            if (j <= i) continue;
            (re[start + i], re[start + j]) = (re[start + j], re[start + i]);
            (im[start + i], im[start + j]) = (im[start + j], im[start + i]);
        }
        for (int length = 2; length <= n; length *= 2)
        {
            int half = length / 2, step = n / length;
            for (int block = start; block < start + n; block += length)
                for (int i = 0; i < half; i++)
                {
                    float wr = _twiddleRe[i * step], wi = _twiddleIm[i * step];
                    int a = block + i, b = a + half;
                    float br = re[b] * wr - im[b] * wi, bi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - br; im[b] = im[a] - bi;
                    re[a] += br; im[a] += bi;
                }
        }
    }

    // The same down every column at once: whole rows are combined, several columns at a time with SIMD vectors.
    private void DownColumns(float[] re, float[] im, int n)
    {
        for (int i = 0; i < n; i++)
        {
            int j = _reversed[i];
            if (j <= i) continue;
            for (int x = 0; x < n; x++)
            {
                (re[i * n + x], re[j * n + x]) = (re[j * n + x], re[i * n + x]);
                (im[i * n + x], im[j * n + x]) = (im[j * n + x], im[i * n + x]);
            }
        }
        int lanes = Vector<float>.Count;
        for (int length = 2; length <= n; length *= 2)
        {
            int half = length / 2, step = n / length;
            for (int block = 0; block < n; block += length)
                for (int i = 0; i < half; i++)
                {
                    float wr = _twiddleRe[i * step], wi = _twiddleIm[i * step];
                    int a = (block + i) * n, b = a + half * n;
                    int x = 0;
                    for (; x <= n - lanes; x += lanes)
                    {
                        var ar = new Vector<float>(re, a + x);
                        var ai = new Vector<float>(im, a + x);
                        var xr = new Vector<float>(re, b + x);
                        var xi = new Vector<float>(im, b + x);
                        var br = xr * wr - xi * wi;
                        var bi = xr * wi + xi * wr;
                        (ar + br).CopyTo(re, a + x);
                        (ai + bi).CopyTo(im, a + x);
                        (ar - br).CopyTo(re, b + x);
                        (ai - bi).CopyTo(im, b + x);
                    }
                    for (; x < n; x++)
                    {
                        float br = re[b + x] * wr - im[b + x] * wi, bi = re[b + x] * wi + im[b + x] * wr;
                        re[b + x] = re[a + x] - br; im[b + x] = im[a + x] - bi;
                        re[a + x] += br; im[a + x] += bi;
                    }
                }
        }
    }
}
