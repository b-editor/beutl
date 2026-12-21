using System.ComponentModel;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics;
using Beutl.Media.Html;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.HtmlClipProperties.ViewModels;

public sealed class HtmlVariableItemViewModel : IServiceProvider, IHtmlVariableCommands, INotifyPropertyChanged, IDisposable
{
    private readonly HtmlClipPropertiesViewModel _parent;
    private readonly Action<HtmlVariableItemViewModel> _onNameChanged;
    private HtmlVariableDeclaration? _declaration;
    private bool _disposed;

    internal HtmlVariableItemViewModel(
        HtmlClipPropertiesViewModel parent,
        HtmlVariable variable,
        HtmlVariableDeclaration? declaration,
        Action<HtmlVariableItemViewModel> onNameChanged)
    {
        _parent = parent;
        Variable = variable;
        _declaration = declaration;
        _onNameChanged = onNameChanged;

        Variable.Name.ValueChanged += OnVariableNameChanged;
        Editor = CreateEditor();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public HtmlVariable Variable { get; }

    public HtmlVariableDeclaration? Declaration => _declaration;

    public bool IsDeclared => _declaration is not null;

    public string Name => Variable.Name.Value;

    public string DisplayHeader => _declaration is { Label: { Length: > 0 } label }
        ? label
        : string.IsNullOrWhiteSpace(Variable.Name.Value)
            ? GraphicsStrings.HtmlClip_UnnamedVariable
            : Variable.Name.Value;

    public bool CanRename => !_disposed && !IsDeclared && _parent.CanEdit.Value;

    public bool CanDelete => !_disposed && !IsDeclared && _parent.CanEdit.Value;

    public PropertyEditorViewModel? Editor { get; private set; }

    public void Rename(string? name)
    {
        if (_disposed || IsDeclared) return;
        _parent.RenameVariable(Variable, name);
    }

    public void Delete()
    {
        if (_disposed || IsDeclared) return;
        _parent.DeleteVariable(Variable);
    }

    internal void UpdateDeclaration(HtmlVariableDeclaration? declaration)
    {
        if (_disposed || Equals(_declaration, declaration)) return;

        _declaration = declaration;
        RebuildEditor();
    }

    internal void AcceptVisitor()
    {
        if (_disposed) return;
        Editor?.Accept(new ChildVisitor(this));
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IHtmlVariableCommands))
            return this;

        return _parent.GetService(serviceType);
    }

    private void OnVariableNameChanged(object? sender, PropertyValueChangedEventArgs<string> e)
    {
        if (_disposed) return;

        _onNameChanged(this);
        if (!_disposed)
        {
            RebuildEditor();
        }
    }

    private void RebuildEditor()
    {
        PropertyEditorViewModel? previous = Editor;
        Editor = CreateEditor();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        previous?.Dispose();
    }

    private PropertyEditorViewModel? CreateEditor()
    {
        IProperty valueProperty = Variable.GetValueProperty();
        ExtensionProvider? extensions = _parent.GetService<ExtensionProvider>();
        if (CoreObjectPropertyEditorBuilder.CreateRow([valueProperty], Variable, extensions) is not { } editor)
        {
            return null;
        }

        editor.RowName = DisplayHeader;
        editor.Description.Value = BuildDescription();

        if (_declaration is { } decl && HtmlClip.TryGetDefaultValue(decl, out object? defaultValue))
        {
            editor.DefaultValueOverride = _ => defaultValue;
        }

        editor.Accept(new ChildVisitor(this));
        return editor;
    }

    private string? BuildDescription()
    {
        if (_declaration is { } decl)
        {
            return !string.IsNullOrWhiteSpace(decl.Label)
                && !string.Equals(decl.Label, decl.Id, StringComparison.Ordinal)
                ? $"{decl.Id} ({decl.Type})"
                : decl.Type;
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Variable.Name.ValueChanged -= OnVariableNameChanged;
        Editor?.Dispose();
        Editor = null;
    }
}
