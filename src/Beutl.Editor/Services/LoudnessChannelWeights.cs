using Beutl.Audio;

namespace Beutl.Editor.Services;

// Channel weights G_i per ITU-R BS.1770-5: Annex 1 Table 3 for 5.1 and
// Annex 3 Tables 4/5 for 7.1 (M±090 and M±110 surrounds get 1.41,
// M±135 rears 1.0); LFE is excluded.
internal static class LoudnessChannelWeights
{
    private const double SurroundWeight = 1.41;

    public static double GetWeight(AudioChannelLayout layout, int channel) =>
        layout.GetSpeaker(channel) switch
        {
            AudioSpeakers.LowFrequency => 0,
            AudioSpeakers.SideLeft or AudioSpeakers.SideRight => SurroundWeight,
            // 5.1 puts its surrounds on the back bits (±110°); with side channels present
            // the back pair is the 7.1 rear (±135°), which BS.1770 weights 1.0.
            AudioSpeakers.BackLeft => (layout.Speakers & AudioSpeakers.SideLeft) != 0 ? 1.0 : SurroundWeight,
            AudioSpeakers.BackRight => (layout.Speakers & AudioSpeakers.SideRight) != 0 ? 1.0 : SurroundWeight,
            _ => 1.0,
        };
}
