namespace Beutl.Extensibility;

// What an extension that declares context commands has in common, so that hosts need not ask which kind it is.
internal interface IContextCommandSource
{
    IEnumerable<ContextCommandDefinition> ContextCommands { get; }
}
