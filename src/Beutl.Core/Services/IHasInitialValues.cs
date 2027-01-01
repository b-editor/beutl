namespace Beutl.Services;

// An object whose defaults show nothing, such as a blur of no width, and what it starts with when it is added to a scene. The
// defaults stay as they are, as a file, a script or an agent that leaves a value out means them.
internal interface IHasInitialValues
{
    void SetInitialValues();
}
