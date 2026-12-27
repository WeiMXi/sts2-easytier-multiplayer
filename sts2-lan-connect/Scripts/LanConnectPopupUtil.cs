using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using static Sts2LanConnect.Scripts.LanConnectNetUtil;

namespace Sts2LanConnect.Scripts;

internal static class LanConnectPopupUtil
{
    public static void ShowInfo(string body)
    {
        NErrorPopup? popup = NErrorPopup.Create("SpireLink · 四海联机", body, showReportBugButton: false);
        if (popup != null)
        {
            NModalContainer.Instance?.Add(popup);
        }
    }

    private sealed record EndpointEntry(string Endpoint, string ButtonLabel, string DisplayLine, bool IsRecommended);

    private static AcceptDialog? _endpointDialog;

    public static void ShowEndpointInfo(string intro, string endpoint, string? footer = null)
    {
        string trimmed = endpoint.Trim();
        string fullEndpoint;
        string buttonLabel;
        if (TryParseEndpoint(trimmed, out string ip, out ushort port, out _))
        {
            fullEndpoint = $"{ip}:{port}";
            buttonLabel = port == LanConnectConstants.DefaultPort ? ip : fullEndpoint;
        }
        else
        {
            fullEndpoint = trimmed;
            buttonLabel = trimmed;
        }
        string displayLine = $"[推荐] {fullEndpoint}  (默认地址，手动指定)";
        ShowEndpointEntries(intro, [new EndpointEntry(fullEndpoint, buttonLabel, displayLine, true)], footer);
    }

    public static void ShowEndpointOptions(string intro, IReadOnlyList<LanEndpointCandidate> endpoints, string? footer = null)
    {
        var entries = endpoints
            .Select(c => new EndpointEntry(c.Endpoint, c.Address, c.ToDisplayLine(), c.IsRecommended))
            .ToArray();
        ShowEndpointEntries(intro, entries, footer);
    }

    private static void ShowEndpointEntries(string intro, IReadOnlyList<EndpointEntry> endpoints, string? footer)
    {
        string body = BuildEndpointBody(intro, endpoints, footer);
        string endpointToCopy = endpoints.FirstOrDefault(candidate => candidate.IsRecommended)?.Endpoint
            ?? endpoints.FirstOrDefault()?.Endpoint
            ?? $"127.0.0.1:{LanConnectConstants.DefaultPort}";

        if (Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(tree.Root))
        {
            bool copied = EasyTierUi.TryCopyToClipboard(endpointToCopy);
            ShowInfo(copied ? $"{body}\n\n地址已自动复制到剪贴板。" : body);
            return;
        }

        if (GodotObject.IsInstanceValid(_endpointDialog) && !_endpointDialog!.IsQueuedForDeletion())
        {
            _endpointDialog.Hide();
            _endpointDialog.QueueFree();
        }

        Control? previousFocus = tree.Root.GuiGetFocusOwner();
        AcceptDialog dialog = new()
        {
            Title = "SpireLink · 四海联机",
            DialogText = body,
            DialogAutowrap = true,
            OkButtonText = "关闭",
            DialogHideOnOk = true,
            DialogCloseOnEscape = true
        };
        _endpointDialog = dialog;

        foreach (EndpointEntry candidate in endpoints.Reverse())
        {
            string copyText = candidate.IsRecommended ? $"复制推荐地址 {candidate.ButtonLabel}" : $"复制地址 {candidate.ButtonLabel}";
            Button copyButton = dialog.AddButton(copyText, false, string.Empty);
            copyButton.Connect(Button.SignalName.Pressed, Callable.From(() =>
            {
                bool copied = EasyTierUi.TryCopyToClipboard(candidate.Endpoint);
                dialog.DialogText = copied
                    ? $"{body}\n\n已复制到剪贴板：{candidate.Endpoint}"
                    : $"{body}\n\n当前系统剪贴板不可用，请手动输入：{candidate.Endpoint}";
            }));
        }

        dialog.Confirmed += dialog.QueueFree;
        dialog.CloseRequested += dialog.QueueFree;
        dialog.Canceled += dialog.QueueFree;
        dialog.TreeExiting += () =>
        {
            if (ReferenceEquals(_endpointDialog, dialog)) _endpointDialog = null;
            EasyTierUi.RestoreFocusDeferred(previousFocus);
        };

        tree.Root.AddChild(dialog);
        EasyTierOverlayFont.Apply(dialog);
        dialog.PopupCentered();
    }

    private static string BuildEndpointBody(string intro, IReadOnlyList<EndpointEntry> endpoints, string? footer)
    {
        System.Text.StringBuilder builder = new();
        builder.AppendLine(intro);
        builder.AppendLine();
        builder.AppendLine("可用地址：");

        foreach (EndpointEntry candidate in endpoints)
        {
            builder.AppendLine(candidate.DisplayLine);
        }

        if (!string.IsNullOrWhiteSpace(footer))
        {
            builder.AppendLine();
            builder.Append(footer);
        }

        return builder.ToString().TrimEnd();
    }
}
