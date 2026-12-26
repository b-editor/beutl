using System.ComponentModel;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Graphics;
using Beutl.Media.Html;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.HtmlClipProperties.ViewModels;

public sealed class HtmlVariableItemViewModel
    : IServiceProvider,
        IHtmlVariableCommands,
        INotifyPropertyChanged,
        IDisposable
{
    private readonly HtmlClipPropertiesViewModel _parent;
    private readonly Action<HtmlVariableItemViewModel> _onNameChanged;
    private HtmlVariableDeclaration? _declaration;
    private bool _disposed;

    internal HtmlVariableItemViewModel(
        HtmlClipPropertiesViewModel parent,
        HtmlVariable variable,
        HtmlVariableDeclaration? declaration,
        Action<HtmlVariableItemViewModel> onNameChanged
    )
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

    public string DisplayHeader =>
        _declaration is { Label: { Length: > 0 } label } ? label
        : string.IsNullOrWhiteSpace(Variable.Name.Value) ? GraphicsStrings.HtmlClip_UnnamedVariable
        : Variable.Name.Value;

    public bool CanRename => !_disposed && _parent.CanRenameVariable(Variable);

    public bool CanDelete => !_disposed && _parent.CanDeleteVariable(Variable);

    public PropertyEditorViewModel? Editor { get; private set; }

    public void Rename(string? name)
    {
        if (_disposed)
            return;
        _parent.RenameVariable(Variable, name);
    }

    public void Delete()
    {
        if (_disposed)
            return;
        _parent.DeleteVariable(Variable);
    }

    internal void UpdateDeclaration(HtmlVariableDeclaration? declaration)
    {
        if (_disposed || ReferenceEquals(_declaration, declaration))
            return;

        // Each read of the file makes new declarations, and the default is read again when a row resets, so the editor, and the
        // focus it may have, stays while what it shows is the same.
        bool shownAlike =
            _declaration is { } previous
            && declaration is not null
            && previous.Id == declaration.Id
            && previous.Type == declaration.Type
            && previous.Label == declaration.Label;
        _declaration = declaration;
        if (!shownAlike)
        {
            RebuildEditor();
        }
    }

    internal void AcceptVisitor()
    {
        if (_disposed)
            return;
        Editor?.Accept(new ChildVisitor(this));
    }

    internal void RefreshForScope()
    {
        if (_disposed)
            return;

        bool shouldShow = PropertyEditorScope.Shows(
            PropertyAdapterFactory.CreateAdapter(Variable.GetValueProperty(), Variable)
        );
        if ((Editor is not null) != shouldShow)
        {
            RebuildEditor();
        }
    }

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(IHtmlVariableCommands))
            return this;

        return _parent.GetService(serviceType);
    }

    private void OnVariableNameChanged(object? sender, PropertyValueChangedEventArgs<string> e)
    {
        if (_disposed)
            return;

        _declaration = _parent.FindMatchingDeclaration(Variable);
        RebuildEditor();
        if (!_disposed)
        {
            _onNameChanged(this);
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
        editor.DefaultValueOverride = ResolveDeclaredDefault;

        editor.Accept(new ChildVisitor(this));
        return editor;
    }

    // Looks up the declared default from the supplied property's owning HtmlClip so multi-element resets
    // apply each selected clip's own declared default rather than the shown clip's value.
    private object? ResolveDeclaredDefault(IProperty property)
    {
        if (
            property.GetOwnerObject() is not HtmlVariable variable
            || variable.FindHierarchicalParent<HtmlClip>() is not { } clip
        )
        {
            return null;
        }

        HtmlVariableDeclaration? decl = _parent.FindDeclarationForClip(clip, variable);
        return decl is not null && HtmlClip.TryGetDefaultValue(decl, out object? defaultValue) ? defaultValue : null;
    }

    private string? BuildDescription()
    {
        if (_declaration is { } decl)
        {
            return
                !string.IsNullOrWhiteSpace(decl.Label) && !string.Equals(decl.Label, decl.Id, StringComparison.Ordinal)
                ? $"{decl.Id} ({decl.Type})"
                : decl.Type;
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Variable.Name.ValueChanged -= OnVariableNameChanged;
        Editor?.Dispose();
        Editor = null;
    }
}
