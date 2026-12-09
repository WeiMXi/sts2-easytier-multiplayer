using System;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer;

namespace Sts2LanConnect.Scripts;

// One passive child per native player row; the vanilla name, HP bar and input are untouched.
internal sealed partial class EasyTierRosterQuality : PanelContainer
{
    private const string BadgeName = "LanConnectQualityBadge";
    private const float BadgeHeight = 19;
    private static Font? _font;
    private static StyleBoxFlat? _panelStyle;
    private Label _text = null!;
    private float _originalMinY, _expandedMinY;
    private long _refreshAt;
    private ulong _sampledPlayer;
    private Color _lastColor;
    private bool _hasColor;

    internal static void Refresh(Control row, ulong playerId, bool lobby)
    {
        if (!row.IsNodeReady()) return;
        var badge = row.GetNodeOrNull<EasyTierRosterQuality>(BadgeName);
        if (EasyTierSession.GetHudGameService() is not NetHostGameService { IsConnected: true } host)
        {
            badge?.Deactivate(row);
            return;
        }

        if (badge is null)
        {
            // In the standard lobby and run, these rows are arranged by native containers.
            // Leave unfamiliar manually positioned variants untouched.
            if (row.GetParent() is not Container) return;
            badge = new EasyTierRosterQuality { Name = BadgeName, MouseFilter = MouseFilterEnum.Ignore };
            badge.Setup(row, lobby);
        }

        badge.Activate(row);
        long now = System.Environment.TickCount64;
        if (badge._sampledPlayer == playerId && now < badge._refreshAt) return;
        badge._sampledPlayer = playerId;
        badge._refreshAt = now + EasyTierNetworkHud.QualityRefreshMs;
        EasyTierNetworkHud.Quality quality = default;
        bool local = playerId == host.NetId;
        if (!local && playerId != 0)
            foreach (var peer in host.ConnectedPeers)
                if (peer.peerId == playerId && peer.readyForBroadcasting)
                {
                    quality = EasyTierNetworkHud.SampleGame(host, playerId);
                    break;
                }

        string value = EasyTierHudText.RosterQuality(local, quality.Rtt, quality.Loss);
        if (badge._text.Text != value)
            badge._text.Text = value;
        Color color = local ? EasyTierOverlayStyle.Blue : quality.Color;
        if (!badge._hasColor || badge._lastColor != color)
        {
            badge._lastColor = color;
            badge._hasColor = true;
            badge._text.AddThemeColorOverride("font_color", color);
        }
    }

    private void Setup(Control row, bool lobby)
    {
        _font ??= EasyTierNetworkHud.CreateHudFont();
        var pos = lobby ? new Vector2(75, 56) : new Vector2(67, Math.Max(63, row.CustomMinimumSize.Y - 1));
        Position = pos;
        _originalMinY = row.CustomMinimumSize.Y;
        ZIndex = 1;
        if (_panelStyle is null)
        {
            var style = EasyTierOverlayStyle.Box(new Color("#211814"), EasyTierOverlayStyle.Hairline, 4, 4);
            style.ContentMarginTop = 0;
            style.ContentMarginBottom = 0;
            _panelStyle = style;
        }
        AddThemeStyleboxOverride("panel", _panelStyle);
        _text = EasyTierNetworkHud.MakeLabel(_font, "", 13, EasyTierOverlayStyle.Muted);
        _text.VerticalAlignment = VerticalAlignment.Center;
        _text.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        AddChild(_text);
        row.AddChild(this);
        Position = pos;
        Size = new Vector2(132, Math.Max(BadgeHeight, GetCombinedMinimumSize().Y));
        _expandedMinY = Math.Max(_originalMinY, pos.Y + Size.Y + 1);
    }

    private void Activate(Control row)
    {
        if (row.CustomMinimumSize.Y < _expandedMinY)
            row.CustomMinimumSize = new Vector2(row.CustomMinimumSize.X, _expandedMinY);
        Show();
    }

    private void Deactivate(Control row)
    {
        if (!Visible) return;
        Hide();
        _refreshAt = 0;
        if (Mathf.IsEqualApprox(row.CustomMinimumSize.Y, _expandedMinY))
            row.CustomMinimumSize = new Vector2(row.CustomMinimumSize.X, _originalMinY);
    }
}
