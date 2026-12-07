using System.Numerics;
using Engine.Core.Scripting;

namespace Engine.Core.Scene;

// How AddForce and AddTorque use their value, as in Unity.
public enum ForceMode
{
    Force,           // a push over time, in newtons; heavier objects speed up less. Call every frame for a steady push
    Acceleration,    // a push over time that ignores mass
    Impulse,         // an instant kick, like a jump or a hit; heavier objects speed up less
    VelocityChange,  // an instant change of speed that ignores mass
}

// Makes an object move under physics while the scene plays: gravity, forces, and collisions with other colliders.
// The object needs a collider (on itself or on child objects) to collide. Without a Rigidbody, a collider is static.
public class Rigidbody : Component
{
    public float Mass { get; set; } = 1f;              // kilograms
    public bool UseGravity { get; set; } = true;
    public bool IsKinematic { get; set; }             // moved only by scripts; pushes others but is never pushed
    public bool FreezeRotation { get; set; }          // collisions never turn the object
    public float Drag { get; set; } = 0.05f;          // slows movement, per second
    public float AngularDrag { get; set; } = 0.05f;   // slows spinning, per second

    // World-space velocity in units per second and spin in radians per second. Not saved with the scene.
    public Vector3 Velocity { get; set; }
    public Vector3 AngularVelocity { get; set; }

    // Collected from AddForce and AddTorque calls, and applied at the start of the next physics step.
    // Forces are multiplied by the frame's time when they are added, so a push called every frame from Update
    // is equally strong at any frame rate, however many physics steps a frame happens to take.
    internal Vector3 PendingImpulse;
    internal Vector3 PendingVelocity;
    internal Vector3 PendingAngularImpulse;
    internal Vector3 PendingAngularVelocity;

    // Pushes the object in a world direction. With the default ForceMode.Force, call it every frame for a steady push.
    public void AddForce(Vector3 force, ForceMode mode = ForceMode.Force)
    {
        switch (mode)
        {
            case ForceMode.Force: PendingImpulse += force * Time.deltaTime; break;
            case ForceMode.Acceleration: PendingVelocity += force * Time.deltaTime; break;
            case ForceMode.Impulse: PendingImpulse += force; break;
            case ForceMode.VelocityChange: PendingVelocity += force; break;
        }
    }

    public void AddForce(float x, float y, float z, ForceMode mode = ForceMode.Force) => AddForce(new Vector3(x, y, z), mode);

    // An instant kick, the same as AddForce(impulse, ForceMode.Impulse).
    public void AddImpulse(Vector3 impulse) => AddForce(impulse, ForceMode.Impulse);

    // Spins the object around a world axis; the axis length is the strength. Modes work as for AddForce.
    public void AddTorque(Vector3 torque, ForceMode mode = ForceMode.Force)
    {
        switch (mode)
        {
            case ForceMode.Force: PendingAngularImpulse += torque * Time.deltaTime; break;
            case ForceMode.Acceleration: PendingAngularVelocity += torque * Time.deltaTime; break;
            case ForceMode.Impulse: PendingAngularImpulse += torque; break;
            case ForceMode.VelocityChange: PendingAngularVelocity += torque; break;
        }
    }

    public void AddTorque(float x, float y, float z, ForceMode mode = ForceMode.Force) => AddTorque(new Vector3(x, y, z), mode);

    internal Vector3? PendingMovePosition;
    internal Quaternion? PendingMoveRotation;

    // Moves the object to a world position at the next physics step. A kinematic body glides there with the velocity needed,
    // so it carries and pushes whatever it touches on the way; any other body is placed there at once. The last call before a step wins.
    public void MovePosition(Vector3 position) => PendingMovePosition = position;

