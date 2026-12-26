using Beutl.Media;

namespace Beutl.FFmpegIpc.Protocol;

/// <summary>
/// A color space as the IPC messages carry it: the seven parameters of its transfer function, G and A to F, and the nine
/// entries of its matrix to XYZ D50, row by row.
/// </summary>
public static class IpcColorSpace
{
    public static (float[] TransferFn, float[] ToXyzD50) ToArrays(BitmapColorSpace colorSpace)
    {
        (BitmapColorSpaceTransferFn fn, float[] toXyzD50) = colorSpace.ToTransferAndMatrix();
        return ([fn.G, fn.A, fn.B, fn.C, fn.D, fn.E, fn.F], toXyzD50);
    }

    /// <exception cref="InvalidOperationException">An array has the wrong length.</exception>
    public static BitmapColorSpace FromArrays(float[] transferFn, float[] toXyzD50)
    {
        if (transferFn.Length != 7 || toXyzD50.Length != 9)
        {
            throw new InvalidOperationException(
                $"A color space takes 7 transfer function parameters and 9 matrix entries, not {transferFn.Length} and {toXyzD50.Length}."
            );
        }

        var fn = new BitmapColorSpaceTransferFn
        {
            G = transferFn[0],
            A = transferFn[1],
            B = transferFn[2],
            C = transferFn[3],
            D = transferFn[4],
            E = transferFn[5],
            F = transferFn[6],
        };
        // The other process wrote them from a color space Skia made, so Skia can make it again.
        return BitmapColorSpace.FromTransferAndMatrix(fn, BitmapColorSpaceXyz.Create(toXyzD50))!;
    }
}
