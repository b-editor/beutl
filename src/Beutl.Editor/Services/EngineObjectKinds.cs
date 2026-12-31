using Beutl.Engine;

namespace Beutl.Editor.Services;

internal static class EngineObjectKinds
{
    // Whether two objects are of one kind: of one type, or of types that share a base below EngineObject, as a text and a
    // shape share Drawable. Such objects share the properties of that base.
    public static bool Same(CoreObject a, CoreObject b)
    {
        Type typeA = a.GetType();
        Type typeB = b.GetType();
        if (typeA == typeB) return true;

        for (Type? type = typeA.BaseType; type != null; type = type.BaseType)
        {
            if (type == typeof(EngineObject) || !type.IsSubclassOf(typeof(EngineObject))) return false;
            if (type.IsAssignableFrom(typeB)) return true;
        }

        return false;
    }
}
