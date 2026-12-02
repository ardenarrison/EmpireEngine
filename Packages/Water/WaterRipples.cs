// Ripples and wakes: rings and V-shaped trails that spread from whatever touches the water, on top of the open sea.
//
// The water is a grid of heights moved by the wave equation: each cell is pulled toward the average of its neighbors
// and keeps its speed. An object in the water presses a dent where it is. When it moves, the dent it leaves behind is
// filled back in and a new one is pressed, and the difference spreads out: nothing happens around a still object, a
// bobbing one makes rings, and a moving one leaves a wake.
//
// Positions are in the plane's own axes, in world units. Part of the Water package.
sealed class WaterRipples
{
    private const float Speed = 1.6f;         // how fast ripples travel, world units per second
    private const float Step = 1f / 60f;      // the simulation always advances by this much
    private const float Lifetime = 2.5f;      // seconds for a ripple to fade to about a third
    private const int Border = 10;            // cells along each edge that soak waves up, so none bounce back

    // A round dent: where it is, how wide, and how deep (negative raises the water).
    public readonly record struct Stamp(float X, float Z, float Radius, float Depth);

    public readonly int Width, Length;        // cells
    public readonly float MinX, MinZ, Cell;
    private float[] _now, _before, _next;
    private readonly float[] _soak;
    private readonly bool[] _solid;           // cells where land or a still object stands: waves bounce off them
    private float _owed;
    public bool Active { get; private set; }  // false while the water is perfectly still, so it costs nothing

    public float[] Heights => _now;

    public WaterRipples(float minX, float minZ, float sizeX, float sizeZ)
    {
        MinX = minX;
        MinZ = minZ;
        // Fine enough for small objects, but no finer than the waves can cross in one step, and at most 384 cells a side.
        Cell = MathF.Max(MathF.Max(sizeX, sizeZ) / 383f, Speed * Step / 0.6f);
        Width = Math.Clamp((int)MathF.Ceiling(sizeX / Cell) + 1, 4, 384);
        Length = Math.Clamp((int)MathF.Ceiling(sizeZ / Cell) + 1, 4, 384);
        _now = new float[Width * Length];
        _before = new float[Width * Length];
        _next = new float[Width * Length];
        _soak = new float[Width * Length];
        _solid = new bool[Width * Length];
        float fade = MathF.Exp(-Step / Lifetime);
        for (int z = 0; z < Length; z++)
            for (int x = 0; x < Width; x++)
            {
                int edge = Math.Min(Math.Min(x, Width - 1 - x), Math.Min(z, Length - 1 - z));
                float inside = Math.Clamp(edge / (float)Border, 0f, 1f);
                _soak[z * Width + x] = fade * (0.85f + 0.15f * inside);
            }
    }

    // Says which cells are solid, from a test of a position.
    public void SetSolid(Func<float, float, bool> solid)
    {
        for (int z = 0; z < Length; z++)
            for (int x = 0; x < Width; x++)
            {
                int i = z * Width + x;
                _solid[i] = solid(MinX + x * Cell, MinZ + z * Cell);
                if (_solid[i]) _now[i] = _before[i] = _next[i] = 0f;
            }
    }

    // Presses a dent into the water. It is applied to both the current and the earlier heights, which sets the water's
    // shape without throwing it: the wave equation then lets it spread.
    public void Press(Stamp stamp)
    {
        if (stamp.Depth == 0f || !float.IsFinite(stamp.Depth) || !float.IsFinite(stamp.X) || !float.IsFinite(stamp.Z)) return;
        float radius = MathF.Max(stamp.Radius, Cell * 1.5f);
        // A dent narrower than the grid can show is spread wider and made shallower, moving the same amount of water.
        float depth = stamp.Depth * MathF.Min(1f, stamp.Radius * stamp.Radius / (radius * radius) * 2f);
        int x0 = Math.Max(1, (int)((stamp.X - radius - MinX) / Cell)), x1 = Math.Min(Width - 2, (int)((stamp.X + radius - MinX) / Cell) + 1);
        int z0 = Math.Max(1, (int)((stamp.Z - radius - MinZ) / Cell)), z1 = Math.Min(Length - 2, (int)((stamp.Z + radius - MinZ) / Cell) + 1);
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
            {
                float dx = MinX + x * Cell - stamp.X, dz = MinZ + z * Cell - stamp.Z;
                float d = (dx * dx + dz * dz) / (radius * radius);
                if (d >= 1f || _solid[z * Width + x]) continue;
                float push = depth * (1f - d) * (1f - d);
                _now[z * Width + x] -= push;
                _before[z * Width + x] -= push;
                Active = true;
            }
    }

