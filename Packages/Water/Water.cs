using System.Threading.Tasks;
using Engine.Core.Animation;
using Engine.Core.Assets;
using Engine.Core.Physics;

// How many points the water grid has along each side. More gives smoother waves and costs far more: every point moves
// every frame. Above 1024 x 1024 the game slows to a crawl, and the largest sizes need more memory than most computers
// have (the component then uses the largest size that fits).
public enum WaterResolution
{
    [Label("256 x 256")] Grid256 = 256,
    [Label("512 x 512")] Grid512 = 512,
    [Label("1024 x 1024 (slow on weaker GPUs)")] Grid1024 = 1024,
    [Label("2048 x 2048 (very slow)")] Grid2048 = 2048,
    [Label("4096 x 4096 (unplayable, about 5 GB)")] Grid4096 = 4096,
    [Label("8192 x 8192 (won't fit, about 19 GB)")] Grid8192 = 8192,
    [Label("16384 x 16384 (won't fit, about 73 GB)")] Grid16384 = 16384,
}

// How finely the sea's waves are worked out. Higher gives more waves and finer detail among them; the time it takes is
// spread across the CPU's cores and does not grow with the size of the water.
public enum WaterQuality
{
    [Label("Low (8,000 waves)")] Low = 4,
    [Label("Medium (12,000 waves)")] Medium = 8,
    [Label("High (49,000 waves)")] High = 16,
    [Label("Ultra (196,000 waves)")] Ultra = 32,
}

// Turns a plane into moving water while the game plays. Put it on an object whose Mesh is a flat plane model;
// the plane is replaced by a finer grid that moves as a sea. Wave sizes are in world units, so
// scaling the object makes more water, not bigger waves. Only planes work for now.
//
// The sea is a wind-driven wave spectrum summed with FFTs (WaterOcean). It meets the terrain and every object, with or
// without colliders (WaterBed): shallows are clearer and lighter and their waves lower, foam washes around whatever
// stands in the water, ripples bounce off it, things that move make ripples, wakes and splashes (WaterRipples), and
// rigidbodies float. Foam also forms where crests pinch together, then lingers and drifts downwind.
//
// Part of the Water package: it is an ordinary script, compiled into the project when the package is installed.
public class Water : Component
{
    public float WaveHeight = 0.25f;    // how high the waves rise, overall
    public float WaveLength = 8f;       // distance between the crests of the waves that carry the most energy
    public float WindSpeed;             // above 0, the wind in units (meters) per second sets WaveHeight and WaveLength
    public float WaveSpeed = 1f;        // 1 moves like real water of those wave lengths; 2 twice as fast
    public float Choppiness = 0.6f;     // 0 gives round swells, 1 sharp crests
    public float WindDirection = 30f;   // the way most waves travel, in degrees around the up axis
    public WaterQuality Quality = WaterQuality.High;
    public int Seed = 1;                // a different number gives a different arrangement of waves
    public WaterResolution Resolution = WaterResolution.Grid256;   // grid points along each side of the plane
    public float Ripples = 0.6f;        // strength of the fine ripples on the surface, 0 to 1
    public float RippleSize = 2f;       // how wide one tile of ripples is, in world units
    public float Smoothness = 0.92f;    // 1 is mirror-like, lower is duller
    public float Foam = 0.6f;           // how much foam forms on crests and shores, 0 to 1
    public float FoamLife = 4f;         // seconds foam lingers before most of it is gone
    public float Wakes = 1f;            // how strongly objects disturb the water; 0 turns it off
    public float RunUp = 1f;            // how far waves surge up onto the land; 0 keeps the water level at the shore
    public float Buoyancy = 1f;         // how strongly the water holds rigidbodies up; 0 lets them sink through
    public float Opacity = 0.85f;       // 1 is solid; lower lets what is under the water show through
    public float ColorDepth = 3f;       // water this deep or deeper has the deep color
    public Vector3 DeepColor = new(0.02f, 0.14f, 0.24f);
    public Vector3 ShallowColor = new(0.05f, 0.34f, 0.44f);
    public Vector3 FoamColor = new(0.88f, 0.94f, 0.98f);

    private const float NoBottom = WaterBed.NoBottom;

    private MeshRenderer? _renderer;
    private ModelPose? _pose;
    private WaterOcean? _ocean;
    private WaterRipples? _ripples;
    private int _size;                   // grid points per side
    private float[] _rest = [];          // the flat grid: x, y, z per point, in the plane's own space
    private float[] _columnX = [], _rowZ = [];   // the grid's x for each column and z for each row, in the plane's own space
    private WaterBed? _bed;              // the ground and the still objects
    private float[]? _depth;             // the water's depth under each point; null when nothing is under any of it
    private float[]? _shore;             // each point's distance to land or a still object standing in the water
    private Vector4[]? _stillness;       // per point, how much of each layer of waves the shallows leave
    private float[] _foam = [], _nextFoam = [];  // the foam on each point
    private float[] _noise = [];         // a tiling pattern that breaks foam into lace

    // One frame's mesh vertices. There are two: the one being drawn, and the one the next frame is worked out into in the
    // background, so that work overlaps the drawing.
    private sealed class Surface(int n)
    {
        public readonly float[] Vertices = new float[n * n * ModelPose.VertexFloats];   // ready for the GPU
    }

    private Surface? _shown, _next;
    private Task? _working;              // the next frame's surface, being worked out

    // What disturbed the water since the last frame was started: dents to press, and foam to leave.
    private readonly List<WaterRipples.Stamp> _stamps = new();
    private readonly List<(float X, float Z, float Radius, float Amount)> _splashes = new();

    // Something with a shape, as the water last saw it.
    private sealed class Thing
    {
        public (string?, GlbModel?, int) Shape;                        // what its parts were made from
        public List<(GlbModel Model, Matrix4x4 Local)> Parts = [];     // its shape, in its own space
        public Vector3 Min, Max;                                       // the box around the parts
        public Matrix4x4 Matrix;
        public float StillFor;
        public bool Moving;
        public bool Placed;                                            // Center holds where it was last frame
        public Vector3 Center;
        public WaterRipples.Stamp[] Pressed = [];
        public WaterBed.Print? Print;                                  // its place on the bed, while it is still
        public int Seen;
    }

    private readonly Dictionary<SceneObject, Thing> _things = new();
    private readonly List<(SceneObject Object, Terrain Terrain)> _terrains = new();
    private readonly Dictionary<string, GlbModel?> _models = new();
    private float[]? _ground;             // the terrain's height under each point, kept until the terrain changes
    private long _groundMade;
    private long _bedMade;               // what the bed was built from
    private float _bedAge;
    private readonly List<SceneObject> _spray = new();
    private int _frame, _nextSpray;

    public override void Start()
    {
        _renderer = GetComponent<MeshRenderer>();
        if (_renderer is null)
        {
            Console.WriteLine($"Water on '{Object.Name}' needs a Mesh (a plane) on the same object.");
            return;
        }
        var plane = _renderer.Model.Length > 0 ? PhysicsWorld.ModelLoader?.Invoke(_renderer.Model) : null;
        if (plane is null)
        {
            Console.WriteLine($"Water on '{Object.Name}': its Mesh has no model to turn into water.");
            _renderer = null;
            return;
        }
        var size = plane.BoundsMax - plane.BoundsMin;
        if (size.Y > 0.01f * MathF.Max(size.X, size.Z) || size.X <= 0f || size.Z <= 0f)
        {
            Console.WriteLine($"Water on '{Object.Name}' only works on a flat plane, and '{_renderer.Model}' isn't one.");
            _renderer = null;
            return;
        }
        Build(plane.BoundsMin, plane.BoundsMax);
        Compute(_shown!, Settings(Time.time, 0f));   // the first frame is worked out right away
    }

    // Makes a ripple at a position on the water, for things that have no collider: rain, a footstep, an explosion.
    // strength is how far the water is pushed down, in world units.
    public void AddRipple(Vector3 worldPosition, float radius = 0.5f, float strength = 0.1f)
    {
        if (_ripples is null || !ToPlane(worldPosition, out var at)) return;
        _stamps.Add(new WaterRipples.Stamp(at.X, at.Z, MathF.Abs(radius), strength));
    }

