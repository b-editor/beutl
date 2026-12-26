using System.Globalization;
using Avalonia.Threading;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Language;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel
{
    private readonly Dictionary<Element, string?> _flowInputWarnings = [];

    internal event Action? FlowInputWarningsInvalidated;

    internal string? GetFlowInputWarning(Element element)
    {
        string? warning = null;
        if (_flowInputWarnings.TryGetValue(element, out string? cached))
        {
            warning = cached;
        }
        else
        {
            bool hasFlowOp = false;
            var objects = element.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                if (objects[i] is IFlowInputOperator)
                {
                    hasFlowOp = true;
                    break;
                }
            }

            if (hasFlowOp)
            {
                IReadOnlyList<EngineObject> missing = FlowInputDiagnostics.FindMissingInputs(Scene, element);
                warning = missing.Count == 0 ? null : string.Join("\n\n", missing.Select(obj =>
                    FormatMissingInputMessage((IFlowInputOperator)obj, TypeDisplayHelpers.GetLocalizedName(obj.GetType()))));
            }

            _flowInputWarnings.Add(element, warning);
        }

        if (GraphicsContextFactory.Predict3DRenderingSupport())
        {
            return warning;
        }

        bool hasEnabledScene3D = false;
        var elementObjects = element.Objects;
        for (int i = 0; i < elementObjects.Count; i++)
        {
            if (elementObjects[i] is Scene3D { IsEnabled.Value: true })
            {
                hasEnabledScene3D = true;
                break;
            }
        }

        if (!hasEnabledScene3D)
        {
            return warning;
        }

        string backendUnavailable = MessageStrings.Scene3DBackendUnavailable;
        return warning is null ? backendUnavailable : string.Join("\n\n", backendUnavailable, warning);
    }

    private string FormatMissingInputMessage(IFlowInputOperator inputOperator, string localizedName)
    {
        try
        {
            return string.Format(CultureInfo.CurrentCulture, inputOperator.MissingInputMessage, localizedName);
        }
        catch (FormatException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not format the missing input message for {OperatorType}.",
                inputOperator.GetType());
            return string.Format(
                CultureInfo.CurrentCulture,
                MessageStrings.FlowInputMissingExtension,
                localizedName);
        }
    }

    private void TrackFlowInputWarnings()
    {
        Scene.Edited += OnEdited;
        Disposable.Create(() => Scene.Edited -= OnEdited).AddTo(_disposables);
        Scene.FrameRate.GetObservable().Skip(1)
            .Subscribe(_ => Invalidate()).AddTo(_disposables);
        GraphicsContextFactory.SharedContextSettled += OnSharedContextSettled;
        Disposable.Create(() => GraphicsContextFactory.SharedContextSettled -= OnSharedContextSettled).AddTo(_disposables);

        // The timeline can open before the first render finds out that this machine cannot draw 3D.
        void OnSharedContextSettled()
        {
            if (!GraphicsContextFactory.Predict3DRenderingSupport())
                Invalidate();
        }

        void OnEdited(object? sender, EventArgs e)
        {
            // Scene publishes unrelated edits too, including animated property changes and layer mute/solo.
            if (sender is IProperty property)
            {
                bool affectsInputs = property.GetOwnerObject() switch
                {
                    PortalObject portal => ReferenceEquals(property, portal.Count) || ReferenceEquals(property, portal.Clear)
                        || ReferenceEquals(property, portal.IsEnabled),
                    ClipTransition => true,
                    EngineObject obj => ReferenceEquals(property, obj.IsEnabled)
                        || obj is IFlowInputOperator
                        || (obj is Scene3D scene3D && ReferenceEquals(property, scene3D.Skybox)),
                    _ => false
                };
                if (!affectsInputs) return;
            }
            else if (sender is TimelineLayer)
            {
                return;
            }

            Invalidate();
        }

        void Invalidate()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(Invalidate);
                return;
            }

            if (_isDisposed) return;
            _flowInputWarnings.Clear();
            FlowInputWarningsInvalidated?.Invoke();
        }
    }
}
