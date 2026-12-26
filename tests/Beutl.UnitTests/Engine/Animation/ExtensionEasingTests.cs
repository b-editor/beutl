using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Serialization;

namespace Beutl.UnitTests.Engine.Animation;

public class ExtensionEasingTests
{
    [Test]
    public void A_key_frame_round_trips_parameters_without_public_properties()
    {
        var easing = new ExtensionPowerEasing();
        easing.TrySetParameter("Power", 3);
        var frame = new KeyFrame<float> { Easing = { Value = easing } };

        JsonObject json = CoreSerializer.SerializeToJsonObject(frame);
        var restored =
            (KeyFrame<float>)
                CoreSerializer.DeserializeFromJsonObject(
                    JsonNode.Parse(json.ToJsonString())!.AsObject(),
                    typeof(KeyFrame<float>)
                );

        Assert.That(restored.Easing.Value, Is.TypeOf<ExtensionPowerEasing>());
        Assert.That(restored.Easing.Value.Ease(0.5f), Is.EqualTo(0.125f));
    }
}

public sealed class ExtensionPowerEasing : Easing
{
    private float _power = 1;

    public override IReadOnlyList<string> ParameterNames => ["Power"];

    public override bool TryGetParameter(string name, out float value)
    {
        value = _power;
        return name == "Power";
    }

    public override bool TrySetParameter(string name, float value)
    {
        if (name != "Power")
            return false;
        _power = value;
        return true;
    }

    public override float Ease(float progress) => MathF.Pow(progress, _power);
}
