using System.Numerics;
using System.Runtime.CompilerServices;
using Engine.Core.Scene;

namespace Engine.Core.Physics;

// Trees planted on a terrain (see Terrain.TreeBatches) collide as a box around each trunk when the terrain's TreeCollision is on.
// They are not objects, so their shapes are made once per change and kept, not rebuilt every step like object colliders.
public sealed partial class PhysicsWorld
{
    private sealed class TreeShapes
    {
        public int Version = -1;
        public Matrix4x4 World;
        public float Friction, Bounciness;
        public List<Shape> Shapes = new();
    }

    private static readonly ConditionalWeakTable<Terrain, TreeShapes> TreeShapeCache = new();

    private static List<Shape> TreeTrunkShapes(Terrain terrain, Matrix4x4 world)
    {
        var cache = TreeShapeCache.GetOrCreateValue(terrain);
        if (cache.Version == terrain.TreeVersion && cache.World == world &&
            cache.Friction == terrain.Friction && cache.Bounciness == terrain.Bounciness)
            return cache.Shapes;

        cache.Version = terrain.TreeVersion;
        cache.World = world;
        cache.Friction = terrain.Friction;
        cache.Bounciness = terrain.Bounciness;
        var shapes = new List<Shape>();
        foreach (var batch in terrain.TreeBatches)
        {
            var size = Vector3.Abs(batch.TrunkSize);
            if (size.X <= 0f || size.Y <= 0f || size.Z <= 0f) continue;
            foreach (var tree in batch.Trees)
            {
                var treeWorld = tree.Matrix * world;
                Decompose(treeWorld, out var scale, out var rotation, out _);
                var half = size * Vector3.Abs(scale) * 0.5f;
                var center = Vector3.Transform(batch.TrunkCenter, treeWorld);
                if (!IsFinite(center) || half.X <= 0f || half.Y <= 0f || half.Z <= 0f) continue;
                shapes.Add(new Shape
                {
                    IsBox = true,
                    CullByDistance = true,
                    Center = center,
                    Rotation = rotation,
                    HalfExtents = half,
                    Friction = Math.Clamp(terrain.Friction, 0f, 2f),
                    Bounciness = Math.Clamp(terrain.Bounciness, 0f, 1f),
                    AxisX = Vector3.Transform(Vector3.UnitX, rotation),
                    AxisY = Vector3.Transform(Vector3.UnitY, rotation),
                    AxisZ = Vector3.Transform(Vector3.UnitZ, rotation),
                });
            }
        }
        cache.Shapes = shapes;
        return shapes;
    }

    private sealed partial class Shape
    {
        // One of very many small shapes in a body: the step skips a pair whose bounding spheres don't touch before the exact test.
        public bool CullByDistance;
    }
}
