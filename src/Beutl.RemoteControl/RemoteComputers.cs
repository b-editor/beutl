using System.ComponentModel;

namespace Beutl.RemoteControl;

// The computers of one account use each other over the same channel as a phone uses a desktop, once they are linked:
// one computer asks, and the user of the other one allows it there. The computer that asks is the client.
public static class RemoteComputerMethods
{
    // What linked computers do with each other. A host offers it only to a computer that it is linked with, so a client
    // sees from it that the link still exists there.
    public const string Capability = "computers";
    // Asking for the link: the only thing a host offers to a computer that it is not linked with.
    public const string LinkCapability = "computers.link";

    // Request: RemoteComputerLinkParams; no result. The host answers once its user has, or at once when the two are
    // linked already. LinkDenied when the user did not allow it.
    public const string Link = "computers/link";
    // Request without parameters or a result: the link has ended on the client, and ends on the host as well.
    public const string Unlink = "computers/unlink";
}

[Description("The parameters of computers/link: what the host shows its user about the computer that asks.")]
public sealed record RemoteComputerLinkParams(
    [property: Description("The computer's name.")] string Name,
    [property: Description("Its operating system, such as \"Windows 10.0.26100.0\".")] string Platform);
