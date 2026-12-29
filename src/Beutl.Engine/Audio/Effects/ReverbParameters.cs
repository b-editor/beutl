namespace Beutl.Audio.Effects;

internal static class ReverbParameters
{
    public const float DecayMin = 0.1f;
    public const float DecayDefault = 2f;
    public const float DecayMax = 10f;

    public const int SizeMin = 10;
    public const float SizeDefault = 100f;
    public const int SizeMax = 200;

    public const int DampingMin = 0;
    public const float DampingDefault = 30f;
    public const int DampingMax = 100;

    public const int PreDelayMin = 0;
    public const float PreDelayDefault = 20f;
    public const int PreDelayMax = 200;

    public const int MixMin = 0;
    public const float MixDefault = 25f;
    public const int MixMax = 100;
}
