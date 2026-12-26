using System.Collections.ObjectModel;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Controls.Navigation;
using Beutl.ViewModels.ExtensionsPages;
using DynamicData;
using DynamicData.Binding;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

public sealed class EditorExtensionPriorityPageViewModel : BasePageViewModel
{
    private readonly ExtensionConfig _extensionConfig;
    private readonly ReadOnlyObservableCollection<EditorExtension> _loadedExtensions;
    private readonly CompositeDisposable _disposables = [];
    private IDisposable? _configuredExtensionsSync;

    public sealed record EditorExtensionWrapper(string DisplayName, string Name, string TypeName);

    public EditorExtensionPriorityPageViewModel(ExtensionProvider extensionProvider, ExtensionConfig configuration)
    {
        _extensionConfig = configuration;
        ICoreReadOnlyList<Extension> allExtension = extensionProvider.AllExtensions;

        var comparer = SortExpressionComparer<Extension>.Ascending(i => i.Name);
        allExtension
            .ToObservableChangeSet<ICoreReadOnlyList<Extension>, Extension>()
            .Filter(i => i is EditorExtension)
            .Cast(item => (EditorExtension)item)
            .Sort(comparer)
            .Bind(out _loadedExtensions)
            .Subscribe()
            .DisposeWith(_disposables);

        FileExtensions.AddRange(_extensionConfig.EditorExtensions.Keys);
        SelectedFileExtension
            .Subscribe(fext => OnSelectedFileExtensionChanged(fext, extensionProvider))
            .DisposeWith(_disposables);

        HighPriority
            .Subscribe(item =>
            {
                int idx = EditorExtensions1.IndexOf(item);
                if (idx >= 1 && idx < EditorExtensions1.Count)
                {
                    EditorExtensions1.Move(idx, idx - 1);
                }
            })
            .DisposeWith(_disposables);
        LowPriority
            .Subscribe(item =>
            {
                int idx = EditorExtensions1.IndexOf(item);
                if (idx >= 0 && idx < EditorExtensions1.Count - 1)
                {
                    EditorExtensions1.Move(idx, idx + 1);
                }
            })
            .DisposeWith(_disposables);
        RemoveExt.Subscribe(item => EditorExtensions1.Remove(item)).DisposeWith(_disposables);
        AddExt
            .Subscribe(item =>
            {
                if (!EditorExtensions1.Contains(item))
                {
                    EditorExtensions1.Add(item);
                }
            })
            .DisposeWith(_disposables);

        SelectedFileExtension.Value = _extensionConfig.EditorExtensions.Keys.FirstOrDefault();

        FileExtensionInput = new ReactiveProperty<string>();
        FileExtensionInput.SetValidateNotifyError(str => ValidateFileExtension(str));

        CanAddFileExtension = FileExtensionInput
            .ObserveHasErrors.Select(v => !v)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        AddFileExtension = new ReactiveCommand()
            .WithSubscribe(() =>
            {
                string str = FileExtensionInput.Value;
                str = NormalizeFileExtension(str);
                _extensionConfig.EditorExtensions.Add(str, new CoreList<ExtensionConfig.TypeLazy>());
                FileExtensionInput.Value = string.Empty;

                FileExtensions.Add(str);
                SelectedFileExtension.Value = str;
            })
            .DisposeWith(_disposables);

        RemoveFileExtension = new ReactiveCommand(SelectedFileExtension.Select(i => i != null))
            .WithSubscribe(() =>
            {
                if (SelectedFileExtension.Value != null)
                {
                    _extensionConfig.EditorExtensions.Remove(SelectedFileExtension.Value);
                    FileExtensions.Remove(SelectedFileExtension.Value);
                    SelectedFileExtension.Value = null;
                }
            })
            .DisposeWith(_disposables);

        NavigateParent
            .Subscribe(async () =>
            {
                INavigationProvider nav = await GetNavigation();
                await nav.NavigateAsync<ExtensionsSettingsPageViewModel>();
            })
            .DisposeWith(_disposables);
    }

