using System.Reactive.Subjects;

using Beutl.Animation.Easings;
using Beutl.Editor.Infrastructure;
using Beutl.Editor.Operations;

namespace Beutl.Editor.Observers;

public sealed class SpringEasingOperationObserver : IOperationObserver
{
    private readonly Subject<ChangeOperation> _operations = new();
    private readonly IDisposable? _subscription;
    private readonly SpringEasing _easing;
    private readonly OperationSequenceGenerator _sequenceNumberGenerator;
    private readonly CoreObject? _parent;
    private readonly string _propertyPath;
    private readonly HashSet<string>? _propertyPathsToTrack;
    private readonly HashSet<string>? _propertiesToTrack;

    // The last known values of the parameters, in the order of SpringEasing.ParameterNames.
    private readonly float[] _values;

    public SpringEasingOperationObserver(
        IObserver<ChangeOperation>? observer,
        SpringEasing easing,
        OperationSequenceGenerator sequenceNumberGenerator,
        CoreObject? parent,
        string propertyPath = "",
        HashSet<string>? propertyPathsToTrack = null)
    {
        _easing = easing;
        _sequenceNumberGenerator = sequenceNumberGenerator;
        _parent = parent;
        _propertyPath = propertyPath;
        _propertyPathsToTrack = propertyPathsToTrack;

        _values = [.. easing.ParameterNames.Select(ReadValue)];

        if (observer != null)
        {
            _subscription = _operations.Subscribe(observer);
        }

        _propertiesToTrack = OperationObserverHelpers.GetTrackedChildNames(_propertyPathsToTrack, _propertyPath);

        _easing.Changed += OnEasingChanged;
    }

    public IObservable<ChangeOperation> Operations => _operations;

    public void Dispose()
    {
        _easing.Changed -= OnEasingChanged;
        _subscription?.Dispose();
        _operations.OnCompleted();
    }

    private void OnEasingChanged(object? sender, EventArgs e)
    {
        bool suppressed = PublishingSuppression.IsSuppressed;
        for (int i = 0; i < _values.Length; i++)
        {
            string name = _easing.ParameterNames[i];
            if (!suppressed)
            {
                if (!(ReadValue(name) != _values[i] && ShouldTrack(name))) continue;

                PublishChange(name, ReadValue(name), _values[i]);
            }

            // Read again, since a subscriber can have changed it.
            _values[i] = ReadValue(name);
        }
    }

    private float ReadValue(string name)
        => _easing.TryGetParameter(name, out float value) ? value : throw new ArgumentException($"Unknown property name: {name}", nameof(name));

    private bool ShouldTrack(string propertyName)
    {
        return _propertiesToTrack?.Contains(propertyName) != false;
    }

    private void PublishChange(string propertyName, float newValue, float oldValue)
    {
        string fullPath = OperationObserverHelpers.AppendPath(_propertyPath, propertyName);

        var operation = new UpdateSpringEasingOperation(_easing, fullPath, newValue, oldValue)
        {
            SequenceNumber = _sequenceNumberGenerator.GetNext(),
            Parent = _parent
        };
        _operations.OnNext(operation);
    }
}
