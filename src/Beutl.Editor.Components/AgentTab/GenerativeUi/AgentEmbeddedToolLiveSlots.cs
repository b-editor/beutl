namespace Beutl.Editor.Components.AgentTab.GenerativeUi;

// A monitor card that the live slots decide for. Order is when it was made or last resumed; later ones win a slot.
internal interface IAgentLiveMonitor
{
    long Order { get; }

    void SetLive(bool live);
}

// The monitor cards of one Agent tab that may compute at once: of those in sight, only the latest Capacity stay live, and
// older ones pause until they are resumed or a later one leaves.
internal sealed class AgentEmbeddedToolLiveSlots(int capacity = AgentEmbeddedToolLiveSlots.DefaultCapacity)
{
    public const int DefaultCapacity = 2;

    private static long s_nextOrder;
    private readonly List<IAgentLiveMonitor> _eligible = [];

    public int Capacity { get; } = capacity;

    public static long NextOrder() => ++s_nextOrder;

    // A monitor is eligible while it is attached, shown and in sight.
    public void SetEligible(IAgentLiveMonitor monitor, bool eligible)
    {
        bool listed = _eligible.Contains(monitor);
        if (eligible && !listed)
        {
            _eligible.Add(monitor);
        }
        else if (!eligible && listed)
        {
            _eligible.Remove(monitor);
            monitor.SetLive(false);
        }
        else
        {
            return;
        }

        Update();
    }

    // After the monitor's order changed, such as when it was resumed.
    public void Update()
    {
        IAgentLiveMonitor[] ordered = [.. _eligible.OrderByDescending(monitor => monitor.Order)];
        // Pause first, so that the monitors live at any moment never exceed the cap.
        for (int i = Capacity; i < ordered.Length; i++)
            ordered[i].SetLive(false);
        for (int i = 0; i < Math.Min(Capacity, ordered.Length); i++)
            ordered[i].SetLive(true);
    }
}