    // The world height of the water's surface above or below a position, waves and ripples included, for scripts that
    // want to put things on it.
    public float HeightAt(Vector3 worldPosition)
    {
        if (_ocean is null || _ripples is null || !ToPlane(worldPosition, out var at)) return worldPosition.Y;
        _working?.Wait();
        float height = WaveAt(at.X, at.Z);
        if (_ripples.Active)
        {
            _ripples.Sample(at.X, at.Z, out float ripple, out _, out _);
            height += ripple;
        }
        return Vector3.Transform(FromPlane(new Vector3(at.X, height, at.Z)), Object.WorldMatrix).Y;
    }

    // How high the surge of the last wave to arrive stands at a place, above still water: it rushes up quickly and
    // drains back slowly, and arrives at different moments along a shore. It fades out where the water is deeper than
    // the surge is high.
    private static float Swash(float x, float z, float depth, float time, float reach, float period)
    {
        float fading = 1f - Smooth(0f, reach * 4f, depth);
        if (fading <= 0f) return 0f;
        float along = MathF.Sin(x * 0.19f + z * 0.11f) + 0.6f * MathF.Sin(z * 0.27f - x * 0.07f);
        float cycle = time / period + along * 0.16f + MathF.Max(depth, 0f) / MathF.Max(reach, 0.01f) * 0.08f;
        float at = cycle - MathF.Floor(cycle);
        float rise = at < 0.35f ? Smooth(0f, 0.35f, at) : 1f - Smooth(0.35f, 1f, at);
        float size = 0.8f + 0.2f * MathF.Sin(time * 0.37f + along * 1.7f);   // some surges are bigger than others
        return reach * (rise * size * 1.15f - 0.15f) * fading;
    }

    // How high surges climb above still water, and the seconds between them.
    private (float Reach, float Period) Surges() =>
        (_ocean!.HeightRms * 3f * Math.Clamp(RunUp, 0f, 3f), MathF.Max(3f, 1.6f * MathF.Sqrt(MathF.Tau * _ocean.PeakLength / 9.81f)));

    // The waves' height at a place on the plane. The waves also shift sideways, so the point that ends up here started
    // a little way off.
    private float WaveAt(float x, float z)
    {
        float choppy = Math.Clamp(Choppiness, 0f, 1f) * 1.2f;
        float depth = _bed is { Anything: true } ? _bed.Sample(_bed.Depth, x, z) : NoBottom;
        var sum = Vector4.Zero;
        float fromX = x, fromZ = z;
        for (int pass = 0; pass < 2; pass++)
        {
            sum = Vector4.Zero;
            foreach (var layer in _ocean!.Layers)
            {
                float still = depth >= NoBottom ? 1f : MathF.Tanh(MathF.Max(depth, 0f) * MathF.Tau / layer.WaveLength);
                int n = layer.N;
                float fx = fromX * n / layer.Size, fz = fromZ * n / layer.Size;
                float ix = MathF.Floor(fx), iz = MathF.Floor(fz);
                int x0 = (int)ix & (n - 1), z0 = (int)iz & (n - 1), x1 = (x0 + 1) & (n - 1), z1 = (z0 + 1) & (n - 1);
                var a = layer.A;
                sum += Vector4.Lerp(Vector4.Lerp(a[z0 * n + x0], a[z0 * n + x1], fx - ix),
                    Vector4.Lerp(a[z1 * n + x0], a[z1 * n + x1], fx - ix), fz - iz) * still;
            }
            fromX = x - sum.Y * choppy;
            fromZ = z - sum.Z * choppy;
        }
        if (depth >= NoBottom) return sum.X;
        var (reach, period) = Surges();
        return sum.X + Swash(x, z, depth, Time.time * WaveSpeed, reach, period);
    }

    private Vector3 FromPlane(Vector3 at)
    {
        var scale = Vector3.Abs(Object.Scale);
        return new Vector3(at.X / MathF.Max(scale.X, 1e-4f), _rest[1] + at.Y / MathF.Max(scale.Y, 1e-4f), at.Z / MathF.Max(scale.Z, 1e-4f));
    }

    // The peak wave length, typical wave height and wind speed the settings ask for. A wind speed gives the sea that
    // wind raises when it has blown long enough (the Pierson-Moskowitz sea).
    private (float Length, float Height, float Wind) Sea()
    {
        if (WindSpeed > 0f)
        {
            float u = MathF.Min(WindSpeed, 60f);
            return (MathF.Max(0.833f * u * u, 0.3f), 0.00535f * u * u, u);
        }
        float length = MathF.Max(WaveLength, 0.05f);
        return (length, 0.4f * MathF.Abs(WaveHeight), MathF.Sqrt(length / 0.833f));
    }

    // A grid of Resolution x Resolution points covering the plane, drawn in its place.
    private void Build(Vector3 min, Vector3 max)
    {
        int n = Fit((int)Resolution);
        _size = n;
        int count = n * n;
        _rest = new float[count * 3];
        for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            {
                int i = z * n + x;
                float u = x / (n - 1f), v = z / (n - 1f);
                _rest[i * 3] = min.X + (max.X - min.X) * u;
                _rest[i * 3 + 1] = (min.Y + max.Y) * 0.5f;
                _rest[i * 3 + 2] = min.Z + (max.Z - min.Z) * v;
            }
        _columnX = new float[n];
        _rowZ = new float[n];
        for (int i = 0; i < n; i++)
        {
            _columnX[i] = _rest[i * 3];
            _rowZ[i] = _rest[i * n * 3 + 2];
        }
        _shown = new Surface(n);
        _next = new Surface(n);
        _foam = new float[count];
        _nextFoam = new float[count];
        _noise = NoiseTile();

        var (length, height, _) = Sea();
        var scale = Vector3.Abs(Object.Scale);
        _bed = new WaterBed(min.X * scale.X, min.Z * scale.Z, (max.X - min.X) * scale.X, (max.Z - min.Z) * scale.Z);
        _ripples = new WaterRipples(min.X * scale.X, min.Z * scale.Z, (max.X - min.X) * scale.X, (max.Z - min.Z) * scale.Z);
        Look(0f);
        BuildBed();
        float typicalDepth = _bed.TypicalDepth();
        var (points, layers) = Quality switch
        {
            WaterQuality.Low => (64, 2),
            WaterQuality.Medium => (64, 3),
            WaterQuality.Ultra => (256, 3),
            _ => (128, 3),
        };
        _ocean = new WaterOcean(points, layers, length, height, WindDirection * MathF.PI / 180f, typicalDepth, Seed);
        ApplyBed();

        // The flat plane, for the mesh's first upload. After that each frame's vertices come ready-made from a Surface.
        var positions = (float[])_rest.Clone();
        var normals = new float[count * 3];
        for (int i = 0; i < count; i++) normals[i * 3 + 1] = 1f;
        var colors = new float[count * 4];
        var uvs = new float[count * 2];

        var indices = new uint[(n - 1) * (n - 1) * 6];
        int k = 0;
        for (int z = 0; z < n - 1; z++)
            for (int x = 0; x < n - 1; x++)
            {
                uint a = (uint)(z * n + x), b = a + (uint)n, c = a + 1, d = b + 1;
                indices[k++] = a; indices[k++] = b; indices[k++] = c;
                indices[k++] = c; indices[k++] = b; indices[k++] = d;
            }

        // A clean, glassy surface: the sky's reflection and the sun's highlight do most of the work. The ripple texture
        // bends the surface's normal for detail the grid is too coarse to carry. The shallows are clearer, through each
        // point's own see-throughness, so water with a bottom under it is blended even at full Opacity.
        float roughness = Math.Clamp(1f - Smoothness, 0.02f, 1f);
        float opacity = Math.Clamp(Opacity, 0f, 1f);
        var material = new MaterialData([1, 1, 1, opacity], roughness, 0f, 1.33f, 1f, [1, 1, 1], [0, 0, 0],
            NormalImage: Ripples > 0f ? RippleTexture() : null, NormalScale: Math.Clamp(Ripples, 0f, 1f),
            AlphaBlend: opacity < 1f || _depth is not null);
        var mesh = new MeshData("Water", positions, normals, uvs, indices, material) { Colors = colors };
        float rise = height * 6f + 0.5f;
        var model = new GlbModel
        {
            Name = "Water",
            Meshes = [mesh],
            BoundsMin = min - new Vector3(0, rise, 0),
            BoundsMax = max + new Vector3(0, rise, 0),
        };
        _pose = new ModelPose
        {
            Model = model,
            MeshTransforms = [Matrix4x4.Identity],
            Positions = [positions],
            Normals = [normals],
            Colors = [colors],
            TexCoords = [uvs],
            Vertices = [_shown.Vertices],
        };
        _renderer!.Mesh = model;
        _renderer.Pose = _pose;
    }

