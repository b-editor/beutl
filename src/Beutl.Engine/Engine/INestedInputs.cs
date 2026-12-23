namespace Beutl.Engine;

// What a container holds and draws or plays as part of itself, so code outside the engine walks every container
// without naming their types.
internal interface INestedInputs
{
    IEnumerable<EngineObject> NestedInputs { get; }
}
