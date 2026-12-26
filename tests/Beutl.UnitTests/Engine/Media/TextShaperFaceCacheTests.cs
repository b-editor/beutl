using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Beutl.Media.TextFormatting;
using HarfBuzzSharp;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Media;

// The shapers of a typeface share one HarfBuzz face, which goes when the typeface does.
[TestFixture]
public unsafe class TextShaperFaceCacheTests
{
    // HarfBuzz tells user data apart by the address of its key.
    private static readonly nint s_destroyKey = (nint)NativeMemory.Alloc(1);
    private static int s_destroyedFaces;

    [OneTimeSetUp]
    public void RegisterFonts()
    {
        _ = TypefaceProvider.Typeface();
    }

    [Test]
    public void ShapersOfATypefaceShareOneFace()
    {
        SKTypeface typeface = TestFonts.Manager.ResolveSkia(TypefaceProvider.Typeface());
        using var first = new TextShaper(typeface);
        using var second = new TextShaper(typeface);

        Assert.That(second.Face, Is.SameAs(first.Face));
    }

    [Test]
    public void ShapersOnSeveralThreadsShapeAlikeWithTheSharedFace()
    {
        SKTypeface typeface = TestFonts.Manager.ResolveSkia(TypefaceProvider.Typeface());
        const string text = "吾輩は猫である。The quick brown fox, ffi.";
        TextShaper.Result expected = Shape(typeface, text);
        int mismatches = 0;

        Parallel.For(0, 8, _ =>
        {
            for (int i = 0; i < 50; i++)
            {
                TextShaper.Result result = Shape(typeface, text);
                if (
                    !result.Codepoints.AsSpan().SequenceEqual(expected.Codepoints)
                    || !result.Clusters.AsSpan().SequenceEqual(expected.Clusters)
                    || !result.Points.AsSpan().SequenceEqual(expected.Points)
                    || result.Advance != expected.Advance
                )
                {
                    Interlocked.Increment(ref mismatches);
                }
            }
        });

        Assert.That(mismatches, Is.Zero);
    }

    [Test]
    public void TheFaceIsDestroyedOnceItsTypefaceIsGone()
    {
        int before = DestroyedFaces;
        WeakReference typeface = ShapeWithATypefaceNothingKeeps();

        for (int i = 0; i < 10 && (typeface.IsAlive || DestroyedFaces == before); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Multiple(() =>
        {
            Assert.That(typeface.IsAlive, Is.False, "The shared face must not keep its typeface alive.");
            Assert.That(
                DestroyedFaces - before,
                Is.EqualTo(1),
                "The face, and the font data it holds, must be destroyed once its typeface has gone."
            );
        });
    }

    private static TextShaper.Result Shape(SKTypeface typeface, string text)
    {
        using var shaper = new TextShaper(typeface);
        using var font = new SKFont(typeface, 48);
        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(text);
        buffer.GuessSegmentProperties();
        return shaper.ShapeWithAdvance(buffer, font);
    }

    // A typeface of its own, so nothing but this method holds it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ShapeWithATypefaceNothingKeeps()
    {
        using Stream stream = typeof(TextShaperFaceCacheTests).Assembly.GetManifestResourceStream(
            "Beutl.UnitTests.Assets.Font.Roboto-Regular.ttf"
        )!;
        SKTypeface typeface = SKTypeface.FromStream(stream);
        TextShaper.Result result = Shape(typeface, "Shaped once");
        Assert.That(result.Codepoints, Is.Not.Empty);

        using (var shaper = new TextShaper(typeface))
            WatchDestruction(shaper.Face);

        return new WeakReference(typeface);
    }

    // How many watched faces HarfBuzz has destroyed so far.
    internal static int DestroyedFaces => Volatile.Read(ref s_destroyedFaces);

    internal static void WatchDestruction(Face face)
    {
        delegate* unmanaged[Cdecl]<nint, void> onDestroy = &OnFaceDestroyed;
        Assert.That(hb_face_set_user_data(face.Handle, s_destroyKey, 0, (nint)onDestroy, 1), Is.Not.Zero);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFaceDestroyed(nint data)
    {
        Interlocked.Increment(ref s_destroyedFaces);
    }

    [DllImport("libHarfBuzzSharp", CallingConvention = CallingConvention.Cdecl)]
    private static extern int hb_face_set_user_data(nint face, nint key, nint data, nint destroy, int replace);
}
