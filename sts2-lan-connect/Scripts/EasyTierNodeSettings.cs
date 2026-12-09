using System.IO;
using System.Text.Json;
using Godot;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierNodeSettings
{
    private static Control? _open;

    internal static void Show(bool forRemotePlay = false)
    {
        if (Engine.GetMainLoop() is not SceneTree tree || !GodotObject.IsInstanceValid(tree.Root)) return;
        if (GodotObject.IsInstanceValid(_open)) return;

        EasyTierPeerSelection selection;
        bool readFailed = false;
        try { selection = EasyTierPeerCatalog.LoadCurrent(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            readFailed = true;
            selection = new([], []);
        }

        var enabled = selection.Enabled.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
        var custom = selection.Custom.ToList();
        // Embedded in the game's viewport; the footer never participates in
        // the scrolling content or in native window/dialog minimum sizing.
        var layer = new CanvasLayer { Layer = 125 };
        var overlay = new ColorRect
        {
            Name = "EasyTierNodeSettingsOverlay",
            Color = new Color(0, 0, 0, 0.72f),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _open = overlay;
        layer.AddChild(overlay);
        overlay.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var panel = new PanelContainer
        {
            Name = "NodeSettingsPanel",
            Theme = new Theme { DefaultFont = EasyTierOverlayFont.Regular, DefaultFontSize = 18 }
        };
        panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = new Color("#1b2228"),
            BorderColor = new Color("#48525b"),
            BorderWidthTop = 1, BorderWidthBottom = 1, BorderWidthLeft = 1, BorderWidthRight = 1,
            CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
            CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
            ContentMarginLeft = 16, ContentMarginRight = 16, ContentMarginTop = 12, ContentMarginBottom = 12
        });
        overlay.AddChild(panel);
        var shell = new VBoxContainer();
        shell.AddThemeConstantOverride("separation", 8);
        panel.AddChild(shell);
        var title = new Label { Text = "EasyTier 节点设置" };
        title.AddThemeFontSizeOverride("font_size", 22);
        shell.AddChild(title);
        var scroll = new ScrollContainer
        {
            Name = "NodeSettingsScroll", FollowFocus = true,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        shell.AddChild(scroll);
        var root = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(root);
        root.AddThemeConstantOverride("separation", 10);
        root.AddChild(new Label
        {
            Text = (forRemotePlay ? "远程联机尚未启用节点。请选择并保存后，再重试创建或加入。\n" : "")
                + "跨网联机默认使用四个社区节点。节点运营方可能看到连接 IP，直连失败时也可能中继游戏流量。\n"
                + "可手动勾选或添加信任的节点。自建时请确保全队至少启用一个共同可达的节点。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        var latencyFirst = new CheckBox
        {
            Text = "优先选择低延迟路径（实验）",
            ButtonPressed = selection.LatencyFirst,
            TooltipText = "默认优先较少跳数。开启后按 EasyTier 的路径延迟估计选路，不保证降低丢包。\n仅在下次新开或加入 EasyTier 房间生效，当前对局和复用原连接的快速 SL 不换路由策略。"
        };
        root.AddChild(latencyFirst);
        var recoveryGrace = new CheckBox
        {
            Text = "对局短时断流时多等一会（默认开启）",
            ButtonPressed = selection.RecoveryGrace,
            TooltipText = "仅延长本机作为成员时正在玩的 EasyTier 对局的 ENet 容错。房主保留原有预算。\n"
                + "不改变入房超时、快速 SL 或主动退出。真正断网时也会多等几秒。可取消勾选；下次新建或加入房间生效。"
        };
        root.AddChild(recoveryGrace);
        var rows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rows.AddThemeConstantOverride("separation", 5);

        var editor = new HBoxContainer();
        var input = new LineEdit
        {
            PlaceholderText = "输入自定义地址，例如 tcp://127.0.0.1:11010",
            MaxLength = EasyTierPeerCatalog.MaxEndpointLength,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        var add = new Button { Text = "添加节点" };
        var reset = new Button { Text = "恢复默认勾选" };
        var clear = new Button { Text = "取消全部勾选" };
        editor.AddChild(input);
        editor.AddChild(add);
        root.AddChild(editor);
        var presets = new HBoxContainer();
        presets.AddChild(reset);
        presets.AddChild(clear);
        root.AddChild(presets);
        root.AddChild(rows);

        root.AddChild(new Label
        {
            Text = "节点来自社区监控快照，不保证实时可达。只添加你信任的节点。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        });

        shell.AddChild(new HSeparator());
        var status = new Label
        {
            Name = "NodeSettingsStatus",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MaxLinesVisible = 2,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        shell.AddChild(status);
        var footer = new HBoxContainer { Name = "NodeSettingsFooter", Alignment = BoxContainer.AlignmentMode.End };
        var cancel = new Button
        {
            Name = "CancelNodes", Text = "取消", CustomMinimumSize = new Vector2(80, 38),
            Shortcut = new Shortcut { Events = [new InputEventKey { Keycode = Key.Escape }] }
        };
        var save = new Button { Name = "SaveNodes", Text = "保存", CustomMinimumSize = new Vector2(96, 38) };
        footer.AddChild(cancel);
        footer.AddChild(save);
        shell.AddChild(footer);

        void Status(string? detail = null)
        {
            status.Text = $"已勾选 {enabled.Count} / {EasyTierPeerCatalog.MaxEnabled}"
                + (detail is null ? "" : $"  ·  {detail}");
            status.TooltipText = detail ?? "";
        }

        void RefreshRows()
        {
            foreach (Node child in rows.GetChildren())
            {
                rows.RemoveChild(child);
                child.QueueFree();
            }

            void AddRow(string endpoint, string label, bool builtIn, bool isDefault)
            {
                string key = EasyTierPeerCatalog.Key(endpoint);
                var row = new HBoxContainer();
                var toggle = new CheckBox
                {
                    Text = endpoint,
                    TooltipText = $"{endpoint}\n{label}",
                    ButtonPressed = enabled.Contains(key),
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
                };
                toggle.Toggled += selected =>
                {
                    if (selected) enabled.Add(key);
                    else enabled.Remove(key);
                    Status();
                };
                row.AddChild(toggle);
                row.AddChild(new Label
                {
                    Text = (isDefault ? "默认 · " : "") + label,
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                    TooltipText = label,
                    HorizontalAlignment = HorizontalAlignment.Right
                });
                if (!builtIn)
                {
                    var remove = new Button { Text = "移除" };
                    remove.Pressed += () =>
                    {
                        custom.Remove(endpoint);
                        enabled.Remove(key);
                        RefreshRows();
                        Status();
                        input.GrabFocus();
                    };
                    row.AddChild(remove);
                }
                rows.AddChild(row);
            }

            if (custom.Count != 0)
            {
                rows.AddChild(new Label { Text = "自定义" });
                foreach (string endpoint in custom) AddRow(endpoint, "自定义节点", false, false);
            }
            rows.AddChild(new Label { Text = $"内置节点（{EasyTierPeerCatalog.Public.Count} 个）" });
            foreach (EasyTierPublicPeer peer in EasyTierPeerCatalog.Public)
                AddRow(peer.Endpoint, peer.Label, true, peer.Default);
        }

        void AddCustom()
        {
            if (!EasyTierPeerCatalog.TryEndpoint(input.Text, out string endpoint))
            {
                Status("地址无效，请使用 tcp、udp、ws、wss、https 或 txt。");
                return;
            }
            string key = EasyTierPeerCatalog.Key(endpoint);
            bool known = EasyTierPeerCatalog.Public.Any(p => EasyTierPeerCatalog.Key(p.Endpoint) == key)
                || custom.Any(p => EasyTierPeerCatalog.Key(p) == key);
            if (!known && custom.Count >= EasyTierPeerCatalog.MaxCustom)
            {
                Status($"最多可保存 {EasyTierPeerCatalog.MaxCustom} 个自定义节点。");
                return;
            }
            if (!known) custom.Insert(0, endpoint);
            bool atLimit = enabled.Count >= EasyTierPeerCatalog.MaxEnabled && !enabled.Contains(key);
            if (!atLimit) enabled.Add(key);
            RefreshRows();
            if (!known) Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(scroll)) scroll.EnsureControlVisible(rows);
            }).CallDeferred();
            input.Clear();
            input.GrabFocus();
            Status(atLimit ? "该节点未启用；可取消其他节点再勾选。" : known ? "已勾选该节点。" : "已添加，保存后生效。");
        }
        add.Pressed += AddCustom;
        input.TextSubmitted += _ => AddCustom();
        reset.Pressed += () =>
        {
            enabled = EasyTierPeerCatalog.Defaults.Select(EasyTierPeerCatalog.Key).ToHashSet(StringComparer.Ordinal);
            RefreshRows();
            Status("已恢复默认勾选。点击保存后生效；自定义节点仍保留。");
        };
        clear.Pressed += () =>
        {
            enabled.Clear();
            RefreshRows();
            Status("保存后不使用任何 EasyTier 节点，局域网直连仍可用。");
        };
        save.Pressed += () =>
        {
            try
            {
                string[] selected = EasyTierPeerCatalog.Public.Select(p => p.Endpoint).Concat(custom)
                    .Where(endpoint => enabled.Contains(EasyTierPeerCatalog.Key(endpoint))).ToArray();
                EasyTierPeerCatalog.SaveCurrent(new(selected, custom.ToArray(), latencyFirst.ButtonPressed, recoveryGrace.ButtonPressed));
                layer.QueueFree();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status(ex is InvalidOperationException ? ex.Message : "未能保存节点设置，请检查用户目录权限。");
            }
        };
        cancel.Pressed += layer.QueueFree;
        RefreshRows();
        Status(readFailed ? "无法读取原设置；当前未勾选任何节点。点击保存才会替换。" : null);
        void Fit()
        {
            var view = overlay.Size;
            panel.Size = new Vector2(Math.Max(1, Math.Min(770, view.X - 24)),
                Math.Max(1, Math.Min(650, view.Y - 24)));
            panel.Position = (view - panel.Size) / 2;
        }
        overlay.Resized += Fit;
        tree.Root.AddChild(layer);
        Fit();
        cancel.GrabFocus();
    }
}