    // Turns the object to a world rotation at the next physics step, the same way as MovePosition.
    public void MoveRotation(Quaternion rotation)
    {
        float lengthSquared = rotation.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f) return;   // not a rotation: ignore it rather than write NaN
        PendingMoveRotation = Quaternion.Normalize(rotation);
    }

    internal void ClearPending()
    {
        PendingImpulse = Vector3.Zero;
        PendingVelocity = Vector3.Zero;
        PendingAngularImpulse = Vector3.Zero;
        PendingAngularVelocity = Vector3.Zero;
        PendingMovePosition = null;
        PendingMoveRotation = null;
    }
}

// Shared settings for every collider shape. Center is in the object's local space, so it moves and scales with it.
public abstract class Collider : Component
{
    public Vector3 Center { get; set; }
    public float Friction { get; set; } = 0.5f;     // 0 is ice; 1 is rubber
    public float Bounciness { get; set; }           // 0 stops dead; 1 bounces back at full speed

    // A trigger pushes nothing and is never pushed: it only reports when another collider starts and stops overlapping it
    // (OnTriggerEnter / OnTriggerExit), for zones like a finish line or a pickup. One of the two objects needs a Rigidbody.
    public bool IsTrigger { get; set; }
}

// A box of Size local units, centered on Center. Scales with the object.
public sealed class BoxCollider : Collider
{
    public Vector3 Size { get; set; } = Vector3.One;
}

// A ball of Radius local units around Center. Scales with the object's largest scale axis.
public sealed class SphereCollider : Collider
{
    public float Radius { get; set; } = 0.5f;
}

// Collides using a model's shape. On a static object or a kinematic rigidbody it uses the exact triangles, for ground,
// ramps and level geometry. On a moving rigidbody it uses the mesh's convex hull (the shape a shrink-wrap would make),
// so hollows and dents are filled in.
// Model is a path like "Models/Ramp.glb"; leave it empty to use the object's Mesh component.
public sealed class MeshCollider : Collider
{
    public string Model { get; set; } = "";
}

// ---- 2D physics -------------------------------------------------------------------------------------------------------------

// A Rigidbody for 2D games: it moves only across the X-Y plane (its Z never changes) and turns only around the Z axis. Everything
// else works as for Rigidbody (it is one, so GetComponent<Rigidbody>() finds it too). Use it with the 2D colliders.
public sealed class Rigidbody2D : Rigidbody
{
    // The velocity across the plane, and the spin around Z in radians per second.
    public Vector2 Velocity2D
    {
        get => new(Velocity.X, Velocity.Y);
        set => Velocity = new Vector3(value.X, value.Y, 0f);
    }

    public float AngularVelocity2D
    {
        get => AngularVelocity.Z;
        set => AngularVelocity = new Vector3(0f, 0f, value);
    }

    public void AddForce(Vector2 force, ForceMode mode = ForceMode.Force) => AddForce(new Vector3(force.X, force.Y, 0f), mode);

    // Turns the object around Z (positive is counterclockwise as the 2D camera sees it). Modes work as for AddForce.
    public void AddTorque(float torque, ForceMode mode = ForceMode.Force) => AddTorque(new Vector3(0f, 0f, torque), mode);
}

// A rectangle of Size local units (X and Y), centered on Center, for 2D games. It reaches Depth units in Z (1 by default) so
// things at slightly different Z, such as sprites layered for drawing, still meet.
public sealed class BoxCollider2D : Collider
{
    public Vector2 Size { get; set; } = Vector2.One;
    public float Depth { get; set; } = 1f;
}

// A circle of Radius local units around Center, for 2D games. Scales with the object's larger X or Y scale.
public sealed class CircleCollider2D : Collider
{
    public float Radius { get; set; } = 0.5f;
}

// An outline of Points in local units around Center, for 2D games, in either direction round. It can have dents, but its edges
// can't cross. It reaches Depth units in Z, like a BoxCollider2D, and scales with the object.
public sealed class PolygonCollider2D : Collider
{
    public List<Vector2> Points { get; set; } = [new(-0.5f, -0.5f), new(0.5f, -0.5f), new(0.5f, 0.5f), new(-0.5f, 0.5f)];
    public float Depth { get; set; } = 1f;
}