    // A world position in the plane's own axes, in world units: X and Z across the water, Y above its still surface.
    private bool ToPlane(Vector3 world, out Vector3 local)
    {
        local = default;
        if (!Matrix4x4.Invert(Object.WorldMatrix, out var inverse)) return false;
        var p = Vector3.Transform(world, inverse);
        var scale = Vector3.Abs(Object.Scale);
        local = new Vector3(p.X * scale.X, (p.Y - (_size > 0 ? _rest[1] : 0f)) * scale.Y, p.Z * scale.Z);
        return true;
    }

    // ---- what the water meets ---------------------------------------------------------------------------------------

    // Looks over the scene: every object with a shape, whether it is moving, and the terrain.
    private void Look(float dt)
    {
        if (SceneManager.World is not { } world) return;
        _frame++;
        _terrains.Clear();
        foreach (var obj in world.All)
        {
            if (obj == Object) continue;
            MeshRenderer? renderer = null;
            Terrain? terrain = null;
            int colliders = 0;
            bool water = false;
            foreach (var component in obj.Components)
            {
                if (component is MeshRenderer r) renderer = r;
                else if (component is Terrain t) terrain = t;
                else if (component is Collider c) colliders += c.IsTrigger ? 0 : 1;
                else if (component is Water) water = true;
            }
            if (water) continue;
            if (terrain is not null)
            {
                _terrains.Add((obj, terrain));
                continue;
            }
            if (renderer is null && colliders == 0) continue;

            var matrix = obj.WorldMatrix;
            var shape = (renderer?.Model, renderer?.Mesh, colliders);
            bool known = _things.TryGetValue(obj, out var thing);
            if (!known)
            {
                _things[obj] = thing = new Thing { Matrix = matrix, StillFor = Falls(obj) ? 0f : 1f };
            }
            if (!known || thing!.Shape != shape)
            {
                thing!.Shape = shape;
                Measure(obj, renderer, thing);
                thing.Print = null;
            }
            thing.Seen = _frame;
            bool moved = !Close(matrix, thing.Matrix);
            if (moved)
            {
                thing.Matrix = matrix;
                thing.Print = null;
                thing.StillFor = 0f;
            }
            else
                thing.StillFor += dt;
            thing.Moving = thing.StillFor < 0.75f;
        }
        if (_things.Count == 0) return;
        foreach (var (obj, thing) in _things.Where(p => p.Value.Seen != _frame).ToList())
        {
            foreach (var old in thing.Pressed) _stamps.Add(old with { Depth = -old.Depth });
            _things.Remove(obj);
        }
    }

    // A rigidbody that physics moves, on the object or above it.
    private static Rigidbody? BodyOf(SceneObject obj)
    {
        for (var o = obj; o is not null; o = o.Parent)
            foreach (var component in o.Components)
                if (component is Rigidbody body)
                    return body;
        return null;
    }

    private static bool Falls(SceneObject obj) => BodyOf(obj) is { IsKinematic: false };

    private static bool Close(Matrix4x4 a, Matrix4x4 b)
    {
        for (int row = 0; row < 4; row++)
            for (int col = 0; col < 4; col++)
                if (MathF.Abs(a[row, col] - b[row, col]) > 0.002f)
                    return false;
        return true;
    }

    private GlbModel? Load(string path)
    {
        if (path.Length == 0) return null;
        if (_models.TryGetValue(path, out var model)) return model;
        try
        {
            model = PhysicsWorld.ModelLoader?.Invoke(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Water on '{Object.Name}' could not load {path}: {ex.Message}");
        }
        return _models[path] = model;
    }

    // An object's shape: its mesh as drawn, or, when it has none, its colliders.
    private void Measure(SceneObject obj, MeshRenderer? renderer, Thing thing)
    {
        thing.Parts = [];
        if (renderer is not null && (renderer.Mesh ?? Load(renderer.Model)) is { } drawn)
        {
            if (drawn.Name != "Water") thing.Parts.Add((drawn, Matrix4x4.Identity));
        }
        else
            foreach (var collider in obj.Components.OfType<Collider>())
            {
                if (collider.IsTrigger) continue;
                Matrix4x4 Placed(Vector3 size, Vector3 center) => Matrix4x4.CreateScale(size) * Matrix4x4.CreateTranslation(center);
                switch (collider)
                {
                    case BoxCollider box: thing.Parts.Add((Primitives.Get(Primitives.Cube), Placed(box.Size, box.Center))); break;
                    case SphereCollider ball: thing.Parts.Add((Primitives.Get(Primitives.Sphere), Placed(new Vector3(ball.Radius * 2f), ball.Center))); break;
                    case BoxCollider2D box: thing.Parts.Add((Primitives.Get(Primitives.Cube), Placed(new Vector3(box.Size, box.Depth), box.Center))); break;
                    case CircleCollider2D circle: thing.Parts.Add((Primitives.Get(Primitives.Sphere), Placed(new Vector3(circle.Radius * 2f), circle.Center))); break;
                    case MeshCollider mesh when Load(mesh.Model) is { } model: thing.Parts.Add((model, Matrix4x4.CreateTranslation(mesh.Center))); break;
                    case PolygonCollider2D outline when outline.Points.Count > 0:
                        var low = outline.Points.Aggregate(Vector2.Min);
                        var high = outline.Points.Aggregate(Vector2.Max);
                        thing.Parts.Add((Primitives.Get(Primitives.Cube),
                            Placed(new Vector3(high - low, outline.Depth), outline.Center + new Vector3((low + high) * 0.5f, 0f))));
                        break;
                }
            }

        thing.Min = new Vector3(float.MaxValue);
        thing.Max = new Vector3(float.MinValue);
        foreach (var (model, local) in thing.Parts)
            for (int i = 0; i < 8; i++)
            {
                var corner = Vector3.Transform(new Vector3((i & 1) == 0 ? model.BoundsMin.X : model.BoundsMax.X,
                    (i & 2) == 0 ? model.BoundsMin.Y : model.BoundsMax.Y, (i & 4) == 0 ? model.BoundsMin.Z : model.BoundsMax.Z), local);
                thing.Min = Vector3.Min(thing.Min, corner);
                thing.Max = Vector3.Max(thing.Max, corner);
            }
    }

    // A number that changes when anything the bed is built from does.
    private long BedSources()
    {
        long sum = 17;
        foreach (var (obj, thing) in _things)
            if (!thing.Moving && thing.Parts.Count > 0)
                sum += HashCode.Combine(obj.Id, thing.Matrix, thing.Shape);
        foreach (var (obj, terrain) in _terrains)
            sum += HashCode.Combine(obj.Id, obj.WorldMatrix, terrain.Version);
        return sum;
    }

    // Lays out the terrain and every still object on the bed.
    private void BuildBed()
    {
        if (!Matrix4x4.Invert(Object.WorldMatrix, out var inverse)) return;
        var scale = Vector3.Abs(Object.Scale);
        var toPlane = inverse * Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(0f, -_rest[1] * scale.Y, 0f);
        var prints = new List<WaterBed.Print>();
        float width = _bed!.CellX * (_bed.Width - 1), length = _bed.CellZ * (_bed.Length - 1);
        foreach (var thing in _things.Values)
        {
            if (thing.Moving || thing.Parts.Count == 0) continue;
            if (thing.Print is null)
            {
                // Something all around the water and reaching high over it is a sky or a room, not an object in it.
                Box(thing.Min, thing.Max, thing.Matrix * toPlane, out var low, out var high);
                bool surrounds = low.X < _bed.MinX && low.Z < _bed.MinZ && high.X > _bed.MinX + width && high.Z > _bed.MinZ + length &&
                                 high.Y > MathF.Min(width, length) * 0.25f && thing.Parts.Any(p => p.Model.Meshes.Sum(m => m.Indices.Length) > 36);
                thing.Print = surrounds
                    ? new WaterBed.Print()
                    : _bed.Trace(thing.Parts.Select(p => (p.Model, p.Local * thing.Matrix * toPlane)));
            }
            prints.Add(thing.Print);
        }

        Func<float, float, float>? ground = null;
        var terrains = new List<(SceneObject Object, Terrain Terrain, Matrix4x4 ToLocal)>();
        foreach (var (obj, terrain) in _terrains)
            if (Matrix4x4.Invert(obj.WorldMatrix, out var toLocal))
                terrains.Add((obj, terrain, toLocal));
        if (terrains.Count > 0)
            ground = (x, z) =>
            {
                var at = Vector3.Transform(FromPlane(new Vector3(x, 0f, z)), Object.WorldMatrix);
                float highest = float.NegativeInfinity;
                foreach (var (obj, terrain, toLocal) in terrains)
                {
                    var local = Vector3.Transform(at, toLocal);
                    if (MathF.Abs(local.X) <= terrain.Width / 2f && MathF.Abs(local.Z) <= terrain.Length / 2f)
                        highest = MathF.Max(highest, Vector3.Transform(new Vector3(at.X, terrain.GetHeight(obj, at), at.Z), toPlane).Y);
                }
                return highest;
            };
        _bed.Build(ground, prints);
        _bedMade = BedSources();
        _bedAge = 0f;
    }

    private static void Box(Vector3 min, Vector3 max, Matrix4x4 matrix, out Vector3 low, out Vector3 high)
    {
        low = new Vector3(float.MaxValue);
        high = new Vector3(float.MinValue);
        for (int i = 0; i < 8; i++)
        {
            var corner = Vector3.Transform(new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z), matrix);
            low = Vector3.Min(low, corner);
            high = Vector3.Max(high, corner);
        }
    }

