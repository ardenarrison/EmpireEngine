using System.Threading.Tasks;
using Engine.Core.Assets;

// What the water meets: the terrain, and every still object, laid out on a grid over the water. For each cell it knows
// how deep the water is there (from the highest ground or solid under the surface), or that something stands up through
// the surface, and how far the nearest such shore is.
//
// It is worked out from the shapes' own triangles, so a rock, a pier's posts or a hollow island count as the shapes they
// are, whether or not they have colliders.
//
// Positions are in the water plane's own axes, in world units, with height 0 at the still surface. Part of the Water
// package.
sealed class WaterBed
{
    public const float NoBottom = 1000f;   // the depth where nothing is under the water

    private const float Thin = 0.01f;      // heights closer than this count as the same
    private const int MaxTriangles = 400_000;   // a bigger model is taken as the box around it

    public readonly int Width, Length;     // cells
    public readonly float MinX, MinZ, CellX, CellZ;

    public readonly float[] Depth;         // water depth; 0 or less where something stands out of the water
    public readonly float[] Shore;         // distance to the nearest such place
    public bool Anything { get; private set; }   // false when there is nothing under or in the water at all
    public bool AnyShore { get; private set; }

    // One shape's lowest and highest surface in each cell it covers.
    public sealed class Print
    {
        internal readonly List<(int Cell, float Low, float High)> Cells = new();
        internal float Lowest = float.MaxValue;
    }

    private readonly float[] _low, _high;      // working space for one shape
    private readonly List<int> _touched = new();

    public WaterBed(float minX, float minZ, float sizeX, float sizeZ)
    {
        MinX = minX;
        MinZ = minZ;
        float fine = MathF.Max(MathF.Max(sizeX, sizeZ) / 319f, 0.08f);
        Width = Math.Clamp((int)MathF.Ceiling(sizeX / fine) + 1, 8, 320);
        Length = Math.Clamp((int)MathF.Ceiling(sizeZ / fine) + 1, 8, 320);
        CellX = sizeX / (Width - 1);
        CellZ = sizeZ / (Length - 1);
        Depth = new float[Width * Length];
        Shore = new float[Width * Length];
        _low = new float[Width * Length];
        _high = new float[Width * Length];
        Array.Fill(_low, float.MaxValue);
        Array.Fill(_high, float.MinValue);
        Array.Fill(Depth, NoBottom);
        Array.Fill(Shore, float.MaxValue);
    }

    // Where a model's triangles are over the grid. toPlane takes the model's coordinates into the water's.
    public Print Trace(IEnumerable<(GlbModel Model, Matrix4x4 ToPlane)> parts)
    {
        foreach (var (model, toPlane) in parts)
        {
            var triangles = model.Meshes.Sum(m => m.Indices.Length / 3);
            if (triangles > MaxTriangles)
            {
                TraceBox(model.BoundsMin, model.BoundsMax, toPlane);
                continue;
            }
            foreach (var mesh in model.Meshes)
            {
                var transform = mesh.RestTransform * toPlane;
                var points = new Vector3[mesh.Positions.Length / 3];
                for (int i = 0; i < points.Length; i++)
                    points[i] = Vector3.Transform(new Vector3(mesh.Positions[i * 3], mesh.Positions[i * 3 + 1], mesh.Positions[i * 3 + 2]), transform);
                var indices = mesh.Indices;
                for (int t = 0; t + 2 < indices.Length; t += 3)
                    Triangle(points[indices[t]], points[indices[t + 1]], points[indices[t + 2]]);
            }
        }
        return Finish();
    }

