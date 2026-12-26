using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Beutl.Utilities;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.Views;

internal static class AgentClipboardHelper
{
    public static Task<bool> TryCopyTextAsync(Visual source, string? text, ILogger logger, string failureMessage) =>
        TryCopyTextAsync(TopLevel.GetTopLevel(source), text, logger, failureMessage);

    public static Task<bool> TryCopyTextAsync(
        TopLevel? topLevel,
        string? text,
        ILogger logger,
        string failureMessage
    ) => TryCopyAsync(topLevel, clipboard => clipboard.SetTextAsync(text), logger, failureMessage);

    public static async Task<bool> TryCopyAsync(
        TopLevel? topLevel,
        Func<IClipboard, Task> copy,
        ILogger logger,
        string failureMessage
    )
    {
        if (topLevel?.Clipboard is not { } clipboard)
            return false;
        try
        {
            await copy(clipboard);
            return true;
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            logger.LogWarning(ex, "{Message}", failureMessage);
            return false;
        }
    }

    // Shows a check mark in place of a copy icon for a second. Showing it again restarts the second, and the delay
    // of an earlier showing leaves the newer one alone.
    private static readonly ConditionalWeakTable<FluentIcon, object> s_copiedTokens = new();

    public static async Task ShowCopiedAsync(FluentIcon icon, TimeSpan? delay = null)
    {
        var token = new object();
        s_copiedTokens.AddOrUpdate(icon, token);
        icon.Icon = Icon.Checkmark;
        await Task.Delay(delay ?? TimeSpan.FromSeconds(1));
        if (
            s_copiedTokens.TryGetValue(icon, out object? current)
            && ReferenceEquals(current, token)
            && icon.Icon == Icon.Checkmark
        )
        {
            icon.Icon = Icon.Copy;
        }
    }
}