    // Hands the bed to the waves and the ripples.
    private void ApplyBed()
    {
        var bed = _bed!;
        int count = _size * _size;
        _ripples!.SetSolid((x, z) => bed.AnyShore && bed.Sample(bed.Depth, x, z) <= 0f);
        if (!bed.Anything)
        {
            _depth = null;
            _shore = null;
            _stillness = null;
            return;
        }
        _depth ??= new float[count];
        bed.Fill(bed.Depth, _depth, _size);
        if (bed.AnyShore)
            bed.Fill(bed.Shore, _shore ??= new float[count], _size);
        else
            _shore = null;
        FollowTerrain(_depth);
        _stillness ??= new Vector4[count];
        var layers = _ocean!.Layers;
        var depth = _depth;
        var stillness = _stillness;
        Parallel.For(0, _size, row =>
        {
            for (int i = row * _size; i < (row + 1) * _size; i++)
            {
                var still = Vector4.Zero;
                for (int l = 0; l < layers.Length; l++)
                    still[l] = MathF.Tanh(MathF.Max(depth[i], 0f) * MathF.Tau / layers[l].WaveLength);
                stillness[i] = still;
            }
        });
    }

    // Under each point, takes the terrain's height right there rather than the bed's coarser one, so that water running up
    // the land lies on it. Where a still object stands higher than the terrain, the object's height stays.
    private void FollowTerrain(float[] depth)
    {
        if (_terrains.Count == 0) return;
        long made = 17;
        foreach (var (obj, terrain) in _terrains)
            made += HashCode.Combine(obj.Id, obj.WorldMatrix, terrain.Version);
        made = made * 31 + Object.WorldMatrix.GetHashCode();
        if (_ground is null || made != _groundMade)
        {
            _ground = Ground();
            _groundMade = made;
        }
        // The bed is deeper than the terrain only by its coarseness; much shallower means something stands there.
        float allow = MathF.Max(0.25f, _bed!.CellX);
        for (int i = 0; i < depth.Length; i++)
            if (_ground[i] < NoBottom && depth[i] >= _ground[i] - allow)
                depth[i] = _ground[i];
    }

    // The water's depth over the terrain at each point; NoBottom where there is no terrain.
    private float[] Ground()
    {
        var terrains = new List<(SceneObject Object, Terrain Terrain, Matrix4x4 ToLocal)>();
        foreach (var (obj, terrain) in _terrains)
            if (Matrix4x4.Invert(obj.WorldMatrix, out var inverse))
                terrains.Add((obj, terrain, inverse));
        var matrix = Object.WorldMatrix;
        int n = _size;
        var ground = new float[n * n];
        Parallel.For(0, n, row =>
        {
            for (int i = row * n; i < (row + 1) * n; i++)
            {
                var at = Vector3.Transform(new Vector3(_rest[i * 3], _rest[i * 3 + 1], _rest[i * 3 + 2]), matrix);
                float highest = float.NegativeInfinity;
                foreach (var (obj, terrain, toLocal) in terrains)
                {
                    var local = Vector3.Transform(at, toLocal);
                    if (MathF.Abs(local.X) <= terrain.Width / 2f && MathF.Abs(local.Z) <= terrain.Length / 2f)
                        highest = MathF.Max(highest, terrain.GetHeight(obj, at));
                }
                ground[i] = float.IsNegativeInfinity(highest) ? NoBottom : Math.Clamp(at.Y - highest, -NoBottom, NoBottom - 1f);
            }
        });
        return ground;
    }

    // ---- what disturbs the water ------------------------------------------------------------------------------------

    // Notes the dents to press where something moving has touched the water.
    private void Disturb()
    {
        if (Wakes <= 0f || Time.deltaTime <= 0f) return;
        float limit = MathF.Min(_ripples!.Width, _ripples.Length) * _ripples.Cell * 0.25f;
        foreach (var (obj, thing) in _things.ToList())   // a splash adds its spray to the scene
        {
            if (!thing.Moving && thing.Placed) continue;   // still things disturb nothing
            if (thing.Parts.Count == 0 || !Extent(thing, out var center, out var edges)) continue;
            bool first = !thing.Placed;
            thing.Placed = true;
            var velocity = (center - thing.Center) / Time.deltaTime;
            thing.Center = center;
            if (!Shape(edges, out var longAxis, out float longHalf, out float shortHalf, out float halfY) || shortHalf > limit) continue;

            // Measured from the waves' surface there, so riding up and down on them doesn't count as moving.
            var pressed = Footprint(center with { Y = center.Y - WaveAt(center.X, center.Z) }, longAxis, longHalf, shortHalf, halfY);
            if (first)
                thing.Pressed = pressed;   // already in the water when first seen: no splash
            else if (!Same(pressed, thing.Pressed))
            {
                // Fill in the old dent and press the new one; the difference spreads as waves.
                foreach (var old in thing.Pressed) _stamps.Add(old with { Depth = -old.Depth });
                if (velocity.LengthSquared() <= 150f * 150f)   // faster than that, it was moved there, not through
                {
                    _stamps.AddRange(pressed);
                    Disturbance(center, velocity, pressed, entering: thing.Pressed.Length == 0);
                }
                thing.Pressed = pressed;
            }
        }
    }

    // Where an object is on the plane, and its box's three half-edges.
    private bool Extent(Thing thing, out Vector3 center, out (Vector3 X, Vector3 Y, Vector3 Z) edges)
    {
        edges = default;
        var half = (thing.Max - thing.Min) * 0.5f;
        if (!ToPlane(Vector3.Transform((thing.Min + thing.Max) * 0.5f, thing.Matrix), out center) ||
            !ToPlane(Vector3.Zero, out var origin)) return false;
        ToPlane(Vector3.TransformNormal(new Vector3(half.X, 0, 0), thing.Matrix), out var x);
        ToPlane(Vector3.TransformNormal(new Vector3(0, half.Y, 0), thing.Matrix), out var y);
        ToPlane(Vector3.TransformNormal(new Vector3(0, 0, half.Z), thing.Matrix), out var z);
        edges = (x - origin, y - origin, z - origin);
        return true;
    }

