using System;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Platform;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierDreadLobbyPresentation
{
    internal static void Refresh(NDreadScreen screen)
    {
        if (!screen.IsVisibleInTree() || screen.Lobby?.NetService is not { } service)
            return;
        if (service.Platform != PlatformType.None
            && EasyTierSession.GetRoomForService(service, host: service is NetHostGameService) is null)
            return;

        // Both labels in the native DreadNameText scene start with "Test".
        // Client setup doesn't always select a character immediately. Clear
        // only the authored placeholders and let the game populate real titles
        // and animate their shadow normally when a player selects a character.
        ClearPlaceholder(screen.GetNodeOrNull<RichTextLabel>("DreadNameText/Name"));
        ClearPlaceholder(screen.GetNodeOrNull<RichTextLabel>("DreadNameText/Name/Shadow"));
    }

    private static void ClearPlaceholder(RichTextLabel? label)
    {
        if (label is not null && string.Equals(label.Text.Trim(), "Test", StringComparison.OrdinalIgnoreCase))
            label.Text = "";
    }
}
