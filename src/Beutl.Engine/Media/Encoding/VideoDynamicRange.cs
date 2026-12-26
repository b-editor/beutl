namespace Beutl.Media.Encoding;

/// <summary>What a video is made for: ordinary screens, or HDR ones by one of the two curves.</summary>
public enum VideoDynamicRange
{
    /// <summary>For ordinary screens.</summary>
    Sdr,

    /// <summary>BT.2020 with the PQ curve.</summary>
    Hdr10,

    /// <summary>BT.2020 with the HLG curve.</summary>
    Hlg,
}