    private void TraceBox(Vector3 min, Vector3 max, Matrix4x4 toPlane)
    {
        var corner = new Vector3[8];
        for (int i = 0; i < 8; i++)
            corner[i] = Vector3.Transform(new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y,
                (i & 4) == 0 ? min.Z : max.Z), toPlane);
        ReadOnlySpan<int> faces = [0, 1, 3, 2, 4, 6, 7, 5, 0, 4, 5, 1, 2, 3, 7, 6, 0, 2, 6, 4, 1, 5, 7, 3];
        for (int f = 0; f < faces.Length; f += 4)
        {
            Triangle(corner[faces[f]], corner[faces[f + 1]], corner[faces[f + 2]]);
            Triangle(corner[faces[f]], corner[faces[f + 2]], corner[faces[f + 3]]);
        }
    }

    private Print Finish()
    {
        var print = new Print();
        foreach (int cell in _touched)
        {
            print.Cells.Add((cell, _low[cell], _high[cell]));
            print.Lowest = MathF.Min(print.Lowest, _low[cell]);
            _low[cell] = float.MaxValue;
            _high[cell] = float.MinValue;
        }
        _touched.Clear();
        return print;
    }

    private void Mark(int x, int z, float height)
    {
        int cell = z * Width + x;
        if (_high[cell] == float.MinValue) _touched.Add(cell);
        _low[cell] = MathF.Min(_low[cell], height);
        _high[cell] = MathF.Max(_high[cell], height);
    }

    private void Triangle(Vector3 a, Vector3 b, Vector3 c)
    {
        float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)), maxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
        float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z)), maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
        if (maxX < MinX - CellX || maxZ < MinZ - CellZ || minX > MinX + Width * CellX || minZ > MinZ + Length * CellZ) return;

        // The cells whose centers are inside the triangle, seen from above.
        float area = (b.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (b.Z - a.Z);
        if (MathF.Abs(area) > 1e-9f)
        {
            int x0 = Math.Max(0, (int)MathF.Ceiling((minX - MinX) / CellX)), x1 = Math.Min(Width - 1, (int)MathF.Floor((maxX - MinX) / CellX));
            int z0 = Math.Max(0, (int)MathF.Ceiling((minZ - MinZ) / CellZ)), z1 = Math.Min(Length - 1, (int)MathF.Floor((maxZ - MinZ) / CellZ));
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    float px = MinX + x * CellX, pz = MinZ + z * CellZ;
                    float wb = ((px - a.X) * (c.Z - a.Z) - (c.X - a.X) * (pz - a.Z)) / area;
                    float wc = ((b.X - a.X) * (pz - a.Z) - (px - a.X) * (b.Z - a.Z)) / area;
                    if (wb < -1e-4f || wc < -1e-4f || wb + wc > 1.0001f) continue;
                    Mark(x, z, a.Y + (b.Y - a.Y) * wb + (c.Y - a.Y) * wc);
                }
        }
        // The edges too, so walls and things thinner than a cell aren't missed.
        Edge(a, b);
        Edge(b, c);
        Edge(c, a);
    }

    private void Edge(Vector3 a, Vector3 b)
    {
        int steps = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Abs(b.X - a.X) / CellX, MathF.Abs(b.Z - a.Z) / CellZ) * 1.5f), 1, 1000);
        for (int i = 0; i <= steps; i++)
        {
            var p = Vector3.Lerp(a, b, i / (float)steps);
            int x = (int)MathF.Round((p.X - MinX) / CellX), z = (int)MathF.Round((p.Z - MinZ) / CellZ);
            if (x >= 0 && z >= 0 && x < Width && z < Length) Mark(x, z, p.Y);
        }
    }

    // Puts the grid together. ground gives the terrain's height at a position, or negative infinity where there is none.
    public void Build(Func<float, float, float>? ground, IEnumerable<Print> prints)
    {
        var bottom = new float[Width * Length];
        Array.Fill(bottom, float.NegativeInfinity);
        if (ground is not null)
            for (int z = 0; z < Length; z++)
                for (int x = 0; x < Width; x++)
                    bottom[z * Width + x] = ground(MinX + x * CellX, MinZ + z * CellZ);

        foreach (var print in prints)
            foreach (var (cell, low, high) in print.Cells)
            {
                if (low > Thin)
                {
                    // Wholly above the water here. A single surface of something that reaches down into the water is
                    // land (an island with no underside); anything else is overhead, like a bridge's deck.
                    if (high - low > Thin || print.Lowest > Thin) continue;
                }
                bottom[cell] = MathF.Max(bottom[cell], high);
            }

        Anything = false;
        AnyShore = false;
        for (int i = 0; i < bottom.Length; i++)
        {
            Depth[i] = float.IsNegativeInfinity(bottom[i]) ? NoBottom : Math.Clamp(-bottom[i], -NoBottom, NoBottom);
            Anything |= Depth[i] < NoBottom;
            AnyShore |= Depth[i] <= 0f;
            Shore[i] = Depth[i] <= 0f ? 0f : float.MaxValue;
        }
        if (AnyShore) Spread();
    }

    // Each cell's distance to the nearest shore, found with one pass down the grid and one back up.
    private void Spread()
    {
        float across = MathF.Sqrt(CellX * CellX + CellZ * CellZ);
        for (int pass = 0; pass < 2; pass++)
        {
            int step = pass == 0 ? 1 : -1;
            for (int j = 0; j < Length; j++)
            {
                int z = pass == 0 ? j : Length - 1 - j;
                for (int k = 0; k < Width; k++)
                {
                    int x = pass == 0 ? k : Width - 1 - k;
                    int i = z * Width + x;
                    float best = Shore[i];
                    int px = x - step, pz = z - step;
                    if (px >= 0 && px < Width) best = MathF.Min(best, Shore[z * Width + px] + CellX);
                    if (pz >= 0 && pz < Length)
                    {
                        best = MathF.Min(best, Shore[pz * Width + x] + CellZ);
                        if (px >= 0 && px < Width) best = MathF.Min(best, Shore[pz * Width + px] + across);
                        int nx = x + step;
                        if (nx >= 0 && nx < Width) best = MathF.Min(best, Shore[pz * Width + nx] + across);
                    }
                    Shore[i] = best;
                }
            }
        }
    }

    // A value from one of the grids at any position, blended from the four cells around it.
    public float Sample(float[] grid, float x, float z)
    {
        float fx = Math.Clamp((x - MinX) / CellX, 0f, Width - 1.001f), fz = Math.Clamp((z - MinZ) / CellZ, 0f, Length - 1.001f);
        int ix = (int)fx, iz = (int)fz;
        float tx = fx - ix, tz = fz - iz;
        int i = iz * Width + ix;
        float a = MathF.Min(grid[i], NoBottom), b = MathF.Min(grid[i + 1], NoBottom);
        float c = MathF.Min(grid[i + Width], NoBottom), d = MathF.Min(grid[i + Width + 1], NoBottom);
        return float.Lerp(float.Lerp(a, b, tx), float.Lerp(c, d, tx), tz);
    }

    // The middle depth of the water that has a bottom, which sets how fast long waves travel. NoBottom when most of the
    // water is open.
    public float TypicalDepth()
    {
        var found = Depth.Where(d => d > 0f && d < NoBottom).ToList();
        if (found.Count < Depth.Length / 2) return NoBottom;
        found.Sort();
        return MathF.Max(found[found.Count / 2], 0.1f);
    }

    // Fills one value per point of an n x n grid covering the same water.
    public void Fill(float[] grid, float[] points, int n)
    {
        float sizeX = CellX * (Width - 1), sizeZ = CellZ * (Length - 1);
        Parallel.For(0, n, row =>
        {
            float z = MinZ + sizeZ * row / (n - 1f);
            for (int col = 0; col < n; col++)
                points[row * n + col] = Sample(grid, MinX + sizeX * col / (n - 1f), z);
        });
    }
}
