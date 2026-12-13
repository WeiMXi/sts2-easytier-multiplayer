using Godot;

namespace Sts2LanConnect.Scripts;

internal sealed partial class EasyTierPeerHistory : VBoxContainer
{
    private uint _id;
    private double _wait;
    private Label _route = null!, _summary = null!, _traffic = null!, _events = null!;
    private Control _plot = null!;
    private double?[] _points = [];
    public EasyTierPeerHistory() { }

    internal EasyTierPeerHistory(uint id, Font font)
    {
        _id = id;
        Name = "PeerHistory";
        Label Line(Color color)
        {
            var line = EasyTierNetworkHud.MakeLabel(font, "", 13, color);
            line.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            AddChild(line);
            return line;
        }
        _route = Line(EasyTierOverlayStyle.Gold);
        _summary = Line(EasyTierOverlayStyle.Muted);
        _plot = new Control { CustomMinimumSize = new Vector2(0, 56), MouseFilter = MouseFilterEnum.Ignore };
        _plot.Draw += DrawChart;
        AddChild(_plot);
        _traffic = Line(EasyTierOverlayStyle.Ink);
        _events = Line(EasyTierOverlayStyle.Muted);
    }

    public override void _Process(double delta)
    {
        if (_route is null || !IsVisibleInTree() || (_wait -= delta) > 0) return;
        _wait = 1;
        var data = EasyTierSession.DiagnosticsBond?.Inspect(_id);
        _plot.Visible = data is not null;
        if (data is null)
        {
            _route.Text = "暂无本机到该玩家的独立线路数据";
            _summary.Text = _traffic.Text = _events.Text = "";
            return;
        }
        _route.Text = $"主线路  {data.Current}    备用  {data.Backup}";
        _points = data.Delay;
        var valid = _points.OfType<double>().ToArray();
        _summary.Text = "近 60 秒 RTT  ·  " + (valid.Length == 0 ? "等待探测" :
            $"平均 {valid.Average():F0} ms   峰值 {valid.Max():F0} ms");
        _plot.QueueRedraw();
        static string F(long bytes) => EasyTierHudPeer.FormatBytes((ulong)bytes);
        _traffic.Text = $"本次连接 · 游戏数据（不含副本和校验）\n↑ {F(data.UpRate)}/s   累计 {F(data.Up)}\n↓ {F(data.DownRate)}/s   累计 {F(data.Down)}";
        _events.Text = data.Summary + "\n最近切换 · 新到旧\n" + (data.Events.Length == 0 ? "等待连接" : string.Join("\n", data.Events));
    }

    private void DrawChart()
    {
        var size = _plot.Size;
        _plot.DrawRect(new Rect2(Vector2.Zero, size), new Color("#101e29"));
        double top = Math.Max(10, _points.Max() ?? 0);
        Vector2? prev = null;
        for (int i = 0; i < _points.Length; i++)
        {
            if (_points[i] is not double ms) { prev = null; continue; }
            var p = new Vector2(3 + (size.X - 6) * i / 59, size.Y - 4 - (size.Y - 8) * (float)(ms / top));
            if (prev is { } a) _plot.DrawLine(a, p, EasyTierOverlayStyle.Leaf, 2, true);
            else _plot.DrawCircle(p, 2, EasyTierOverlayStyle.Leaf);
            prev = p;
        }
    }
}
