using System.Collections.Specialized;
using System.Globalization;
using System.Reactive.Disposables;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Collections;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Extensions.FFmpeg.Properties;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.Logging;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg.PropertyEditors;

internal sealed class EncoderOptionsEditorViewModel : IPropertyEditorContext
{
    private static readonly ILogger s_logger = Log.CreateLogger<EncoderOptionsEditorViewModel>();
    private readonly IPropertyAdapter<CoreList<AdditionalOption>> _property;
    private readonly FFmpegVideoEncoderSettings _settings;
    private readonly bool _useEncoderSuggestions;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly LatestRefreshTracker _refresh = new();
    private readonly HashSet<AdditionalOption> _observedOptions = [];
    private CoreList<AdditionalOption>? _list;
    private bool _mutating;
    private bool _disposed;

    public EncoderOptionsEditorViewModel(
        EnginePropertyAdapter<CoreList<AdditionalOption>> property,
        PropertyEditorExtension extension,
        bool useEncoderSuggestions = true
    )
    {
        _property = property;
        _settings = (FFmpegVideoEncoderSettings)property.Object;
        _useEncoderSuggestions = useEncoderSuggestions;
        Extension = extension;
        _subscriptions.Add(property.GetObservable().Subscribe(ObserveList));
        if (_useEncoderSuggestions)
        {
            _subscriptions.Add(_settings.Codec.GetObservable().Subscribe(_ => RequestUpdate()));
            _subscriptions.Add(_settings.Format.GetObservable().Subscribe(_ => RequestUpdate()));
            _subscriptions.Add(
                _settings
                    .Bitrate.GetObservable()
                    .Subscribe(_ =>
                    {
                        if (!_mutating)
                            ValuesChanged?.Invoke();
                    })
            );
        }
    }

    public PropertyEditorExtension Extension { get; }
    public bool UseEncoderSuggestions => _useEncoderSuggestions;
    public IReadOnlyList<AdditionalOption> Options => _list ?? [];
    public EncoderOptionInfo[] Descriptors { get; private set; } = [];
    public string? Status { get; private set; }
    public bool IsReadOnly => _property.IsReadOnly;
    public event Action? SchemaChanged;
    public event Action? ValuesChanged;

    public static string BuildCacheKey(CodecQueryParams query, int pixelFormat) =>
        $"{CodecOptionQuery.BuildCacheKey(query)}\0{pixelFormat.ToString(CultureInfo.InvariantCulture)}";

    public IEnumerable<EncoderOptionInfo> ActiveDescriptors =>
        Descriptors.Where(d => Options.Any(o => o.Name.Value == d.Name));

    public string? GetValue(string name) => Options.FirstOrDefault(o => o.Name.Value == name)?.Value.Value;

    // x264 and x265 encode at crf's quality and ignore the bitrate while crf is set, which the bitrate field alone
    // does not tell. Exports keep that behaviour, as the built-in presets pair a bitrate with crf on purpose. Other
    // encoders, such as VP9, use the two together, so they get no note.
    public string? BitrateNote =>
        _useEncoderSuggestions
        && _settings.Bitrate.Value > 0
        && IsCrfEnabled(GetValue("crf"))
        && IgnoresBitrateUnderCrf()
            ? Strings.EncoderOptionsBitrateUnusedWithCrf
            : null;