    // Moves the ripples on by dt seconds, in fixed steps.
    public void Advance(float dt)
    {
        if (!Active) { _owed = 0f; return; }
        _owed = MathF.Min(_owed + dt, Step * 4f);   // a long frame doesn't make the next one longer still
        float courant = Speed * Step / Cell;
        float c = courant * courant;
        float largest = 0f;
        while (_owed >= Step)
        {
            _owed -= Step;
            largest = 0f;
            for (int z = 1; z < Length - 1; z++)
                for (int x = 1; x < Width - 1; x++)
                {
                    int i = z * Width + x;
                    if (_solid[i]) { _next[i] = 0f; continue; }
                    float h = _now[i];
                    float moved = h - _before[i];
                    // A solid neighbor counts as moving just like this cell, which sends the wave back.
                    int west = i - 1, east = i + 1, north = i - Width, south = i + Width;
                    bool w = _solid[west], e = _solid[east], n = _solid[north], so = _solid[south];
                    float pull = (w ? h : _now[west]) + (e ? h : _now[east]) + (n ? h : _now[north]) + (so ? h : _now[south]) - 4f * h;
                    // A little smoothing of the speed stops cell-sized noise from building up.
                    float around = ((w ? moved : _now[west] - _before[west]) + (e ? moved : _now[east] - _before[east]) +
                                    (n ? moved : _now[north] - _before[north]) + (so ? moved : _now[south] - _before[south])) * 0.25f;
                    float next = h + (moved + (around - moved) * 0.04f) * _soak[i] + c * pull;
                    _next[i] = next * (0.998f + 0.002f * _soak[i]);
                    largest = MathF.Max(largest, MathF.Abs(next));
                }
            // The edges follow their neighbors.
            for (int x = 0; x < Width; x++)
            {
                _next[x] = _next[x + Width] * 0.5f;
                _next[(Length - 1) * Width + x] = _next[(Length - 2) * Width + x] * 0.5f;
            }
            for (int z = 0; z < Length; z++)
            {
                _next[z * Width] = _next[z * Width + 1] * 0.5f;
                _next[z * Width + Width - 1] = _next[z * Width + Width - 2] * 0.5f;
            }
            (_before, _now, _next) = (_now, _next, _before);
            if (largest < 2e-4f)
            {
                Array.Clear(_now);
                Array.Clear(_before);
                Active = false;
                _owed = 0f;
                break;
            }
        }
    }

    // The ripple height and its slopes at a position.
    public void Sample(float x, float z, out float height, out float slopeX, out float slopeZ)
    {
        float fx = (x - MinX) / Cell, fz = (z - MinZ) / Cell;
        int ix = Math.Clamp((int)fx, 0, Width - 2), iz = Math.Clamp((int)fz, 0, Length - 2);
        float tx = Math.Clamp(fx - ix, 0f, 1f), tz = Math.Clamp(fz - iz, 0f, 1f);
        int i = iz * Width + ix;
        float h00 = _now[i], h10 = _now[i + 1], h01 = _now[i + Width], h11 = _now[i + Width + 1];
        float low = h00 + (h10 - h00) * tx, high = h01 + (h11 - h01) * tx;
        height = low + (high - low) * tz;
        slopeX = ((h10 - h00) * (1f - tz) + (h11 - h01) * tz) / Cell;
        slopeZ = (high - low) / Cell;
    }
}
