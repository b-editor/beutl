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

    private float _mass;
    private float _stiffness;
    private float _damping;
    private float _initialVelocity;

    public SpringEasingOperationObserver(
        IObserver<ChangeOperation>? observer,
        SpringEasing easing,
        OperationSequenceGenerator sequenceNumberGenerator,
        CoreObject? parent,
        string propertyPath = "",
        HashSet<string>? propertyPathsToTrack = null
    )
    {
        _easing = easing;
        _sequenceNumberGenerator = sequenceNumberGenerator;
        _parent = parent;
        _propertyPath = propertyPath;
        _propertyPathsToTrack = propertyPathsToTrack;

        _mass = easing.Mass;
        _stiffness = easing.Stiffness;
        _damping = easing.Damping;
        _initialVelocity = easing.InitialVelocity;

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
        if (PublishingSuppression.IsSuppressed)
        {
            _mass = _easing.Mass;
            _stiffness = _easing.Stiffness;
            _damping = _easing.Damping;
            _initialVelocity = _easing.InitialVelocity;
            return;
        }

        if (_easing.Mass != _mass && ShouldTrack(nameof(SpringEasing.Mass)))
        {
            PublishChange(nameof(SpringEasing.Mass), _easing.Mass, _mass);
            _mass = _easing.Mass;
        }

        if (_easing.Stiffness != _stiffness && ShouldTrack(nameof(SpringEasing.Stiffness)))
        {
            PublishChange(nameof(SpringEasing.Stiffness), _easing.Stiffness, _stiffness);
            _stiffness = _easing.Stiffness;
        }

        if (_easing.Damping != _damping && ShouldTrack(nameof(SpringEasing.Damping)))
        {
            PublishChange(nameof(SpringEasing.Damping), _easing.Damping, _damping);
            _damping = _easing.Damping;
        }

        if (_easing.InitialVelocity != _initialVelocity && ShouldTrack(nameof(SpringEasing.InitialVelocity)))
        {
            PublishChange(nameof(SpringEasing.InitialVelocity), _easing.InitialVelocity, _initialVelocity);
            _initialVelocity = _easing.InitialVelocity;
        }
    }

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
            Parent = _parent,
        };
        _operations.OnNext(operation);
    }
}
