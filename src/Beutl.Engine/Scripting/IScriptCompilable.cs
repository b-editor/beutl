using Beutl.Graphics.Effects;

namespace Beutl.Scripting;

/// <summary>Validates a candidate shader or code script without rendering or modifying the object.</summary>
public interface IScriptCompilable
{
    /// <summary>Checks the script against the object's compiler. An empty script compiles successfully.</summary>
    ScriptCompilationResult ValidateScript(string script);
}
