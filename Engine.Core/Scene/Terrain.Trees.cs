using System.IO.Compression;
using System.Numerics;

namespace Engine.Core.Scene;

// One tree on a terrain: where it stands (terrain-local), how it is turned around the up axis (radians) and how big it is.
public readonly record struct TreeInstance(Vector3 Position, float Yaw, float Scale)
{
    // The tree's matrix in the terrain's local space. Row-vector convention: scale first, then turn, then move.
    public Matrix4x4 Matrix => Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateRotationY(Yaw) * Matrix4x4.CreateTranslation(Position);
}

// Every tree of one model on a terrain. They are drawn together with GPU instancing (one draw call per mesh of the model, however
// many trees there are) and are not objects, so thousands of them cost almost nothing to keep in the scene.
public sealed class TreeBatch
{
    public string Model { get; set; } = "";

    // The trunk's box in the model's own space, used when the terrain's TreeCollision is on.
    public Vector3 TrunkCenter { get; set; }
    public Vector3 TrunkSize { get; set; }

    public List<TreeInstance> Trees { get; } = new();
}

public sealed partial class Terrain
{
    // Trees planted on this terrain, grouped by model.
    public List<TreeBatch> TreeBatches { get; } = new();

    // True gives every tree a box collider around its trunk (see TreeBatch.TrunkSize), so things drive through the leaves
    // and hit the trunk.
    public bool TreeCollision { get; set; }

    // Counts every change to the trees, so caches know when to rebuild. Not saved.
    public int TreeVersion { get; private set; }

    public int TreeCount
    {
        get
        {
            int count = 0;
            foreach (var batch in TreeBatches) count += batch.Trees.Count;
            return count;
        }
    }

    public void TouchTrees() => TreeVersion++;

    // The batch for a model, made if there is none yet. The trunk box is kept from when the batch was made.
    public TreeBatch GetTreeBatch(string model, Vector3 trunkCenter, Vector3 trunkSize)
    {
        foreach (var batch in TreeBatches)
            if (batch.Model == model) return batch;
        var created = new TreeBatch { Model = model, TrunkCenter = trunkCenter, TrunkSize = trunkSize };
        TreeBatches.Add(created);
        TreeVersion++;
        return created;
    }

    public void AddTree(TreeBatch batch, TreeInstance tree)
    {
        batch.Trees.Add(tree);
        TreeVersion++;
    }

    // True when any tree stands within distance of a local position (flat distance, ignoring height).
    public bool AnyTreeWithin(float localX, float localZ, float distance)
    {
        float limit = distance * distance;
        foreach (var batch in TreeBatches)
            foreach (var tree in batch.Trees)
            {
                float dx = tree.Position.X - localX, dz = tree.Position.Z - localZ;
                if (dx * dx + dz * dz < limit) return true;
            }
        return false;
    }

    // Removes every tree within radius of a local position. Returns how many went.
    public int RemoveTreesNear(float localX, float localZ, float radius)
    {
        float limit = radius * radius;
        int removed = 0;
        foreach (var batch in TreeBatches)
            removed += batch.Trees.RemoveAll(tree =>
            {
                float dx = tree.Position.X - localX, dz = tree.Position.Z - localZ;
                return dx * dx + dz * dz <= limit;
            });
        if (removed > 0) TreeVersion++;
        return removed;
    }

    public void ClearTrees()
    {
        if (TreeBatches.Count == 0) return;
        TreeBatches.Clear();
        _treeText.Clear();
        TreeVersion++;
    }

    // ---- saving ----------------------------------------------------------------------------------------
    // A batch's trees are saved as five floats each (x, y, z, yaw, scale), compressed and written as base64 text.

    private readonly Dictionary<TreeBatch, (int version, string text)> _treeText = new();

    public string TreesData(TreeBatch batch)
    {
        if (_treeText.TryGetValue(batch, out var cached) && cached.version == TreeVersion) return cached.text;

        var floats = new float[batch.Trees.Count * 5];
        for (int i = 0; i < batch.Trees.Count; i++)
        {
            var t = batch.Trees[i];
            floats[i * 5] = t.Position.X; floats[i * 5 + 1] = t.Position.Y; floats[i * 5 + 2] = t.Position.Z;
            floats[i * 5 + 3] = t.Yaw; floats[i * 5 + 4] = t.Scale;
        }
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(floats.AsSpan()));
        var text = Convert.ToBase64String(output.ToArray());
        _treeText[batch] = (TreeVersion, text);
        return text;
    }

    public void LoadTrees(string model, Vector3 trunkCenter, Vector3 trunkSize, string? data)
    {
        var batch = new TreeBatch { Model = model, TrunkCenter = trunkCenter, TrunkSize = trunkSize };
        TreeBatches.Add(batch);
        TreeVersion++;
        if (string.IsNullOrEmpty(data)) return;
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(data));
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var all = new MemoryStream();
            deflate.CopyTo(all);
            var floats = new float[all.Length / 4];
            all.GetBuffer().AsSpan(0, floats.Length * 4).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(floats.AsSpan()));
            for (int i = 0; i + 4 < floats.Length; i += 5)
            {
                var tree = new TreeInstance(new Vector3(floats[i], floats[i + 1], floats[i + 2]), floats[i + 3], floats[i + 4]);
                if (float.IsFinite(tree.Position.X) && float.IsFinite(tree.Position.Y) && float.IsFinite(tree.Position.Z)
                    && float.IsFinite(tree.Yaw) && float.IsFinite(tree.Scale))
                    batch.Trees.Add(tree);
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException)
        {
            Console.WriteLine($"The trees of '{model}' on a terrain could not be read, so that batch starts empty.");
            batch.Trees.Clear();
        }
    }
}
