using SkiaSharp;

namespace Beutl.Graphics;

public partial class ImmediateCanvas
{
    private enum CanvasStateKind : byte
    {
        NoOp,
        SKCanvas,
        Layer,
        DeviceSpace,
        Mask,
        BlendMode,
        DirectBlendMode,
        Opacity,
        DirectOpacity,
    }

    private readonly struct CanvasStateEntry
    {
        private readonly CanvasStateKind _kind;
        private readonly int _count;
        private readonly bool _flag;
        private readonly BlendMode _blendMode;
        private readonly BlendMode? _directBlendMode;
        private readonly float _floatValue;
        private readonly float? _directOpacity;
        private readonly Matrix _prevTransform;
        private readonly Matrix _prevBaseTransform;
        private readonly SKPaint? _paint;
        private readonly SKColorFilter? _directOpacityFilter;
        private readonly CachedOpacityColorFilter? _filterLease;

        private CanvasStateEntry(
            CanvasStateKind kind,
            int count = 0,
            bool flag = false,
            BlendMode blendMode = default,
            BlendMode? directBlendMode = null,
            float floatValue = 0f,
            float? directOpacity = null,
            Matrix prevTransform = default,
            Matrix prevBaseTransform = default,
            SKPaint? paint = null,
            SKColorFilter? directOpacityFilter = null,
            CachedOpacityColorFilter? filterLease = null)
        {
            _kind = kind;
            _count = count;
            _flag = flag;
            _blendMode = blendMode;
            _directBlendMode = directBlendMode;
            _floatValue = floatValue;
            _directOpacity = directOpacity;
            _prevTransform = prevTransform;
            _prevBaseTransform = prevBaseTransform;
            _paint = paint;
            _directOpacityFilter = directOpacityFilter;
            _filterLease = filterLease;
        }

        public bool IsSaveLayer => _kind is CanvasStateKind.Layer
            or CanvasStateKind.Mask
            or CanvasStateKind.BlendMode
            or CanvasStateKind.Opacity;

        public static CanvasStateEntry NoOp() => new(CanvasStateKind.NoOp);

        public static CanvasStateEntry SKCanvas(int count, Matrix prevTransform)
            => new(CanvasStateKind.SKCanvas, count: count, prevTransform: prevTransform);

        public static CanvasStateEntry Layer(int count, Matrix prevTransform)
            => new(CanvasStateKind.Layer, count: count, prevTransform: prevTransform);

        public static CanvasStateEntry DeviceSpace(int count, float prevDensity, Matrix prevTransform, Matrix prevBaseTransform)
            => new(CanvasStateKind.DeviceSpace, count: count, floatValue: prevDensity,
                prevTransform: prevTransform, prevBaseTransform: prevBaseTransform);

        public static CanvasStateEntry Mask(int count, bool invert, SKPaint paint)
            => new(CanvasStateKind.Mask, count: count, flag: invert, paint: paint);

        public static CanvasStateEntry BlendModeState(BlendMode blendMode, bool productRectangleCoverage, int count)
            => new(CanvasStateKind.BlendMode, count: count, flag: productRectangleCoverage, blendMode: blendMode);

        public static CanvasStateEntry DirectBlendModeState(
            BlendMode blendMode, BlendMode? directBlendMode, int count, Matrix prevTransform)
            => new(CanvasStateKind.DirectBlendMode, count: count, blendMode: blendMode,
                directBlendMode: directBlendMode, prevTransform: prevTransform);

        public static CanvasStateEntry OpacityState(float opacity, int count)
            => new(CanvasStateKind.Opacity, count: count, floatValue: opacity);

        public static CanvasStateEntry DirectOpacityState(
            float opacity, float? directOpacity, SKColorFilter? directOpacityFilter, CachedOpacityColorFilter? filterLease)
            => new(CanvasStateKind.DirectOpacity, floatValue: opacity, directOpacity: directOpacity,
                directOpacityFilter: directOpacityFilter, filterLease: filterLease);

        public void Pop(ImmediateCanvas canvas)
        {
            switch (_kind)
            {
                case CanvasStateKind.NoOp:
                    break;

                case CanvasStateKind.SKCanvas:
                    canvas.Canvas.RestoreToCount(_count);
                    canvas._currentTransform = _prevTransform;
                    break;

                case CanvasStateKind.Layer:
                    canvas._activeSaveLayerCount--;
                    canvas.Canvas.RestoreToCount(_count);
                    canvas._currentTransform = _prevTransform;
                    break;

                case CanvasStateKind.DeviceSpace:
                    canvas.Canvas.RestoreToCount(_count);
                    canvas._currentTransform = _prevTransform;
                    canvas._currentDensity = _floatValue;
                    canvas._currentBaseTransform = _prevBaseTransform;
                    break;

                case CanvasStateKind.Mask:
                    canvas._activeSaveLayerCount--;
                    canvas.SharedFillPaint.Reset();
                    canvas.SharedFillPaint.BlendMode = _flag ? SKBlendMode.DstOut : SKBlendMode.DstIn;

                    canvas.Canvas.SaveLayer(canvas.SharedFillPaint);
                    using (SKPaint maskPaint = _paint!)
                    {
                        canvas.Canvas.DrawPaint(maskPaint);
                    }

                    canvas.Canvas.Restore();
                    canvas.Canvas.RestoreToCount(_count);
                    break;

                case CanvasStateKind.BlendMode:
                    canvas._activeSaveLayerCount--;
                    canvas.Canvas.RestoreToCount(_count);
                    canvas.BlendMode = _blendMode;
                    canvas._productRectangleCoverage = _flag;
                    break;

                case CanvasStateKind.DirectBlendMode:
                    canvas.Canvas.RestoreToCount(_count);
                    canvas._currentTransform = _prevTransform;
                    canvas.BlendMode = _blendMode;
                    canvas._directBlendMode = _directBlendMode;
                    break;

                case CanvasStateKind.Opacity:
                    canvas._activeSaveLayerCount--;
                    // The opacity rides on the layer paint's color filter, so restoring the layer applies it.
                    canvas.Canvas.RestoreToCount(_count);
                    canvas.Opacity = _floatValue;
                    break;

                case CanvasStateKind.DirectOpacity:
                    canvas.Opacity = _floatValue;
                    canvas._directOpacity = _directOpacity;
                    canvas._directOpacityFilter = _directOpacityFilter;
                    _filterLease?.Release();
                    break;
            }
        }
    }
}