    private void OnSelectedFileExtensionChanged(string? fext, ExtensionProvider extensionProvider)
    {
        _configuredExtensionsSync?.Dispose();
        _configuredExtensionsSync = null;
        EditorExtensions1.Clear();
        EditorExtensions2.Clear();
        if (fext != null)
        {
            if (_extensionConfig.EditorExtensions.TryGetValue(fext, out ICoreList<ExtensionConfig.TypeLazy>? list))
            {
                EditorExtensions1.AddRange(list.Select(type => CreateConfiguredWrapper(type, extensionProvider)));
            }

            EditorExtensions2.AddRange(
                _loadedExtensions
                    .Where(item => item.MatchFileExtension(fext))
                    .Select(item => new EditorExtensionWrapper(
                        item.DisplayName,
                        item.Name,
                        TypeFormat.ToString(item.GetType())
                    ))
            );

            _configuredExtensionsSync = EditorExtensions1.ForEachItem(
                (idx, item) =>
                {
                    if (_configuredExtensionsSync != null)
                        _extensionConfig
                            .EditorExtensions[fext]
                            .Insert(idx, new ExtensionConfig.TypeLazy(item.TypeName));
                },
                (idx, _) => _extensionConfig.EditorExtensions[fext].RemoveAt(idx),
                () => _extensionConfig.EditorExtensions[fext].Clear()
            );
        }
    }

    private static EditorExtensionWrapper CreateConfiguredWrapper(
        ExtensionConfig.TypeLazy type,
        ExtensionProvider extensionProvider
    )
    {
        string? displayName = null;
        string? name = null;
        string typeName = type.FormattedTypeName;

        if (type.Type != null)
        {
            Extension? ext = extensionProvider.AllExtensions.FirstOrDefault(item => item.GetType() == type.Type);
            displayName = ext?.DisplayName;
            name = ext?.Name;
        }

        return new EditorExtensionWrapper(displayName ?? Strings.Unknown, name ?? Strings.Unknown, typeName);
    }

    private string? ValidateFileExtension(string str)
    {
        if (string.IsNullOrWhiteSpace(str))
        {
            return SettingsStrings.Please_enter_a_file_extension;
        }
        else if (ContainsInvalidFileNameChar(str))
        {
            return SettingsStrings.The_following_characters_are_not_allowed;
        }
        else
        {
            string str1 = NormalizeFileExtension(str);
            if (_extensionConfig.EditorExtensions.ContainsKey(str1))
            {
                return SettingsStrings.This_file_extension_already_exists;
            }
        }

        return null;
    }

    private static bool ContainsInvalidFileNameChar(string str)
    {
        return str.Contains('"')
            || str.Contains('>')
            || str.Contains('<')
            || str.Contains('|')
            || str.Contains(':')
            || str.Contains('?')
            || str.Contains('*')
            || str.Contains('\\')
            || str.Contains('/');
    }

    private static string NormalizeFileExtension(string str)
    {
        return str.StartsWith('.') ? str : $".{str}";
    }

    public CoreList<string> FileExtensions { get; } = [];

    public ReactivePropertySlim<string?> SelectedFileExtension { get; } = new();

    // EditorExtensions1:
    //     ExtensionConfigで指定されているItems
    //     通常これが優先される。
    // EditorExtensions2:
    //     ExtensionProvider.AllExtensionsで取得されるItems
    //     上のアイテムでMatchされなかったときこれが使われる。
    public CoreList<EditorExtensionWrapper> EditorExtensions1 { get; } = [];

    public CoreList<EditorExtensionWrapper> EditorExtensions2 { get; } = [];

    public ReactiveCommand<EditorExtensionWrapper> HighPriority { get; } = new();

    public ReactiveCommand<EditorExtensionWrapper> LowPriority { get; } = new();

    public ReactiveCommand<EditorExtensionWrapper> RemoveExt { get; } = new();

    public ReactiveCommand<EditorExtensionWrapper> AddExt { get; } = new();

    public ReactiveCommand AddFileExtension { get; }

    public ReadOnlyReactivePropertySlim<bool> CanAddFileExtension { get; }

    public ReactiveCommand RemoveFileExtension { get; }

    public ReactiveProperty<string> FileExtensionInput { get; }

    public AsyncReactiveCommand NavigateParent { get; } = new();

    public override void Dispose()
    {
        _disposables.Dispose();
    }
}
