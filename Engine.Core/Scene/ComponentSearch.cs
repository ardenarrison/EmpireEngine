using System.Collections;

namespace Engine.Core.Scene;

// Walks the components of one type on an object without making garbage, which OfType<T>() does on every call.
// Use it in code that runs every frame: foreach (var light in obj.Components.Each<PointLight>()).
public static class ComponentSearch
{
    public static ComponentsOfType<T> Each<T>(this List<Component> components) where T : class => new(components);

    // The first component of the type, or null.
    public static T? First<T>(this List<Component> components) where T : class
    {
        for (int i = 0; i < components.Count; i++)
            if (components[i] is T found) return found;
        return null;
    }

    public static bool Has<T>(this List<Component> components) where T : class => components.First<T>() is not null;
}

public readonly struct ComponentsOfType<T> : IEnumerable<T> where T : class
{
    private readonly List<Component> _components;
    public ComponentsOfType(List<Component> components) => _components = components;

    public Enumerator GetEnumerator() => new(_components);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Goes by position, so a component added or removed while looping doesn't throw; it is simply seen or missed.
    public struct Enumerator : IEnumerator<T>
    {
        private readonly List<Component> _components;
        private int _next;
        public Enumerator(List<Component> components) { _components = components; _next = 0; Current = null!; }
        public T Current { get; private set; }
        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            while (_next < _components.Count)
            {
                if (_components[_next++] is T found) { Current = found; return true; }
            }
            return false;
        }

        public void Reset() => _next = 0;
        public void Dispose() { }
    }
}
