using System.Runtime.CompilerServices;
using Beutl.Collections;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

public static class ObjectRegenerator
{
    private static readonly ConditionalWeakTable<ICoreObject, object> s_sourceIds = [];

    public static void Regenerate<T>(T obj, out T newInstance)
        where T : class, ICoreObject, new()
    {
        newInstance = (T)ObjectRegeneration.Copy(obj, typeof(T));
        s_sourceIds.Add(newInstance, obj.Id.Value);
    }

    // The JSON keeps what ICopyRenewable objects renew; only the overloads that build objects renew it.
    public static void Regenerate(ICoreSerializable obj, out string json)
    {
        json = ObjectRegeneration.ToJson(obj);
    }

    public static void Regenerate(ICoreSerializable obj, Type actualType, out ICoreSerializable newInstance)
    {
        newInstance = ObjectRegeneration.Copy(obj, actualType);
    }

    public static void Regenerate<T>(T[] obj, out T[] newInstance)
        where T : class, ICoreObject, new()
    {
        var wrapper = new ListWrapper<T>();
        wrapper.Items.AddRange(obj);
        Regenerate(wrapper, out ListWrapper<T> copy);
        newInstance = copy.Items.ToArray();
        for (int i = 0; i < newInstance.Length; i++)
            s_sourceIds.Add(newInstance[i], obj[i].Id.Value);
    }

    // The Id of the object that a new copy was made from, for a view that shows the copy as it shows the original. Only the
    // first call finds it.
    internal static Guid? TakeSourceId(ICoreObject copy)
        => s_sourceIds.Remove(copy, out object? id) ? (Guid)id : null;

    public sealed class ListWrapper<T> : CoreObject
    {
        public ListWrapper()
        {
            ScanProperties<ListWrapper<T>>();
        }

        public IListProperty<T> Items { get; } = new ListProperty<T> { AffectsRender = false };
    }
}