    // How far a box reaches up and down, and its shape across the water: long and thin things (boats) keep their long
    // direction.
    private static bool Shape((Vector3 X, Vector3 Y, Vector3 Z) edges, out Vector2 longAxis, out float longHalf,
        out float shortHalf, out float halfY)
    {
        longAxis = Vector2.UnitX;
        shortHalf = 0f;
        halfY = MathF.Abs(edges.X.Y) + MathF.Abs(edges.Y.Y) + MathF.Abs(edges.Z.Y);
        Span<Vector2> across = [new(edges.X.X, edges.X.Z), new(edges.Y.X, edges.Y.Z), new(edges.Z.X, edges.Z.Z)];
        longHalf = 0f;
        foreach (var edge in across)
            if (edge.Length() > longHalf)
            {
                longHalf = edge.Length();
                longAxis = edge / longHalf;
            }
        if (longHalf <= 0f) return false;
        var side = new Vector2(-longAxis.Y, longAxis.X);
        foreach (var edge in across) shortHalf += MathF.Abs(Vector2.Dot(side, edge));
        shortHalf = Math.Clamp(shortHalf, 0.02f, longHalf);
        return true;
    }

    // ---- floating -----------------------------------------------------------------------------------------------------

    private readonly Dictionary<Rigidbody, (Vector3 Min, Vector3 Max, SceneObject Object)> _bodies = new();

    // Holds up rigidbodies where they are under the water, at several places across them, so they settle level and rock
    // with the waves. Something as dense as water (1000 kg per cubic unit) just floats; heavier things sink slowly.
    private void Float()
    {
        if (Buoyancy <= 0f || Time.deltaTime <= 0f) return;
        _bodies.Clear();
        foreach (var (obj, thing) in _things)
        {
            if (thing.Parts.Count == 0 || BodyOf(obj) is not { IsKinematic: false, UseGravity: true } body || body is Rigidbody2D) continue;
            var owner = obj;
            while (!owner.Components.Contains(body)) owner = owner.Parent!;
            if (!Matrix4x4.Invert(owner.WorldMatrix, out var toOwner)) continue;
            Box(thing.Min, thing.Max, thing.Matrix * toOwner, out var low, out var high);
            if (_bodies.TryGetValue(body, out var had))
                (low, high) = (Vector3.Min(low, had.Min), Vector3.Max(high, had.Max));
            _bodies[body] = (low, high, owner);
        }

        float gravity = -Physics.Gravity.Y;
        var r = _ripples!;
        foreach (var (body, (low, high, obj)) in _bodies)
        {
            var whole = new Thing { Min = low, Max = high, Matrix = obj.WorldMatrix };
            if (!Extent(whole, out var center, out var edges)) continue;
            if (center.X < r.MinX || center.Z < r.MinZ || center.X > r.MinX + (r.Width - 1) * r.Cell || center.Z > r.MinZ + (r.Length - 1) * r.Cell) continue;

            // The two half-edges that lie most across the water, and the one that stands most upright.
            Span<Vector3> sorted = [edges.X, edges.Y, edges.Z];
            sorted.Sort((a, b) => (MathF.Abs(a.Y) / MathF.Max(a.Length(), 1e-6f)).CompareTo(MathF.Abs(b.Y) / MathF.Max(b.Length(), 1e-6f)));
            Vector3 first = sorted[0], second = sorted[1];
            float halfY = MathF.Max(MathF.Abs(edges.X.Y) + MathF.Abs(edges.Y.Y) + MathF.Abs(edges.Z.Y), 0.01f);
            float upright = MathF.Max(MathF.Abs(sorted[2].Y), 0.01f);
            float volume = 8f * edges.X.Length() * edges.Y.Length() * edges.Z.Length() * 0.8f;
            if (volume <= 0f) continue;
            // The share of it that has to be under water to carry its weight. Very light things still sit a quarter deep,
            // which keeps them steady.
            float share = MathF.Max(body.Mass / (1000f * volume), 0.25f) / Buoyancy;

            Span<Vector3> arms = stackalloc Vector3[4];
            Span<float> lift = stackalloc float[4];
            float wet = 0f, total = 0f, reach = 0f;
            for (int i = 0; i < 4; i++)
            {
                var arm = first * ((i & 1) == 0 ? -0.6f : 0.6f) + second * ((i & 2) == 0 ? -0.6f : 0.6f);
                var at = center + arm;
                float under = WaveAt(at.X, at.Z) - (at.Y - upright);
                float sunk = Math.Clamp(under / (upright * 2f), 0f, 1f);
                lift[i] = MathF.Min(gravity * sunk / share, gravity * 4f);
                arms[i] = arm;
                wet += sunk * 0.25f;
                total += lift[i] * 0.25f;
                reach += (arm.X * arm.X + arm.Z * arm.Z) * 0.25f;
            }
            if (wet <= 0f) continue;

            body.AddForce(new Vector3(0f, total, 0f), ForceMode.Acceleration);
            var velocity = body.Velocity;
            body.AddForce(new Vector3(-velocity.X * 0.6f, -velocity.Y * 3f, -velocity.Z * 0.6f) * wet, ForceMode.Acceleration);

            // More lift on one side than the other turns it.
            var turn = Vector3.Zero;
            for (int i = 0; i < 4; i++)
                turn += Vector3.Cross(arms[i], new Vector3(0f, (lift[i] - total) * 0.25f, 0f));
            turn /= MathF.Max(reach, 0.01f);
            var axes = Vector3.Abs(Object.Scale);
            var world = Vector3.TransformNormal(turn / Vector3.Max(axes, new Vector3(1e-4f)), Object.WorldMatrix);
            if (world.LengthSquared() > 1e-10f)
                body.AddTorque(Vector3.Normalize(world) * turn.Length(), ForceMode.Acceleration);
            body.AddTorque(body.AngularVelocity * (-2f * wet), ForceMode.Acceleration);
        }
    }

    private bool Same(WaterRipples.Stamp[] a, WaterRipples.Stamp[] b)
    {
        if (a.Length != b.Length) return false;
        float step = _ripples!.Cell * 0.1f;
        for (int i = 0; i < a.Length; i++)
            if (MathF.Abs(a[i].X - b[i].X) > step || MathF.Abs(a[i].Z - b[i].Z) > step || MathF.Abs(a[i].Depth - b[i].Depth) > 0.004f)
                return false;
        return true;
    }

    // The dents something at this place presses into the water; none when it is out of the water or beside it.
    private WaterRipples.Stamp[] Footprint(Vector3 center, Vector2 longAxis, float longHalf, float shortHalf, float halfY)
    {
        var r = _ripples!;
        float under = -(center.Y - halfY);   // how far its bottom is below still water
        if (under <= 0f || center.X + longHalf < r.MinX || center.Z + longHalf < r.MinZ ||
            center.X - longHalf > r.MinX + r.Width * r.Cell || center.Z - longHalf > r.MinZ + r.Length * r.Cell)
            return [];
        float depth = MathF.Min(under, MathF.Min(shortHalf, halfY * 2f)) * 0.5f * Wakes;
        float sunk = -(center.Y + halfY);    // how far its top is below the surface
        if (sunk > 0f) depth *= MathF.Exp(-sunk / MathF.Max(shortHalf + _ocean!.HeightRms * 2f, 0.2f));
        if (depth < 0.001f) return [];

        int count = Math.Clamp((int)MathF.Ceiling(longHalf / shortHalf), 1, 6);
        var stamps = new WaterRipples.Stamp[count];
        for (int i = 0; i < count; i++)
        {
            float along = count == 1 ? 0f : (i / (count - 1f) * 2f - 1f) * (longHalf - shortHalf);
            stamps[i] = new WaterRipples.Stamp(center.X + longAxis.X * along, center.Z + longAxis.Y * along, shortHalf * 1.2f, depth);
        }
        return stamps;
    }

