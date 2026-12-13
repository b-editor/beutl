using Beutl.Graphics.Backend;
using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// Ref-counted immutable GPU snapshot of a top-down, linear view-space <see cref="TextureFormat.R32Float"/>
/// scene depth buffer (<c>0.0</c> encodes far-plane clear / background).
/// </summary>
internal sealed class RenderDepthSnapshot : IDisposable
{
    private sealed class SharedTexture(ITexture2D texture)
    {
        private int _refCount = 1;

        public ITexture2D Texture { get; } = texture;

        public bool IsDisposed => Volatile.Read(ref _refCount) <= 0;

        public SharedTexture AddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                    throw new ObjectDisposedException(nameof(RenderDepthSnapshot));
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return this;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                Texture.Dispose();
        }
    }

    private readonly SharedTexture _shared;
    private int _disposed;

    private RenderDepthSnapshot(
        SharedTexture shared,
        ShaderImageFrame frame,
        SceneDepthMetadata metadata)
    {
        _shared = shared;
        Frame = frame;
        Metadata = metadata;
    }

    public ITexture2D Texture
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _shared.Texture;
        }
    }

    public ShaderImageFrame Frame { get; }

    public SceneDepthMetadata Metadata { get; }

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0 || _shared.IsDisposed;

    /// <summary>Wraps an already-owned <see cref="TextureFormat.R32Float"/> texture.</summary>
    public static RenderDepthSnapshot TakeOwnership(
        ITexture2D texture,
        ShaderImageFrame frame,
        SceneDepthMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (texture.Format != TextureFormat.R32Float)
            throw new ArgumentException("Scene depth snapshots must use TextureFormat.R32Float.", nameof(texture));
        return new RenderDepthSnapshot(new SharedTexture(texture), frame, metadata);
    }

    /// <summary>Copies <paramref name="source"/> on the GPU into an independent snapshot.</summary>
    public static RenderDepthSnapshot CopyFrom(
        IGraphicsContext context,
        ITexture2D source,
        ShaderImageFrame frame,
        SceneDepthMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(source);
        ITexture2D copy = context.CreateTexture2D(source.Width, source.Height, TextureFormat.R32Float);
        try
        {
            context.CopyTexture(source, copy);
            copy.PrepareForSampling();
            return TakeOwnership(copy, frame, metadata);
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    /// <summary>Creates a lightweight handle sharing ownership of the underlying GPU depth texture.</summary>
    public RenderDepthSnapshot AddRef()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new RenderDepthSnapshot(_shared.AddRef(), Frame, Metadata);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _shared.Release();
    }
}