    // A negative crf, such as the encoder default -1, leaves rate control to the bitrate.
    private static bool IsCrfEnabled(string? crf) =>
        !string.IsNullOrWhiteSpace(crf)
        && (!double.TryParse(crf, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || value >= 0);

    private bool IgnoresBitrateUnderCrf()
    {
        if (!_settings.Codec.Value.Equals(CodecRecord.Default))
            return _settings.Codec.Value.Name is "libx264" or "libx264rgb" or "libx265";

        // These containers default to x264.
        return Path.GetExtension(_settings.OutputFile)?.ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".mkv";
    }

    public void SetValue(string name, string? value)
    {
        if (_disposed || IsReadOnly)
            return;
        Mutate(() =>
        {
            AdditionalOption[] matches = Options.Where(o => o.Name.Value == name).ToArray();
            if (value == null)
            {
                foreach (AdditionalOption option in matches)
                    _list?.Remove(option);
            }
            else if (matches.Length > 0)
            {
                matches[0].Value.Value = value;
                foreach (AdditionalOption duplicate in matches.Skip(1))
                    _list?.Remove(duplicate);
            }
            else
            {
                EnsureList().Add(new AdditionalOption(name, value));
            }
        });
    }

    public bool AddOption(string? name)
    {
        name = name?.Trim();
        if (_disposed || IsReadOnly || string.IsNullOrEmpty(name) || Options.Any(o => o.Name.Value == name))
            return false;
        string? defaultValue = Descriptors.FirstOrDefault(o => o.Name == name)?.DefaultValue;
        SetValue(name, defaultValue ?? "");
        return true;
    }

    public void RemoveOption(AdditionalOption option)
    {
        if (!_disposed && !IsReadOnly)
            Mutate(() => _list?.Remove(option));
    }

    public void RenameOption(AdditionalOption option, string name)
    {
        if (_disposed || IsReadOnly)
            return;
        name = name.Trim();
        if (Options.Any(o => o != option && o.Name.Value == name))
            return;
        option.Name.Value = name;
    }

    public void SetValue(AdditionalOption option, string value)
    {
        if (!_disposed && !IsReadOnly)
            option.Value.Value = value;
    }

    public string? GetWarning(EncoderOptionInfo descriptor, string? value)
    {
        if (value == null)
            return null;
        bool valid = descriptor.Kind switch
        {
            EncoderOptionKind.Choice => descriptor.Choices.Any(c => Matches(c, value))
                || descriptor.AllowsNumericValues
                    && decimal.TryParse(
                        value,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out decimal choiceNumber
                    )
                    && (!descriptor.RequiresInteger || decimal.Truncate(choiceNumber) == choiceNumber)
                    && WithinRange(descriptor, choiceNumber),
            EncoderOptionKind.Integer => decimal.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out decimal number
            )
                && decimal.Truncate(number) == number
                && WithinRange(descriptor, number),
            EncoderOptionKind.Number => decimal.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out decimal number
            ) && WithinRange(descriptor, number),
            EncoderOptionKind.Boolean => value.ToLowerInvariant()
                is "0"
                    or "1"
                    or "true"
                    or "false"
                    or "yes"
                    or "no"
                    or "on"
                    or "off"
                || value == "-1" && descriptor.Minimum < 0,
            _ => true,
        };
        return valid
            ? null
            : string.Format(CultureInfo.CurrentCulture, Strings.EncoderOptionInvalidValue, descriptor.Name, value);
    }

    public static bool Matches(EncoderOptionChoiceInfo choice, string value) =>
        choice.Value.Equals(value, StringComparison.Ordinal)
        || decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            && (
                choice.NumericValue == number
                || decimal.TryParse(
                    choice.Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out decimal namedNumber
                )
                    && number == namedNumber
            );

    private static bool WithinRange(EncoderOptionInfo descriptor, decimal value) =>
        (!descriptor.Minimum.HasValue || (double)value >= descriptor.Minimum.Value)
        && (!descriptor.Maximum.HasValue || (double)value <= descriptor.Maximum.Value);

    private CoreList<AdditionalOption> EnsureList()
    {
        if (_list == null)
            _property.SetValue(new CoreList<AdditionalOption>());
        return _list!;
    }

    private void Mutate(Action action)
    {
        _mutating = true;
        try
        {
            action();
        }
        finally
        {
            _mutating = false;
            ValuesChanged?.Invoke();
        }
    }

    private void ObserveList(CoreList<AdditionalOption>? list)
    {
        if (_list != null)
            _list.CollectionChanged -= OnCollectionChanged;
        foreach (AdditionalOption option in _observedOptions)
            Forget(option);
        _observedOptions.Clear();
        _list = list;
        if (_list != null)
            _list.CollectionChanged += OnCollectionChanged;
        ObserveItems();
        if (!_mutating)
            ValuesChanged?.Invoke();
    }

    private void ObserveItems()
    {
        foreach (AdditionalOption option in _observedOptions.Where(o => !Options.Contains(o)).ToArray())
        {
            Forget(option);
            _observedOptions.Remove(option);
        }
        foreach (AdditionalOption option in Options)
            if (_observedOptions.Add(option))
                Observe(option);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ObserveItems();
        if (!_mutating)
            ValuesChanged?.Invoke();
    }

    private void Observe(AdditionalOption option)
    {
        option.Name.ValueChanged += OnOptionChanged;
        option.Value.ValueChanged += OnOptionChanged;
    }

    private void Forget(AdditionalOption option)
    {
        option.Name.ValueChanged -= OnOptionChanged;
        option.Value.ValueChanged -= OnOptionChanged;
    }

    private void OnOptionChanged(object? sender, PropertyValueChangedEventArgs<string> e)
    {
        if (!_mutating)
            ValuesChanged?.Invoke();
    }

    private void RequestUpdate()
    {
        if (_disposed || !_useEncoderSuggestions)
            return;
        CodecQueryParams query = CodecOptionQuery.Create(_settings.Codec.Value, _settings.OutputFile);
        int pixelFormat = _settings.Format.Value;
        string key = BuildCacheKey(query, pixelFormat);
        if (FFmpegOptionsCaches.EncoderOptions.TryGetCached(key, out EncoderOptionInfo[]? cached))
        {
            _refresh.Supersede();
            ApplySchema(cached, null);
            return;
        }
        CancellationToken ct = _refresh.StartNew();
        ApplySchema([], Strings.EncoderOptionsLoading);
        _ = UpdateAsync(query, pixelFormat, key, ct);
    }

    private async Task UpdateAsync(CodecQueryParams query, int pixelFormat, string key, CancellationToken ct)
    {
        OptionsQueryResult<EncoderOptionInfo> result;
        try
        {
            result = await FFmpegOptionsCaches
                .EncoderOptions.GetOrQueryAsync(key, async () =>
                {
                    var connection = await FFmpegWorkerProcess
                        .DecodingInstance.EnsureStartedAsync()
                        .ConfigureAwait(false);
                    var response = await connection
                        .RequestAsync<QueryEncoderOptionsRequest, QueryEncoderOptionsResponse>(
                            MessageType.QueryEncoderOptions,
                            MessageType.QueryEncoderOptionsResult,
                            new QueryEncoderOptionsRequest
                            {
                                CodecName = query.CodecName,
                                OutputFile = query.OutputFile,
                                PixelFormat = pixelFormat,
                            }
                        )
                        .ConfigureAwait(false);
                    return new OptionsQueryResult<EncoderOptionInfo>(response.Options, response.Degraded);
                })
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (LatestRefreshTracker.IsCurrent(ct) && ex is not FFmpegLibrariesNotFoundException)
                s_logger.LogWarning(ex, "Failed to query encoder options from FFmpeg worker");
            result = new OptionsQueryResult<EncoderOptionInfo>([], Degraded: true);
        }
        if (!LatestRefreshTracker.IsCurrent(ct))
            return;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_disposed && LatestRefreshTracker.IsCurrent(ct))
                    ApplySchema(result.Items, result.Degraded ? Strings.EncoderOptionsUnavailable : null);
            });
        }
        catch (Exception ex)
        {
            if (!_disposed)
                s_logger.LogDebug(ex, "Dispatcher unavailable while applying encoder options");
        }
    }

    private void ApplySchema(EncoderOptionInfo[] descriptors, string? status)
    {
        Descriptors = descriptors;
        Status = status;
        SchemaChanged?.Invoke();
    }

    public void Accept(IPropertyEditorContextVisitor visitor) => visitor.Visit(this);

    public void WriteToJson(JsonObject json) { }

    public void ReadFromJson(JsonObject json) { }

    public void Dispose()
    {
        _disposed = true;
        _refresh.Dispose();
        _subscriptions.Dispose();
        if (_list != null)
            _list.CollectionChanged -= OnCollectionChanged;
        foreach (AdditionalOption option in _observedOptions)
            Forget(option);
        _observedOptions.Clear();
        SchemaChanged = null;
        ValuesChanged = null;
    }
}
