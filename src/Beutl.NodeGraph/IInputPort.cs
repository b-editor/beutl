namespace Beutl.NodeGraph;

public interface IInputPort : INodePort
{
    IProperty<Reference<Connection>> Connection { get; }

    /// <summary>
    /// Whether a value from an output of <paramref name="outputType"/> can reach this input.
    /// It is <see langword="true"/> when a conversion may succeed for some values only, such as parsing a string,
    /// and when the output's values are known only at run time, as with an <see cref="object"/> output.
    /// The editor refuses a connection for which it is <see langword="false"/>.
    /// </summary>
    bool CanReceive(Type outputType);

    internal IObservable<Reference<Connection>> GetConnectionObservable()
    {
        throw new InvalidOperationException();
    }
}
