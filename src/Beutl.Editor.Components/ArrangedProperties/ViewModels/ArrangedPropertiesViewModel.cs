using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.ArrangedProperties.ViewModels;

public sealed class ArrangedPropertiesViewModel(IReadOnlyList<IPropertyAdapter> properties) : IPropertyEditorContext, ISharedEditorViewModel, IServiceProvider
{
    private static readonly string[] s_order =
    [
        nameof(SpotLight3D.Position), nameof(Camera3D.Target), nameof(SpotLight3D.Direction), nameof(SpotLight3D.InnerConeAngle),
        nameof(SpotLight3D.OuterConeAngle), nameof(Light3D.Color), nameof(Light3D.Intensity), nameof(SpotLight3D.Range), nameof(Light3D.CastsShadow),
        nameof(Light3D.ShadowStrength), nameof(Light3D.ShadowSoftness), nameof(PerspectiveCamera.FieldOfView), nameof(OrthographicCamera.Width),
        nameof(Camera3D.Roll),
    ];

    private static readonly string[] s_details =
    [
        nameof(SpotLight3D.ConstantAttenuation), nameof(SpotLight3D.LinearAttenuation), nameof(SpotLight3D.QuadraticAttenuation),
        nameof(DirectionalLight3D.ShadowDistance), nameof(DirectionalLight3D.ShadowMapSize), nameof(Light3D.ShadowBias),
        nameof(Light3D.ShadowNormalBias), nameof(Camera3D.NearPlane), nameof(Camera3D.FarPlane), nameof(Camera3D.Up),
    ];

    // What a switch turns on stands below it.
    private static readonly string[] s_rowStarts = [nameof(Light3D.CastsShadow), nameof(Light3D.ShadowStrength), nameof(PerspectiveCamera.DepthOfField), nameof(PerspectiveCamera.FocusMode)];

    private readonly CompositeDisposable _subscriptions = [];
    private IServiceProvider? _parentServices;
    private bool _editorsCreated;

    public PropertyEditorExtension Extension => ArrangedPropertiesExtension.Instance;

    public CoreList<IPropertyEditorContext> Properties { get; } = [];

    // What is used most, in its order.
    public CoreList<IPropertyEditorContext> Rows { get; } = [];

    public CoreList<IPropertyEditorContext> Details { get; } = [];

    // Those that never share a row with the one before.
    internal List<object> RowStarts { get; } = [];

    // Whether one of the details has an effect now.
    public ReactivePropertySlim<bool> HasDetails { get; } = new();

    // They are open from the start when one of them was changed.
    public ReactivePropertySlim<bool> IsExpanded { get; } = new();

    public object? GetService(Type serviceType) => _parentServices?.GetService(serviceType);

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        if (visitor is not IServiceProvider services) return;

        _parentServices = services;
        CreateEditors();
        var childVisitor = new ChildVisitor(this);
        foreach (IPropertyEditorContext editor in Properties)
            editor.Accept(childVisitor);
        if (_subscriptions.Count == 0) FollowDetails();
    }

    private void CreateEditors()
    {
        if (_editorsCreated) return;
        _editorsCreated = true;

        if (_parentServices?.GetService<IPropertyEditorFactory>() is not { } factory) return;

        bool isInNode = PropertiesEditorViewModel.SurfaceOf(this).IsInNode();
        foreach (IPropertyAdapter property in properties.OrderBy(PlaceOf))
        {
            IProperty edited = property.GetEngineProperty()!;
            bool isDetail = s_details.Contains(edited.Name);
            // The angle says what this did.
            if (edited.Name == nameof(Camera3D.Up) && !IsChangedAnywhere(edited)) continue;

            // In a node each row has a port for the whole direction.
            IEnumerable<IPropertyAdapter> parts = !isInNode && edited.Name == nameof(SpotLight3D.Direction) && property is IAnimatablePropertyAdapter<Vector3> direction
                ? [new MovingDirectionAngleAdapter(direction, isVertical: false), new MovingDirectionAngleAdapter(direction, isVertical: true)]
                : [property];
            foreach (IPropertyAdapter part in parts)
            {
                if (factory.CreateEditor(part) is not { } editor) continue;

                Properties.Add(editor);
                (isDetail ? Details : Rows).Add(editor);
                if (s_rowStarts.Contains(edited.Name)) RowStarts.Add(editor);
            }

            if (isDetail && IsChangedAnywhere(edited)) IsExpanded.Value = true;
        }

        // What is not in the lists, such as the settings of a light of an extension, comes after what is.
        static int PlaceOf(IPropertyAdapter property)
        {
            string name = property.GetEngineProperty()!.Name;
            int place = s_order.IndexOf(name);
            return place >= 0 ? place : s_details.IndexOf(name) is >= 0 and var detail ? s_order.Length + 1 + detail : s_order.Length;
        }
    }

    private void FollowDetails()
    {
        HasDetails.Value = Details.Any(detail => detail is not IOptionalEditor { HasContent: not null });
        if (HasDetails.Value) return;

        Details.OfType<IOptionalEditor>().Select(detail => (IObservable<bool>)detail.HasContent!)
            .CombineLatest(shown => shown.Any(one => one))
            .Subscribe(any => HasDetails.Value = any)
            .DisposeWith(_subscriptions);
    }

    // In one of the selected elements.
    private bool IsChangedAnywhere(IProperty property)
        => IsChanged(property)
            || property.GetOwnerObject() is EngineObject owner && _parentServices?.GetService<MultiElementEditSession>() is { } session
            && session.FindEditableTargets(owner).Any(other => other.Properties.FirstOrDefault(one => one.Name == property.Name) is { } own && IsChanged(own));

    private static bool IsChanged(IProperty property)
        => !Equals(property.Value, property.DefaultValue) || property is IExpressionProperty { HasExpression: true } || property.GetPropertyAnimation() is not null;

    public void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue(nameof(IsExpanded), out bool isExpanded)) IsExpanded.Value = isExpanded;
        NestedEditorContextHelper.ReadEditorArray(json, nameof(Properties), Properties);
    }

    public void WriteToJson(JsonObject json)
    {
        json[nameof(IsExpanded)] = IsExpanded.Value;
        NestedEditorContextHelper.WriteEditorArray(json, nameof(Properties), Properties);
    }

    public void Dispose()
    {
        _subscriptions.Dispose();
        foreach (IPropertyEditorContext editor in Properties) editor.Dispose();
        HasDetails.Dispose();
        IsExpanded.Dispose();
    }
}
