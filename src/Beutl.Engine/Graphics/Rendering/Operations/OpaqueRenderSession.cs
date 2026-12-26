using System.Collections.ObjectModel;
using Beutl.Graphics.Rendering.Requests;

namespace Beutl.Graphics.Rendering;

public sealed class OpaqueRenderSession
{
    private readonly RenderExecutionSessionToken _token;
    private readonly IReadOnlyList<RenderResourceBinding> _resourceBindings;
    private readonly Func<OpaqueRenderSession, Rect, float?, OpaqueRenderOutput> _createOutput;
    private readonly Action<OpaqueRenderOutput> _publish;
    private readonly Action<
        OpaqueRenderOutput,
        Backend.IGraphicsContext,
        Backend.ITexture2D,
        SceneDepthMetadata
    >? _attachDepth;
    private readonly bool _requiresDepth;
    private readonly IReadOnlyList<RenderExecutionInput> _inputs;
    private readonly IReadOnlyList<RenderExecutionInputRange> _inputRanges;
    private readonly Rect _outputBounds;
    private readonly RenderPlacement _outputPlacement;
    private readonly float _outputScale;
    private readonly float _maxWorkingScale;
    private readonly RenderRequestOptions _requestOptions;

    internal OpaqueRenderSession(
        RenderExecutionSessionToken token,
        IList<RenderExecutionInput> inputs,
        IList<RenderExecutionInputRange> inputRanges,
        Rect outputBounds,
        RenderPlacement outputPlacement,
        float outputScale,
        float maxWorkingScale,
        RenderRequestOptions requestOptions,
        IReadOnlyList<RenderResourceBinding> resources,
        Func<OpaqueRenderSession, Rect, float?, OpaqueRenderOutput> createOutput,
        Action<OpaqueRenderOutput> publish,
        bool requiresDepth = false,
        Action<OpaqueRenderOutput, Backend.IGraphicsContext, Backend.ITexture2D, SceneDepthMetadata>? attachDepth = null
    )
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(inputRanges);
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(createOutput);
        ArgumentNullException.ThrowIfNull(publish);
        _token = token;
        RenderExecutionInputRange.AssertCover(inputs.Count, inputRanges);
        _inputs = new ReadOnlyCollection<RenderExecutionInput>(inputs);
        _inputRanges = new ReadOnlyCollection<RenderExecutionInputRange>(inputRanges);
        _outputBounds = outputBounds;
        _outputPlacement = outputPlacement;
        _outputScale = outputScale;
        _maxWorkingScale = maxWorkingScale;
        _requestOptions = requestOptions;
        _resourceBindings = resources;
        _createOutput = createOutput;
        _publish = publish;
        _requiresDepth = requiresDepth;
        _attachDepth = attachDepth;
    }

    internal RenderExecutionSessionToken Token => _token;

    /// <summary>Gets whether any downstream consumer in the compiled request requires scene depth from this output.</summary>
    internal bool RequiresDepth
    {
        get
        {
            _token.ThrowIfInactive();
            return _requiresDepth;
        }
    }

    public IReadOnlyList<RenderExecutionInput> Inputs
    {
        get
        {
            _token.ThrowIfInactive();
            return _inputs;
        }
    }

    /// <summary>
    /// Gets one stable flattened-input range per authored input handle, including zero-length ranges for handles
    /// that produced no runtime values.
    /// </summary>
    public IReadOnlyList<RenderExecutionInputRange> InputRanges
    {
        get
        {
            _token.ThrowIfInactive();
            return _inputRanges;
        }
    }

    public Rect OutputBounds
    {
        get
        {
            _token.ThrowIfInactive();
            return _outputBounds;
        }
    }

    /// <summary>The portion of the declared output requested on the current composition grid.</summary>
    public RenderPlacement OutputPlacement
    {
        get
        {
            _token.ThrowIfInactive();
            return _outputPlacement;
        }
    }

    public float OutputScale
    {
        get
        {
            _token.ThrowIfInactive();
            return _outputScale;
        }
    }

    public float MaxWorkingScale
    {
        get
        {
            _token.ThrowIfInactive();
            return _maxWorkingScale;
        }
    }

    public RenderIntent Intent
    {
        get
        {
            _token.ThrowIfInactive();
            return _requestOptions.Intent;
        }
    }

    public RenderRequestPurpose Purpose
    {
        get
        {
            _token.ThrowIfInactive();
            return _requestOptions.Purpose;
        }
    }

    internal void ReportPreviewWarning(string message)
    {
        _token.ThrowIfInactive();
        _requestOptions.ReportPreviewWarning(message);
    }

    /// <summary>Creates an unpublished output within the declared bounds.</summary>
    /// <param name="logicalBounds">The finite non-empty logical output bounds.</param>
    /// <param name="density">
    /// The optional finite positive density for this output. <see langword="null"/> uses
    /// the scale of <see cref="OutputPlacement"/>. The executor clamps either value to engine allocation limits.
    /// </param>
    public OpaqueRenderOutput CreateOutput(Rect logicalBounds, float? density = null)
    {
        _token.ThrowIfInactive();
        RenderDescriptionValidation.ThrowUnlessFiniteNonEmpty(logicalBounds, nameof(logicalBounds));
        if (density is { } value && (!float.IsFinite(value) || value <= 0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(density),
                density,
                "An opaque output density must be finite and positive."
            );
        }
        if (!_outputBounds.Contains(logicalBounds))
        {
            throw new ArgumentException(
                "An opaque output must be contained by the declared output bounds.",
                nameof(logicalBounds)
            );
        }

        return _createOutput(this, logicalBounds, density);
    }

    public void Publish(OpaqueRenderOutput output)
    {
        _token.ThrowIfInactive();
        ArgumentNullException.ThrowIfNull(output);
        output.Publish(this, _publish);
    }

    internal void AttachDepth(
        OpaqueRenderOutput output,
        Backend.IGraphicsContext graphicsContext,
        Backend.ITexture2D sourceDepth,
        SceneDepthMetadata metadata
    )
    {
        _token.ThrowIfInactive();
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(graphicsContext);
        ArgumentNullException.ThrowIfNull(sourceDepth);
        if (_attachDepth is null)
            throw new InvalidOperationException("This opaque render session does not accept depth attachments.");
        _attachDepth(output, graphicsContext, sourceDepth, metadata);
    }

    /// <summary>Uses the resource bound to a declared slot.</summary>
    public void UseResource<T>(RenderResourceSlot<T> slot, Action<T> use)
        where T : class
    {
        _token.UseResource(slot, _resourceBindings, use);
    }

    internal void UseResource<T>(RenderResource<T> resource, Action<T> use)
        where T : class
    {
        _token.UseResource(resource, _resourceBindings, use);
    }
}
