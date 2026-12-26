using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Beutl.Engine;
using Beutl.Extensibility;

namespace Beutl.PropertyAdapters;

public static class PropertyAdapterFactory
{
    private static readonly ConcurrentDictionary<
        (Type PropertyType, Type ValueType),
        Func<IProperty, CoreObject, IPropertyAdapter>
    > s_factories = [];
    private static readonly ConcurrentDictionary<
        Type,
        Func<IProperty, CoreObject, IPropertyAdapter>
    > s_engineFactories = [];

    static PropertyAdapterFactory()
    {
        TypeUnloadNotifier.TypesUnloading += OnTypesUnloading;
    }

    private static void OnTypesUnloading(Type[] types)
    {
        foreach (var key in s_factories.Keys)
        {
            if (
                Array.Exists(types, t =>
                    TypeUnloadNotifier.ContainsTypeRecursive(key.PropertyType, t)
                    || TypeUnloadNotifier.ContainsTypeRecursive(key.ValueType, t)
                )
            )
            {
                s_factories.TryRemove(key, out _);
            }
        }

        foreach (Type key in s_engineFactories.Keys)
        {
            if (Array.Exists(types, t => TypeUnloadNotifier.ContainsTypeRecursive(key, t)))
            {
                s_engineFactories.TryRemove(key, out _);
            }
        }
    }

    public static List<IPropertyAdapter> CreateAdapters(EngineObject obj)
    {
        IReadOnlyList<IProperty> properties = obj.GetDisplayProperties();
        var adapters = new List<IPropertyAdapter>(properties.Count);
        foreach (var property in properties)
        {
            adapters.Add(CreateAdapter(property, obj));
        }

        return adapters;
    }

    public static IPropertyAdapter CreateAdapter(IProperty property, EngineObject obj) =>
        CreateAdapter(property, (CoreObject)obj);

    public static IPropertyAdapter CreateAdapter(IProperty property, CoreObject obj)
    {
        var factory = s_factories.GetOrAdd((property.GetType(), property.ValueType), static key =>
        {
            Type adapterType;
            var propertyType = key.PropertyType;
            if (propertyType.IsGenericType)
            {
                var genericTypeDef = propertyType.GetGenericTypeDefinition();
                if (genericTypeDef == typeof(AnimatableProperty<>))
                {
                    adapterType = typeof(AnimatablePropertyAdapter<>).MakeGenericType(key.ValueType);
                }
                else if (genericTypeDef == typeof(SimpleProperty<>))
                {
                    adapterType = typeof(SimplePropertyAdapter<>).MakeGenericType(key.ValueType);
                }
                else
                {
                    adapterType = typeof(EnginePropertyAdapter<>).MakeGenericType(key.ValueType);
                }
            }
            else
            {
                adapterType = typeof(EnginePropertyAdapter<>).MakeGenericType(key.ValueType);
            }

            return CompileFactory(adapterType);
        });

        return factory(property, obj);
    }

    public static IPropertyAdapter CreateEngineAdapter(IProperty property, CoreObject obj)
    {
        var factory = s_engineFactories.GetOrAdd(property.ValueType, static valueType =>
            CompileFactory(typeof(EnginePropertyAdapter<>).MakeGenericType(valueType))
        );
        return factory(property, obj);
    }

    // attributes describe the property in place of its own, as those of an animated property describe the value of a keyframe.
    internal static IPropertyAdapter CreateEngineAdapter(IProperty property, CoreObject obj, Attribute[] attributes) =>
        (IPropertyAdapter)
            Activator.CreateInstance(
                typeof(EnginePropertyAdapter<>).MakeGenericType(property.ValueType),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                [property, obj, attributes],
                culture: null
            )!;

    private static Func<IProperty, CoreObject, IPropertyAdapter> CompileFactory(Type adapterType)
    {
        ConstructorInfo[] ctors = adapterType.GetConstructors();
        ConstructorInfo ctor = ctors.FirstOrDefault(c =>
            c.GetParameters() is [_, var p1] && p1.ParameterType == typeof(CoreObject)
        ) ?? ctors.First(c => c.GetParameters().Length == 2);
        ParameterInfo[] parameters = ctor.GetParameters();
        ParameterExpression propParam = Expression.Parameter(typeof(IProperty), "property");
        ParameterExpression objParam = Expression.Parameter(typeof(CoreObject), "obj");
        NewExpression call = Expression.New(
            ctor,
            Expression.Convert(propParam, parameters[0].ParameterType),
            Expression.Convert(objParam, parameters[1].ParameterType)
        );
        return Expression
            .Lambda<Func<IProperty, CoreObject, IPropertyAdapter>>(
                Expression.Convert(call, typeof(IPropertyAdapter)),
                propParam,
                objParam
            )
            .Compile();
    }
}