    // Foam where something moves fast through the water, and a splash where it hits it from above.
    private void Disturbance(Vector3 center, Vector3 velocity, WaterRipples.Stamp[] pressed, bool entering)
    {
        float across = MathF.Sqrt(velocity.X * velocity.X + velocity.Z * velocity.Z);
        if (across > 0.8f)
            foreach (var stamp in pressed)
                _splashes.Add((stamp.X, stamp.Z, stamp.Radius, MathF.Min((across - 0.8f) / 5f, 0.9f)));

        if (!entering || velocity.Y > -1.5f || pressed.Length == 0) return;
        float speed = MathF.Min(-velocity.Y, 30f);
        foreach (var stamp in pressed)
        {
            _stamps.Add(stamp with { Radius = stamp.Radius * 1.3f, Depth = MathF.Min(stamp.Radius, speed * 0.05f) * Wakes });
            _splashes.Add((stamp.X, stamp.Z, stamp.Radius * 1.8f, 1f));
        }
        Spray(center, pressed[0].Radius, speed);
    }

    // A burst of droplets, from one of a few particle systems kept for the purpose.
    private void Spray(Vector3 at, float radius, float speed)
    {
        if (SceneManager.World is not { } world) return;
        if (_spray.Count < 4)
        {
            var made = new SceneObject { Name = "Water spray" };
            var system = new ParticleSystem();
            system.Main.PlayOnAwake = false;
            system.Main.Looping = false;
            system.Main.SimulationSpace = ParticleSimulationSpace.World;
            system.Main.GravityModifier = 1f;
            system.Main.MaxParticles = 600;
            system.Emission.Enabled = false;
            system.Shape.Shape = ParticleShapeType.Hemisphere;
            system.ColorOverLifetime.Enabled = true;
            made.Components.Add(system);
            world.Add(made);
            _spray.Add(made);
        }
        var obj = _spray[_nextSpray++ % _spray.Count];
        var particles = obj.Components.OfType<ParticleSystem>().First();
        var scale = Vector3.Abs(Object.Scale);
        var local = new Vector3(at.X / MathF.Max(scale.X, 1e-4f), _rest[1], at.Z / MathF.Max(scale.Z, 1e-4f));
        obj.Position = Vector3.Transform(local, Object.WorldMatrix);
        particles.Shape.Radius = radius;
        particles.Main.StartSpeed = new MinMax(speed * 0.15f, speed * 0.45f);
        particles.Main.StartLifetime = new MinMax(0.4f, 0.5f + speed * 0.08f);
        particles.Main.StartSize = new MinMax(0.03f + radius * 0.03f, 0.08f + radius * 0.12f);
        particles.Main.StartColor = new Vector4(FoamColor, 0.85f);
        particles.Emit(Math.Clamp((int)(speed * (8f + radius * 20f)), 12, 300));
    }

    public override void OnDestroy()
    {
        _working?.Wait();
        foreach (var spray in _spray) Destroy(spray);
        _spray.Clear();
    }

    // ---- textures ---------------------------------------------------------------------------------------------------

