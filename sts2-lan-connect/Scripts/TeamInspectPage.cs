using Godot;

namespace Sts2LanConnect.Scripts;

internal sealed partial class TeamInspectPage : VBoxContainer
{
    private readonly OptionButton _picker = new()
    {
        FitToLongestItem = false, ClipText = true, FocusMode = FocusModeEnum.None,
        SizeFlagsHorizontal = SizeFlags.ExpandFill
    };
    private readonly Button _previous = new() { Text = "‹", FocusMode = FocusModeEnum.None, CustomMinimumSize = new(36, 0) };
    private readonly Button _next = new() { Text = "›", FocusMode = FocusModeEnum.None, CustomMinimumSize = new(36, 0) };
    private readonly Label _hint = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly RichTextLabel _body = new()
    {
        BbcodeEnabled = false, FocusMode = FocusModeEnum.None, SizeFlagsVertical = SizeFlags.ExpandFill,
        AutowrapMode = TextServer.AutowrapMode.WordSmart
    };
    private List<TeamInspect.Peer> _peers = [];
    private TeamInspect.View? _rendered;

    public TeamInspectPage()
    {
        Name = "TeamInspectPage";
        SizeFlagsVertical = SizeFlags.ExpandFill;
        var row = new HBoxContainer();
        row.AddChild(_previous);
        row.AddChild(_picker);
        row.AddChild(_next);
        row.AddChild(_hint);
        AddChild(row);
        AddChild(_body);
        AddThemeConstantOverride("separation", 8);
        _hint.AddThemeColorOverride("font_color", EasyTierOverlayStyle.Muted);
        _body.AddThemeConstantOverride("line_separation", 5);
        _previous.Pressed += () => Cycle(-1);
        _next.Pressed += () => Cycle(1);
        _picker.ItemSelected += _ => Refresh();
        VisibilityChanged += () =>
        {
            if (IsVisibleInTree()) return;
            _body.Clear();
            _rendered = null;
        };
    }

    private void Cycle(int offset)
    {
        if (_peers.Count < 2) return;
        _picker.Select((_picker.Selected + offset + _peers.Count) % _peers.Count);
        Refresh();
    }

    // Called by the existing chat timer only while the page is open.
    internal void Refresh()
    {
        bool zh = TeamInspect.Chinese;
        string hint = zh ? "只读 · F8" : "Read only · F8";
        if (_hint.Text != hint) _hint.Text = hint;
        var peers = TeamInspect.Roster();
        if (!_peers.SequenceEqual(peers))
        {
            // A seat can disappear or be renamed while its popup is open.
            // Keep selection by network ID and never reuse a stale row index.
            if (_picker.GetPopup().Visible) _picker.GetPopup().Hide();
            ulong? prior = SelectedId();
            _peers = peers;
            _picker.Clear();
            foreach (var peer in peers) _picker.AddItem(peer.Name);
            if (peers.Count != 0) _picker.Select(Math.Max(0, peers.FindIndex(p => p.Id == prior)));
            _previous.Disabled = _next.Disabled = peers.Count < 2;
            _picker.Disabled = peers.Count == 0;
        }

        TeamInspect.View view = SelectedId() is ulong id ? TeamInspect.Read(id) :
            TeamInspect.Notice(zh ? "暂无队友" : "No teammates");
        if (_rendered == view) return;
        _rendered = view;
        _body.Clear();
        if (view.Potions.Length > 0) Heading(view.Potions, EasyTierOverlayStyle.Leaf);
        _body.AddText(view.Slots);
        if (view.Hand.Length > 0)
        {
            _body.AddText("\n\n");
            Heading(view.Hand, EasyTierOverlayStyle.Gold);
            _body.AddText(view.Cards);
        }
    }

    private ulong? SelectedId() =>
        _picker.Selected >= 0 && _picker.Selected < _peers.Count ? _peers[_picker.Selected].Id : null;

    private void Heading(string text, Color color)
    {
        _body.PushColor(color);
        _body.AddText(text + "\n");
        _body.Pop();
    }
}
