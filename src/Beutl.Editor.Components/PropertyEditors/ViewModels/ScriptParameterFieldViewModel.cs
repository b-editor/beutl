using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Scripting;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The field of one parameter of a script, whose services it gives.
internal sealed class ScriptParameterFieldViewModel : IServiceProvider, INamedValueCommands, IDisposable
{
    private readonly ScriptParametersEditorViewModel _owner;
    private readonly IDisposable _shows;
    private bool _isShown = true;

    public ScriptParameterFieldViewModel(ScriptParametersEditorViewModel owner, ScriptParameter parameter)
    {
        _owner = owner;
        Parameter = parameter;
        parameter.Name.ValueChanged += OnNameChanged;
        // Of several elements, only the parameters that all of their scripts have are shown.
        _shows = PropertyEditorScope.ObserveShows(parameter).Subscribe(shows =>
        {
            _isShown = shows;
            if (shows != Editor is not null) ReplaceEditor();
        });
    }

    // Raised with the editor that Editor takes the place of, which is to be disposed once no field shows it.
    public event EventHandler<PropertyEditorViewModel?>? EditorReplaced;

    public ScriptParameter Parameter { get; }

    public PropertyEditorViewModel? Editor { get; private set; }

    EngineObject INamedValueCommands.Target => Parameter;

    public string Name => Parameter.Name.Value;

    public bool CanRename => _owner.CanRename;

    public bool CanDelete => _owner.CanDelete(Parameter);

    public void Rename(string? name) => _owner.Rename(Parameter, name);

    public void Delete() => _owner.Delete(Parameter);

    public bool CanMove(int offset) => _owner.CanMove(Parameter, offset);

    public void Move(int offset) => _owner.Move(Parameter, offset);

    // Lets the field take its services again, once those of the panel come from elsewhere.
    public void TakeServices() => Editor?.Accept(new ChildVisitor(this));

    public object? GetService(Type serviceType)
        => serviceType == typeof(INamedValueCommands) ? this : _owner.GetService(serviceType);

    public void Dispose()
    {
        Parameter.Name.ValueChanged -= OnNameChanged;
        _shows.Dispose();
        Editor?.Dispose();
        Editor = null;
    }

    private PropertyEditorViewModel? CreateEditor()
    {
        if (!_isShown
            || CoreObjectPropertyEditorBuilder.CreateRow(
                Parameter.GetDisplayProperties().Where(property => !ReferenceEquals(property, Parameter.Name)), Parameter,
                _owner.GetService<ExtensionProvider>(), PropertiesEditorViewModel.SurfaceOf(_owner)) is not { } editor)
        {
            return null;
        }

        editor.RowName = string.IsNullOrWhiteSpace(Name) ? GraphicsStrings.HtmlClip_UnnamedVariable : Name;
        editor.Description.Value = DescribeReader();
        editor.Accept(new ChildVisitor(this));
        return editor;
    }

    // How the script reads it, which the name of the field does not tell.
    private string? DescribeReader()
    {
        if (_owner.Language != ScriptLanguage.CSharp) return DescribeUniform();

        string? reader = Parameter switch
        {
            NumberScriptParameter => nameof(CSharpScriptGlobals.GetNumber),
            ColorScriptParameter => nameof(CSharpScriptGlobals.GetColor),
            PointScriptParameter => nameof(CSharpScriptGlobals.GetPoint),
            BooleanScriptParameter => nameof(CSharpScriptGlobals.GetFlag),
            TextScriptParameter => nameof(CSharpScriptGlobals.GetText),
            ImageScriptParameter => nameof(CSharpScriptGlobals.GetImage),
            _ => null,
        };
        return reader is null ? null : $"{reader}(\"{Name}\")";
    }

    // The declaration that takes it.
    private string? DescribeUniform()
    {
        bool isSksl = _owner.Language == ScriptLanguage.Sksl;
        string? type = Parameter switch
        {
            NumberScriptParameter => "float",
            ColorScriptParameter => isSksl ? "half4" : "vec4",
            PointScriptParameter => isSksl ? "float2" : "vec2",
            // SkSL has no uniform of that type.
            BooleanScriptParameter => isSksl ? "float" : "bool",
            _ => null,
        };
        return type is null ? null : $"{(isSksl ? "uniform " : "")}{type} {Name};";
    }

    private void OnNameChanged(object? sender, PropertyValueChangedEventArgs<string> e) => ReplaceEditor();

    private void ReplaceEditor()
    {
        PropertyEditorViewModel? previous = Editor;
        Editor = CreateEditor();
        EditorReplaced?.Invoke(this, previous);
    }
}
