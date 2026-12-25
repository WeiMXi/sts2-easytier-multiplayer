using Godot;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

// Passive per-companion view just below the visible HP strip. The native list
// lays out rows; reserve only enough room for the marker, never resize its hitbox.
internal sealed partial class EasyTierRunRosterQuality : PanelContainer
{
    private const string BadgeName = "LanConnectRunQualityBadge";
    private const float GapBelowHealth = 2f;
    private const float BottomPadding = 2f;
    private static readonly Color UnknownColor = new("#b4c9d1");
    private static Font? _font;
    private Label _label = null!;
    private Color _color = UnknownColor;
    private float? _reservedRowHeight;
    private float _rowHeightBeforeReservation;

    internal static void Refresh(NMultiplayerPlayerState row)
    {
        if (!row.IsNodeReady() || !row.IsInsideTree()) return;
        var badge = row.GetNodeOrNull<EasyTierRunRosterQuality>(BadgeName);
        static void HideBadge(EasyTierRunRosterQuality? existing, NMultiplayerPlayerState target)
        {
            if (existing is null) return;
            existing.ReleaseRowReservation(target);
            existing.Hide();
        }
        if (!row.IsVisibleInTree() || RunManager.Instance is not { IsInProgress: true, IsCleaningUp: false } run ||
            EasyTierGameQuality.Current is not { Service: { IsConnected: true } service } sample ||
            service is not (NetHostGameService or NetClientGameService) ||
            !ReferenceEquals(run.NetService, service) ||
            row.Player is not { } player || player.NetId == 0 ||
            (service is NetHostGameService && player.NetId == service.NetId) ||
            // The root HealthBar stretches across the row. Its inner control is the
            // actual compact HP strip (and its local bottom is independent of row height).
            row.GetNodeOrNull<Control>("%HealthBar/HpBarContainer") is not { } bar ||
            !bar.IsVisibleInTree() || bar.Size.X <= 0 || bar.Size.Y <= 0)
        {
            HideBadge(badge, row);
            return;
        }

        bool isHostRow = false;
        EasyTierNetworkHud.Quality quality;
        if (service is NetHostGameService)
        {
            quality = sample.For(player.NetId);
        }
        else if (service is NetClientGameService client)
        {
            if (client.HostNetId != 0 && player.NetId == client.HostNetId)
            {
                isHostRow = true;
                quality = sample.For(client.HostNetId);
            }
            else if (RoomTopologySession.ReadHostQualityForPlayer(client, player.NetId) is { } reported)
            {
                quality = reported;
            }
            else
            {
                HideBadge(badge, row);
                return;
            }
        }
        else
        {
            HideBadge(badge, row);
            return;
        }

        // The native v0.114.0 state row is a Control, not a Container.
        if (badge is null)
        {
            badge = new EasyTierRunRosterQuality { Name = BadgeName };
            badge.Setup(row);
        }

        if (isHostRow)
            badge.ApplyDisplay(EasyTierHudText.RunRosterQuality(true, quality.Rtt, quality.Loss), quality);
        else
            badge.ApplyQuality(quality);

        // Anchor to the visible strip's lower-left edge in the row's local space.
        Vector2 barBottom = bar.GetGlobalTransform() * new Vector2(0, bar.Size.Y);
        Vector2 position = row.GetGlobalTransform().AffineInverse() * barBottom + new Vector2(0, GapBelowHealth);
        if (badge.Position != position) badge.Position = position;
        badge.ReserveRowHeight(row, position.Y + badge.Size.Y + BottomPadding);
        badge.Show();
    }

    private void ReserveRowHeight(NMultiplayerPlayerState row, float bottom)
    {
        // Stock MultiplayerPlayerContainer is a VBoxContainer with a C# script
        // declared as Control. Query the native class, not the C# wrapper type.
        if (row.GetParent()?.IsClass("VBoxContainer") != true || !float.IsFinite(bottom))
        {
            ReleaseRowReservation(row);
            return;
        }

        Vector2 minimum = row.CustomMinimumSize;
        if (_reservedRowHeight is not { } owned || !Mathf.IsEqualApprox(minimum.Y, owned))
        {
            // A layout/mod change supersedes our previous reservation; preserve it.
            _reservedRowHeight = null;
            _rowHeightBeforeReservation = minimum.Y;
        }

        float reserved = Mathf.Max(_rowHeightBeforeReservation, Mathf.Ceil(bottom));
        if (Mathf.IsEqualApprox(reserved, _rowHeightBeforeReservation))
        {
            ReleaseRowReservation(row);
            return;
        }
        _reservedRowHeight = reserved;
        if (!Mathf.IsEqualApprox(minimum.Y, reserved))
            row.CustomMinimumSize = new Vector2(minimum.X, reserved);
    }

    private void ReleaseRowReservation(NMultiplayerPlayerState row)
    {
        if (_reservedRowHeight is not { } owned) return;
        _reservedRowHeight = null;
        Vector2 minimum = row.CustomMinimumSize;
        if (Mathf.IsEqualApprox(minimum.Y, owned))
            row.CustomMinimumSize = new Vector2(minimum.X, _rowHeightBeforeReservation);
    }

    private void ApplyQuality(EasyTierNetworkHud.Quality quality) =>
        ApplyDisplay(EasyTierHudText.RunRosterQuality(false, quality.Rtt, quality.Loss), quality);

    private void ApplyDisplay(string text, EasyTierNetworkHud.Quality quality)
    {
        if (_label.Text != text)
        {
            _label.Text = text;
            Size = GetCombinedMinimumSize();
        }

        Color color = quality.Rtt.HasValue || quality.Loss.HasValue ? quality.Color : UnknownColor;
        if (_color != color)
        {
            _color = color;
            _label.AddThemeColorOverride("font_color", color);
        }
    }

    private void Setup(NMultiplayerPlayerState row)
    {
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        ZIndex = 1;
        _font ??= EasyTierNetworkHud.CreateHudFont();
        var panel = EasyTierOverlayStyle.Box(new Color("#142232"), new Color("#3d536b"), 5, 2);
        panel.ContentMarginTop = 0;
        panel.ContentMarginBottom = 0;
        AddThemeStyleboxOverride("panel", panel);

        _label = EasyTierNetworkHud.MakeLabel(_font, "", 13, UnknownColor);
        _label.MouseFilter = MouseFilterEnum.Ignore;
        _label.VerticalAlignment = VerticalAlignment.Center;
        AddChild(_label);
        row.AddChild(this);
    }
}
