using Beutl.Composition;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using AvaPoint = Avalonia.Point;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPoint = Beutl.Graphics.Point;

namespace Beutl.Views;

public partial class PlayerView
{
    // The handles at the ends of the lines of a text that is wrapped. They change the length of its lines and leave the letters as
    // they are.
    private sealed partial class MouseControlTransformHandles
    {
        // Edited is what a drag writes, or null when the links of the length end nowhere. While the length grows by 1, the point
        // that the text turns around moves by OriginShare, and the text moves back by AlignmentShare in its place in the frame.
        private sealed record TextBoxState(
            IProperty<float>? Edited,
            KeyFrameState<float>? KeyFrames,
            (float prev, float next) KeyFrameStart,
            float Start,
            float OriginShare,
            float AlignmentShare);

        private TextBoxState? _textBox;

        // Null when the handle that is dragged does not change the length of lines.
        private TextBoxState? FindTextBox(Drawable drawable, CompositionContext context)
        {
            if (drawable is not TextBlock text || TextBoxes.FindLineLength(text, context) is not { } length) return null;

            bool horizontal = ReferenceEquals(length, text.BoxWidth);
            if (horizontal != Kind is TransformHandlesOverlay.HandleKind.Left or TransformHandlesOverlay.HandleKind.Right) return null;

            var edited = PropertyLinks.FindEdited(length) as IProperty<float>;
            float start = length.Evaluate(context);
            KeyFrameState<float>? keyFrames = edited is null ? null : FindKf(edited);
            RelativePoint origin = text.TransformOrigin.Evaluate(context);
            return new TextBoxState(
                edited, keyFrames, CaptureStartValues(keyFrames, start), start,
                origin.Unit == RelativeUnit.Absolute ? 0 : horizontal ? origin.Point.X : origin.Point.Y,
                horizontal
                    ? text.AlignmentX.Evaluate(context) switch { AlignmentX.Left => 0, AlignmentX.Right => 1, _ => 0.5f }
                    : text.AlignmentY.Evaluate(context) switch { AlignmentY.Top => 0, AlignmentY.Bottom => 1, _ => 0.5f });
        }

        // The end of the lines opposite the handle stays where it is.
        private void HandleTextBoxEdge(PressState press, EnsuredState ensured, TextBoxState box, AvaPoint currentImg)
        {
            // The length can follow that of a locked element, and then the text must not move either.
            if (box.Edited is null || View.RefusesEdit(box.Edited.GetOwnerObject() as IHierarchical)) return;

            BtlPoint pointer = ImagePointToStartLocal(press, currentImg);
            bool horizontal = Kind is TransformHandlesOverlay.HandleKind.Left or TransformHandlesOverlay.HandleKind.Right;
            bool grabsStart = Kind is TransformHandlesOverlay.HandleKind.Left or TransformHandlesOverlay.HandleKind.Top;
            float outward = (horizontal, grabsStart) switch
            {
                (true, true) => press.LocalBounds.Left - pointer.X,
                (true, false) => pointer.X - press.LocalBounds.Right,
                (false, true) => press.LocalBounds.Top - pointer.Y,
                (false, false) => pointer.Y - press.LocalBounds.Bottom,
            };
            float length = MathF.Max(1, MathF.Round(box.Start + outward));
            if (!float.IsFinite(length)) return;

            float change = length - box.Start;
            WriteScalar(box.Edited, box.KeyFrames, box.KeyFrameStart, change, length);

            if (ensured.AfterGroup is not { } afterGroup) return;

            BtlPoint target = press.StartUserMatrix.Transform(Along(grabsStart ? box.Start : 0));
            BtlPoint pivot = press.PivotLocal + Along(change * box.OriginShare);
            BtlPoint moved = Along(change * (box.OriginShare - box.AlignmentShare));
            if (SolveTranslation(
                    ensured, target, Along(grabsStart ? length : 0), pivot,
                    BtlMatrix.CreateTranslation(moved.X, moved.Y) * afterGroup) is not var (deltaX, deltaY))
            {
                return;
            }

            WriteTranslate(ensured, deltaX, ensured.StartTransX + deltaX, deltaY, ensured.StartTransY + deltaY);

            BtlPoint Along(float value) => horizontal ? new BtlPoint(value, 0) : new BtlPoint(0, value);
        }
    }
}
