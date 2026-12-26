using System.Diagnostics.CodeAnalysis;

namespace Beutl.Media.Html;

/// <summary>
/// Which parts of a composition's page one render draws: the page itself, which is what is left of it without its clips, and some of
/// its top-level timed clips. Whatever is not named is hidden.
/// </summary>
/// <remarks>
/// <para>
/// A composition is drawn clip by clip when a Beutl element has to go between its clips, and in one render for the clips that are next to
/// each other, so that the browser composes them as the page says: a <c>mix-blend-mode</c> or a <c>backdrop-filter</c> between them
/// sees what is behind it. The clips are the elements of the page that have an <c>id</c> and <c>data-start</c> and that no other timed
/// element holds.
/// </para>
/// <para>A set is a value: two sets that name the same parts are equal, whatever order they were made in.</para>
/// </remarks>
public sealed class HtmlClipSet : IEquatable<HtmlClipSet>
{
    private static readonly string[] s_none = [];

    private readonly string[] _clipIds;
    private readonly int _hash;

    private HtmlClipSet(bool includesPage, string[] clipIds)
    {
        IncludesPage = includesPage;
        _clipIds = clipIds;
        var hash = new HashCode();
        hash.Add(includesPage);
        foreach (string id in clipIds)
        {
            hash.Add(id, StringComparer.Ordinal);
        }

        _hash = hash.ToHashCode();
    }

    /// <summary>The page without any of its clips, which is its background.</summary>
    public static HtmlClipSet PageOnly { get; } = new(true, s_none);

    /// <summary>Makes the set of the page, if <paramref name="includesPage"/>, and the clips of <paramref name="clipIds"/>.</summary>
    /// <param name="includesPage">Whether the page without its clips is drawn.</param>
    /// <param name="clipIds">The <c>id</c>s of the clips that are drawn; an empty one is passed over, and so is one that is given twice.</param>
    public static HtmlClipSet Create(bool includesPage, IEnumerable<string> clipIds)
    {
        ArgumentNullException.ThrowIfNull(clipIds);
        string[] ids =
        [
            .. clipIds
                .Where(static id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];
        return ids.Length == 0 && includesPage
            ? PageOnly
            : new HtmlClipSet(includesPage, ids.Length == 0 ? s_none : ids);
    }

    /// <summary>Makes the set of one clip.</summary>
    public static HtmlClipSet ForClip(string clipId)
    {
        ArgumentException.ThrowIfNullOrEmpty(clipId);
        return new HtmlClipSet(false, [clipId]);
    }

    /// <summary>
    /// Makes the set that a clip id of an element of a composition stands for: an empty id is the page without its clips, any other is
    /// that clip, and none is the whole page, which no set names.
    /// </summary>
    public static HtmlClipSet? FromClipId(string? clipId) =>
        clipId is null ? null
        : clipId.Length == 0 ? PageOnly
        : ForClip(clipId);

    /// <summary>Whether the page without its clips is drawn.</summary>
    public bool IncludesPage { get; }

    /// <summary>The <c>id</c>s of the clips that are drawn, in ordinal order and each once.</summary>
    public IReadOnlyList<string> ClipIds => _clipIds;

    /// <summary>Whether the set names one part: the page alone, or one clip.</summary>
    /// <param name="clipId">The id of the clip, or empty for the page alone.</param>
    public bool TryGetSingle([NotNullWhen(true)] out string? clipId)
    {
        if (IncludesPage && _clipIds.Length == 0)
        {
            clipId = string.Empty;
            return true;
        }

        if (!IncludesPage && _clipIds.Length == 1)
        {
            clipId = _clipIds[0];
            return true;
        }

        clipId = null;
        return false;
    }

    /// <summary>Whether the set names the clip <paramref name="clipId"/>.</summary>
    public bool Contains(string clipId) => Array.BinarySearch(_clipIds, clipId, StringComparer.Ordinal) >= 0;

    public bool Equals(HtmlClipSet? other) =>
        other is not null
        && (
            ReferenceEquals(this, other)
            || (
                IncludesPage == other.IncludesPage
                && _hash == other._hash
                && _clipIds.AsSpan().SequenceEqual(other._clipIds)
            )
        );

    public override bool Equals(object? obj) => obj is HtmlClipSet other && Equals(other);

    public override int GetHashCode() => _hash;

    public static bool operator ==(HtmlClipSet? left, HtmlClipSet? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(HtmlClipSet? left, HtmlClipSet? right) => !(left == right);

    public override string ToString() =>
        IncludesPage
            ? _clipIds.Length == 0
                ? "page"
                : "page+" + string.Join('+', _clipIds)
            : string.Join('+', _clipIds);
}
