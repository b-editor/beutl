using System.Reflection;
using Beutl.Engine;

namespace Beutl.UnitTests.Engine;

[TestFixture]
public sealed class UsedWhenTests
{
    // A name or a value that no setting has would hide the property for good.
    [Test]
    public void A_condition_names_a_setting_of_the_object_and_values_that_it_can_have()
    {
        string[] wrong =
        [
            .. from type in typeof(EngineObject).Assembly.GetTypes()
               where type.IsAssignableTo(typeof(EngineObject))
               from property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
               from condition in property.GetCustomAttributes<UsedWhenAttribute>(inherit: false)
               let values = type.GetProperty(condition.Property)?.PropertyType.GetGenericArguments().SingleOrDefault()
               where condition.Values.Count == 0 ? values?.IsValueType != false : condition.Values.Any(value => value.GetType() != values)
               select $"{type.Name}.{property.Name}: {condition.Property}",
        ];

        Assert.That(wrong, Is.Empty);
    }
}