    // A tiling normal map of small criss-crossing ripples. Every ripple fits the tile a whole number of times, so the
    // edges meet without a seam.
    private ImageData RippleTexture()
    {
        const int size = 256;
        var random = new Random(Seed * 7919 + 17);
        var ripples = new (int Fx, int Fz, float Amp, float Phase)[28];
        for (int i = 0; i < ripples.Length; i++)
        {
            int fx = random.Next(-14, 15), fz = random.Next(-14, 15);
            if (fx == 0 && fz == 0) fx = 3;
            ripples[i] = (fx, fz, 1f / (fx * fx + fz * fz + 8f) * 4f, (float)random.NextDouble() * MathF.Tau);
        }

        var pixels = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = x / (float)size, v = y / (float)size;
                float dx = 0f, dy = 0f;
                foreach (var (fx, fz, amp, phase) in ripples)
                {
                    float c = MathF.Cos(MathF.Tau * (fx * u + fz * v) + phase) * amp;
                    dx += c * fx;
                    dy += c * fz;
                }
                var n = Vector3.Normalize(new Vector3(-dx * 0.08f, -dy * 0.08f, 1f));   // tangent space: z is "up"
                int o = (y * size + x) * 4;
                pixels[o] = (byte)Math.Clamp((n.X * 0.5f + 0.5f) * 255f, 0f, 255f);
                pixels[o + 1] = (byte)Math.Clamp((n.Y * 0.5f + 0.5f) * 255f, 0f, 255f);
                pixels[o + 2] = (byte)Math.Clamp((n.Z * 0.5f + 0.5f) * 255f, 0f, 255f);
                pixels[o + 3] = 255;
            }
        return new ImageData { Name = "Water ripples", Width = size, Height = size, Pixels = pixels };
    }

    private const int NoiseSize = 256;   // a power of two

    // Smooth random values from 0 to 1 that tile: a few sizes of blotches added together.
    private float[] NoiseTile()
    {
        var random = new Random(Seed * 31 + 5);
        var tile = new float[NoiseSize * NoiseSize];
        float weight = 0.5f;
        for (int cells = 16; cells <= 64; cells *= 2, weight *= 0.62f)
        {
            var values = new float[cells * cells];
            for (int i = 0; i < values.Length; i++) values[i] = (float)random.NextDouble();
            for (int y = 0; y < NoiseSize; y++)
                for (int x = 0; x < NoiseSize; x++)
                {
                    float fx = x * cells / (float)NoiseSize, fy = y * cells / (float)NoiseSize;
                    int x0 = (int)fx, y0 = (int)fy, x1 = (x0 + 1) % cells, y1 = (y0 + 1) % cells;
                    float low = float.Lerp(values[y0 * cells + x0], values[y0 * cells + x1], fx - x0);
                    float high = float.Lerp(values[y1 * cells + x0], values[y1 * cells + x1], fx - x0);
                    tile[y * NoiseSize + x] += float.Lerp(low, high, fy - y0) * weight;
                }
        }
        float min = tile.Min(), range = MathF.Max(tile.Max() - min, 1e-4f);
        for (int i = 0; i < tile.Length; i++) tile[i] = (tile[i] - min) / range;
        return tile;
    }

    // Memory per grid point: the component's own copies (about 128 bytes) plus the renderer's (about 170 bytes).
    private const long BytesPerPoint = 290;

    // The requested size, or the largest smaller one that fits in half of the memory the program may use, so a size
    // that can't work slows the game down instead of crashing it. Sizes above 1024 get a warning.
    private int Fit(int requested)
    {
        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        int n = Math.Clamp(requested, 256, 16384);
        while (n > 256 && (long)n * n * BytesPerPoint > available / 2)
            n /= 2;
        if (n < requested)
            Console.WriteLine($"Water on '{Object.Name}': {requested} x {requested} needs about {(long)requested * requested * BytesPerPoint >> 30} GB, " +
                              $"more than this computer can spare, so {n} x {n} is used instead.");
        if (n > 1024)
            Console.WriteLine($"Water on '{Object.Name}': {n} x {n} is {(long)n * n:N0} points moving every frame. Expect the game to run very slowly.");
        return n;
    }

    // ---- each frame -------------------------------------------------------------------------------------------------

    // What one frame's surface is worked out from, read on the game's thread so the background work never touches
    // the component's fields or the scene while the game changes them.
    private sealed record FrameSettings(float Sx, float Sy, float Sz, float Time, float Dt, float WaveSpeed, float Foam,
        float FoamLife, float Choppiness, float WindDirection, float WindSpeed, float RippleSize, float Opacity, float ColorDepth, float SurgeReach, float SurgePeriod,
        Vector3 Deep, Vector3 Shallow, Vector3 FoamColor, WaterRipples.Stamp[] Stamps,
        (float X, float Z, float Radius, float Amount)[] Splashes);

    private FrameSettings Settings(float time, float dt)
    {
        var scale = Object.Scale;
        var settings = new FrameSettings(MathF.Max(MathF.Abs(scale.X), 1e-4f), MathF.Max(MathF.Abs(scale.Y), 1e-4f),
            MathF.Max(MathF.Abs(scale.Z), 1e-4f), time, dt, WaveSpeed, Foam, FoamLife, Choppiness, WindDirection, Sea().Wind,
            RippleSize, Opacity, ColorDepth, Surges().Reach, Surges().Period, DeepColor, ShallowColor, FoamColor, _stamps.ToArray(), _splashes.ToArray());
        _stamps.Clear();
        _splashes.Clear();
        return settings;
    }

    // Each frame: show the surface worked out in the background during the last frame (it was worked out for this
    // moment), and start on the next one. The water is drawn one frame behind, which can't be seen, and its work
    // happens while the game draws and waits for the screen instead of adding to the frame.
    public override void Update()
    {
        if (_renderer is null || _pose is null || _shown is null || _next is null) return;
        if (_working is not null)   // the first frame shows what Start worked out
        {
            _working.Wait();
            (_shown, _next) = (_next, _shown);
            _pose.Vertices![0] = _shown.Vertices;
        }
        // Nothing runs in the background now, so the scene can be looked over and the water's state changed.
        Look(Time.deltaTime);
        _bedAge += Time.deltaTime;
        if (_bedAge > 0.25f && BedSources() != _bedMade)
        {
            BuildBed();
            ApplyBed();
        }
        Disturb();
        Float();
        _working = StartNext();
    }

    // Works out the next frame's surface on other threads, for the time it will be when that frame is shown.
    private Task StartNext()
    {
        var settings = Settings(Time.time + MathF.Max(Time.deltaTime, 1f / 120f), Time.deltaTime);
        var target = _next!;
        return Task.Run(() => Compute(target, settings));
    }

    // Where each column (or row) of the grid falls in a layer's tile: the two tile points either side and how far between.
    private readonly record struct Tap(int First, int Second, float Between);

    private static Tap[] Taps(float[] at, float scale, WaterOcean.Layer layer, int stride)
    {
        var taps = new Tap[at.Length];
        int n = layer.N;
        float perUnit = n / layer.Size;
        for (int i = 0; i < at.Length; i++)
        {
            float f = at[i] * scale * perUnit;
            float floor = MathF.Floor(f);
            int first = (int)floor & (n - 1);
            taps[i] = new Tap(first * stride, ((first + 1) & (n - 1)) * stride, f - floor);
        }
        return taps;
    }

    // Moves every point with the sea and the ripples, works out which way the surface faces and how pinched it is (for
    // foam), carries the foam along, colors the point, and slides the ripple texture with the wind, into one frame's
    // surface. The rows are shared out across the CPU's cores.
    private void Compute(Surface surface, FrameSettings f)
    {
        var ocean = _ocean!;
        var ripples = _ripples!;
        int n = _size;
        ocean.Update(f.Time * (double)f.WaveSpeed);
        foreach (var stamp in f.Stamps) ripples.Press(stamp);
        ripples.Advance(f.Dt);

        // Waves are measured in world units, so the object's scale is taken out of the plane's own coordinates.
        float sx = f.Sx, sy = f.Sy, sz = f.Sz;
        float invSx = 1f / sx, invSy = 1f / sy, invSz = 1f / sz;
        float spacingX = (_columnX[n - 1] - _columnX[0]) * sx / (n - 1), spacingZ = (_rowZ[n - 1] - _rowZ[0]) * sz / (n - 1);
        float spacing = MathF.Max(spacingX, spacingZ);

        // A layer of waves too fine for the grid to show is left out, rather than turned into noise.
        int layers = ocean.Layers.Length;
        var columns = new Tap[layers][];
        var rows = new Tap[layers][];
        var shown = new float[layers];
        for (int l = 0; l < layers; l++)
        {
            var layer = ocean.Layers[l];
            columns[l] = Taps(_columnX, sx, layer, 1);
            rows[l] = Taps(_rowZ, sz, layer, layer.N);
            shown[l] = Smooth(4f, 12f, layer.Size / spacing);
        }

        float choppy = Math.Clamp(f.Choppiness, 0f, 1f) * 1.2f;
        float rms = MathF.Max(ocean.HeightRms, 1e-5f);
        // Foam is measured against what this sea typically does, so the Foam setting means the same thing whatever the
        // waves: at 0 there is none, around 0.6 the sharpest crests carry it, at 1 it streaks across much of the sea.
        float foamAmount = Math.Clamp(f.Foam, 0f, 1f);
        float foamChoppy = MathF.Max(choppy, 0.35f);
        float pinchScale = 1f / MathF.Max(foamChoppy * ocean.PinchRms, 1e-5f);
        float pinchStart = 3.1f - 2.4f * foamAmount;
        float fade = MathF.Exp(-f.Dt / MathF.Max(f.FoamLife, 0.05f));

        float wind = f.WindDirection * MathF.PI / 180f;
        var downwind = new Vector2(MathF.Cos(wind), MathF.Sin(wind));
        float drift = (0.05f + 0.025f * f.WindSpeed) * f.Dt;
        float backX = downwind.X * drift / MathF.Max(spacingX, 1e-5f), backZ = downwind.Y * drift / MathF.Max(spacingZ, 1e-5f);
        backX = Math.Clamp(backX, -2f, 2f);
        backZ = Math.Clamp(backZ, -2f, 2f);

        // Splashes and wakes leave foam on the points around them.
        var foam = _foam;
        var nextFoam = _nextFoam;
        float firstX = _columnX[0] * sx, firstZ = _rowZ[0] * sz;
        foreach (var splash in f.Splashes)
        {
            if (foamAmount <= 0f) break;
            float radius = MathF.Max(splash.Radius, spacing * 1.5f);
            int x0 = Math.Max(0, (int)((splash.X - radius - firstX) / spacingX)), x1 = Math.Min(n - 1, (int)((splash.X + radius - firstX) / spacingX) + 1);
            int z0 = Math.Max(0, (int)((splash.Z - radius - firstZ) / spacingZ)), z1 = Math.Min(n - 1, (int)((splash.Z + radius - firstZ) / spacingZ) + 1);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                {
                    float dx = firstX + x * spacingX - splash.X, dz = firstZ + z * spacingZ - splash.Z;
                    float inside = 1f - (dx * dx + dz * dz) / (radius * radius);
                    if (inside > 0f) foam[z * n + x] = MathF.Max(foam[z * n + x], splash.Amount * MathF.Sqrt(inside));
                }
        }

        float rippleSize = MathF.Max(f.RippleSize, 0.05f);
        float driftU = downwind.X * f.Time * 0.03f, driftV = downwind.Y * f.Time * 0.03f;
        var deep = f.Deep;
        var shallow = f.Shallow;
        var scatter = Vector3.Min(shallow * 1.35f, Vector3.One);
        var foamColor = f.FoamColor;
        float colorDepth = MathF.Max(f.ColorDepth, 0.01f);
        float shoreBand = 0.08f + rms * 1.5f;
        float breakingDepth = ocean.PeakLength * 0.15f;
        var depths = _depth;
        var stillness = _stillness;
        var shore = _shore;
        // How far from land and still objects their wash reaches. Water with no waves has none.
        float washWidth = 0.3f + rms * 3f + MathF.Max(_bed!.CellX, _bed.CellZ);
        float washing = MathF.Min(1f, ocean.HeightRms / 0.03f) * MathF.Min(0.85f, foamAmount * 1.4f);
        var noise = _noise;
        // The foam's lace pattern, drifting with the foam: wide enough a tile that the grid can show its finest holes.
        float noisePerUnit = NoiseSize / MathF.Max(6f, spacing * 160f);
        float noiseDriftX = -downwind.X * f.Time * (0.05f + 0.025f * f.WindSpeed), noiseDriftZ = -downwind.Y * f.Time * (0.05f + 0.025f * f.WindSpeed);
        bool rippling = ripples.Active;
        var vertices = surface.Vertices;
        float surgeTime = f.Time * f.WaveSpeed;
        float film = 0.035f + spacing * 0.03f;   // how thick the sheet of water on the land is, at least
        float waviness = MathF.Min(1f, ocean.HeightRms / 0.03f);

        Parallel.For(0, n, row =>
        {
            float worldZ = _rowZ[row] * sz;
            float rowV = worldZ / rippleSize + driftV;
            int noiseRow = ((int)MathF.Floor((worldZ + noiseDriftZ) * noisePerUnit) & (NoiseSize - 1)) * NoiseSize;
            float fromZ = Math.Clamp(row - backZ, 0f, n - 1f);
            int fz0 = Math.Min((int)fromZ, n - 2);
            float ftz = fromZ - fz0;

            for (int col = 0; col < n; col++)
            {
                int i = row * n + col;
                float depth = depths is null ? NoBottom : depths[i];
                var still = stillness is null ? Vector4.One : stillness[i];

                var a = Vector4.Zero;   // height, shift x, shift z, slope x
                var b = Vector4.Zero;   // slope z, squeeze x, squeeze z, squeeze across
                for (int l = 0; l < layers; l++)
                {
                    float weight = shown[l] * still[l];
                    if (weight <= 0f) continue;
                    var layer = ocean.Layers[l];
                    var cx = columns[l][col];
                    var rz = rows[l][row];
                    int i00 = rz.First + cx.First, i10 = rz.First + cx.Second, i01 = rz.Second + cx.First, i11 = rz.Second + cx.Second;
                    var la = layer.A;
                    var lb = layer.B;
                    a += Vector4.Lerp(Vector4.Lerp(la[i00], la[i10], cx.Between), Vector4.Lerp(la[i01], la[i11], cx.Between), rz.Between) * weight;
                    b += Vector4.Lerp(Vector4.Lerp(lb[i00], lb[i10], cx.Between), Vector4.Lerp(lb[i01], lb[i11], cx.Between), rz.Between) * weight;
                }

                float height = a.X;
                float worldX = _columnX[col] * sx;
                float ripple = 0f, rippleX = 0f, rippleZ = 0f;
                if (rippling) ripples.Sample(worldX, worldZ, out ripple, out rippleX, out rippleZ);

                // Near land, surges run up it and drain back. Where the water stands higher than the ground it covers it;
                // elsewhere it passes below, out of sight.
                float surge = 0f, surface = height + ripple, over = NoBottom;
                if (depth < NoBottom)
                {
                    surge = Swash(worldX, worldZ, depth, surgeTime, f.SurgeReach, f.SurgePeriod);
                    over = height + surge + depth;   // how far the water stands above the ground
                    // In the shallows and on the land the surface is lifted by the sheet's thickness, fading to nothing where
                    // it falls short of the ground: the sheet then meets the ground in a smooth edge.
                    float lift = film * Math.Clamp(over / film + 0.5f, 0f, 1f) * (1f - Smooth(0f, 0.4f, depth));
                    surface = height + surge + ripple + lift * waviness;
                }
                bool onLand = depth <= 0f;

                float jxx = 1f + choppy * b.Y, jzz = 1f + choppy * b.Z;
                float slopeX = a.W / MathF.Max(jxx, 0.35f) + rippleX, slopeZ = b.X / MathF.Max(jzz, 0.35f) + rippleZ;
                if (depths is not null && depth < film * 2f && over > 0f)
                {
                    // The sheet on the land slopes as the ground does.
                    int left = col > 0 ? i - 1 : i, right = col < n - 1 ? i + 1 : i, back = row > 0 ? i - n : i, ahead = row < n - 1 ? i + n : i;
                    slopeX = Math.Clamp((depths[left] - depths[right]) / MathF.Max((right - left) * spacingX, 1e-4f), -2f, 2f);
                    slopeZ = Math.Clamp((depths[back] - depths[ahead]) / MathF.Max((ahead - back) / n * spacingZ, 1e-4f), -2f, 2f);
                }
                var normal = Vector3.Normalize(new Vector3(
                    -slopeX * invSx,     // the renderer turns normals by the object's
                    invSy,               // scale; undo it
                    -slopeZ * invSz));

                // New foam where the surface pinches, where waves break in the shallows, and along the shore.
                float pinch = (1f - ((1f + foamChoppy * b.Y) * (1f + foamChoppy * b.Z) - foamChoppy * foamChoppy * b.W * b.W)) * pinchScale;
                float lace = noise[noiseRow + ((int)MathF.Floor((worldX + noiseDriftX) * noisePerUnit) & (NoiseSize - 1))];
                float made = 0f;
                if (foamAmount > 0f)
                {
                    made = Smooth(pinchStart, pinchStart + 0.9f, pinch) * 0.85f;
                    // Waves washing against whatever stands in the water.
                    if (!onLand)
                    {
                        float near = 1f;   // 0 at the water's edge, 1 away from it
                        if (shore is not null) near = shore[i] / washWidth;
                        if (depth < shoreBand) near = MathF.Min(near, depth / shoreBand);
                        if (near < 1f)
                        {
                            float pulse = 0.65f + 0.35f * MathF.Sin(f.Time * 1.6f + near * 5f + lace * 2.5f);
                            made = MathF.Max(made, (1f - near * near) * pulse * washing);
                        }
                    }
                    // Foam rides the leading edge of a surge up the land.
                    float front = f.SurgeReach * 0.14f + film;
                    if (depth < f.SurgeReach && over > 0f && over < front)
                        made = MathF.Max(made, (1f - over / front) * (0.6f + 0.4f * lace) * washing);
                    if (depth > 0f && depth < breakingDepth && height > 0.8f * depth)
                        made = MathF.Max(made, MathF.Min(0.8f, foamAmount));
                }

                // Old foam drifts downwind and thins out.
                float fromX = Math.Clamp(col - backX, 0f, n - 1f);
                int fx0 = Math.Min((int)fromX, n - 2);
                float ftx = fromX - fx0;
                int at = fz0 * n + fx0;
                float old = float.Lerp(float.Lerp(foam[at], foam[at + 1], ftx), float.Lerp(foam[at + n], foam[at + n + 1], ftx), ftz);
                float amount = MathF.Max(made, old * (onLand ? fade * fade * fade * fade : fade));   // it soaks into the sand
                nextFoam[i] = amount;

                // Thick foam is nearly solid white; as it thins it breaks into soft lace.
                float white = Smooth(0f, 0.75f, amount * 1.7f - lace * 0.9f - 0.2f) * 0.92f;

                // The deep color in deep water, the shallow color where the bottom is near; light shows through the
                // thin tops of the waves, and the troughs are darker.
                var color = deep;
                float alpha = 1f;
                if (depth < NoBottom)
                {
                    color = Vector3.Lerp(shallow, deep, Smooth(0f, colorDepth, depth));
                    alpha = float.Lerp(0.3f, 1f, Smooth(0f, colorDepth * 0.7f, depth));
                }
                float relative = height / rms;
                float lit = Math.Clamp((relative - 0.2f) * 0.3f + MathF.Max(pinch, 0f) * 0.08f, 0f, 0.85f);
                color = Vector3.Lerp(color, scatter, lit) * (1f - Math.Clamp(-relative * 0.12f, 0f, 0.25f));
                color = Vector3.Lerp(color, foamColor, white);
                alpha = float.Lerp(alpha, 1f, white);

                int v = i * ModelPose.VertexFloats;
                float shift = depth >= NoBottom ? choppy : choppy * Smooth(0f, 0.5f, depth);
                vertices[v] = _rest[i * 3] + a.Y * shift * invSx;
                vertices[v + 1] = _rest[i * 3 + 1] + surface * invSy;
                vertices[v + 2] = _rest[i * 3 + 2] + a.Z * shift * invSz;
                vertices[v + 3] = normal.X; vertices[v + 4] = normal.Y; vertices[v + 5] = normal.Z;
                vertices[v + 6] = worldX / rippleSize + driftU; vertices[v + 7] = rowV;
                vertices[v + 8] = color.X; vertices[v + 9] = color.Y; vertices[v + 10] = color.Z; vertices[v + 11] = alpha;
            }
        });
        (_foam, _nextFoam) = (nextFoam, foam);
    }

    private static float Smooth(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }
}
