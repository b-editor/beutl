using SkiaSharp;

namespace Beutl.Graphics.Effects;

public sealed class SKImageFilterBuilder : IDisposable
{
    private SKImageFilter? _filter;
    private SKColorFilter? _colorFilter;

    public void AppendSkiaFilter<T>(
        T data,
        FilterEffectExecutor executor,
        Func<T, SKImageFilter?, FilterEffectExecutor, SKImageFilter?> factory
    )
    {
        SKImageFilter? inner = GetFilter();
        ReplaceFilter(inner, factory(data, inner, executor));
    }

    internal void AppendSkiaFilter<T>(T data, Func<T, SKImageFilter?, SKImageFilter?> factory)
    {
        SKImageFilter? inner = GetFilter();
        ReplaceFilter(inner, factory(data, inner));
    }

    /// <summary>
    /// Makes <paramref name="outer"/>, which wraps <paramref name="inner"/>, the chain's filter; a factory that
    /// declined leaves the chain as it is.
    /// </summary>
    private void ReplaceFilter(SKImageFilter? inner, SKImageFilter? outer)
    {
        if (outer != null)
        {
            _filter = outer;
            inner?.Dispose();
        }
    }

    public void AppendSKColorFilter<T>(
        T data,
        FilterEffectExecutor executor,
        Func<T, FilterEffectExecutor, SKColorFilter?> factory
    )
    {
        SKColorFilter? inner = _colorFilter;
        SKColorFilter? outer = factory(data, executor);

        if (outer != null && inner != null)
        {
            _colorFilter = SKColorFilter.CreateCompose(outer, inner);
            inner.Dispose();
            outer.Dispose();
        }
        else if (outer != null)
        {
            _colorFilter = outer;
        }
    }

    public bool HasFilter() => _filter != null || _colorFilter != null;

    public SKImageFilter? GetFilter()
    {
        if (_colorFilter != null)
        {
            SKImageFilter? inner = _filter;
            _filter = SKImageFilter.CreateColorFilter(_colorFilter, inner);
            inner?.Dispose();
            // AppendSkiaFilter calls this mid-chain to take the filter built so far as its input, so a color
            // filter left pending here would be folded in again by the next call and applied twice. Skia
            // holds its own reference to what it folded.
            _colorFilter.Dispose();
            _colorFilter = null;
        }

        return _filter;
    }

    public void Clear()
    {
        _filter?.Dispose();
        _filter = null;
        _colorFilter?.Dispose();
        _colorFilter = null;
    }

    public void Dispose()
    {
        Clear();
    }
}
