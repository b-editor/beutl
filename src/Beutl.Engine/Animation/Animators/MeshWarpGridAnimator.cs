using Beutl.Graphics;
using Beutl.Graphics.Effects;

namespace Beutl.Animation.Animators;

public sealed class MeshWarpGridAnimator : Animator<MeshWarpGrid>
{
    public override MeshWarpGrid DefaultValue() => MeshWarpGrid.Default;

    public override MeshWarpGrid Interpolate(float progress, MeshWarpGrid? oldValue, MeshWarpGrid? newValue)
    {
        if (oldValue is null) return newValue ?? DefaultValue();
        if (newValue is null) return oldValue;
        if (progress == 0 || !float.IsFinite(progress)) return oldValue;
        if (progress == 1) return newValue;

        int rows = CommonCells(oldValue.Rows, newValue.Rows);
        int columns = CommonCells(oldValue.Columns, newValue.Columns);
        return InterpolateResampled(progress, oldValue, newValue, rows, columns, MeshWarpInterpolation.Linear);
    }

    internal static MeshWarpGrid Interpolate(
        float progress,
        MeshWarpGrid? oldValue,
        MeshWarpGrid? newValue,
        int targetRows,
        int targetColumns,
        MeshWarpInterpolation interpolation)
    {
        if (oldValue is null)
            return newValue?.Resample(targetRows, targetColumns, interpolation) ?? MeshWarpGrid.CreateIdentity(targetRows, targetColumns);
        if (newValue is null)
            return oldValue.Resample(targetRows, targetColumns, interpolation);
        if (progress == 0 || !float.IsFinite(progress))
            return oldValue.Resample(targetRows, targetColumns, interpolation);
        if (progress == 1)
            return newValue.Resample(targetRows, targetColumns, interpolation);

        return InterpolateResampled(progress, oldValue, newValue, targetRows, targetColumns, interpolation);
    }

    // How far each point moves from one mesh to the other, its X then its Y, on the grid that interpolating them uses.
    internal static double[] FindRise(MeshWarpGrid from, MeshWarpGrid to)
    {
        int rows = CommonCells(from.Rows, to.Rows);
        int columns = CommonCells(from.Columns, to.Columns);
        MeshWarpGrid start = from.Resample(rows, columns);
        MeshWarpGrid end = to.Resample(rows, columns);
        var rise = new double[start.Points.Length * 2];
        for (int i = 0; i < start.Points.Length; i++)
        {
            rise[i * 2] = (double)end.Points[i].X - start.Points[i].X;
            rise[(i * 2) + 1] = (double)end.Points[i].Y - start.Points[i].Y;
        }

        return rise;
    }

    private static MeshWarpGrid InterpolateResampled(
        float progress,
        MeshWarpGrid oldValue,
        MeshWarpGrid newValue,
        int rows,
        int columns,
        MeshWarpInterpolation interpolation)
    {
        MeshWarpGrid from = oldValue.Resample(rows, columns, interpolation);
        MeshWarpGrid to = newValue.Resample(rows, columns, interpolation);
        if (from.Equals(to)) return from;

        return new MeshWarpGrid(from.Rows, from.Columns,
            from.Points.Select((point, index) => MeshWarpGrid.Lerp(point, to.Points[index], progress)));
    }

    private static int CommonCells(int a, int b)
    {
        if (a == b) return a;
        int lcm = a / Gcd(a, b) * b;
        return lcm <= MeshWarpGrid.MaxCells ? lcm : Math.Max(a, b);
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
            (a, b) = (b, a % b);
        return a;
    }
}
