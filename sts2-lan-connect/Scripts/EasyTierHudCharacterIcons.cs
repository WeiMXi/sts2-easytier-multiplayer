using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.DailyRun;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2LanConnect.Scripts;

internal static class EasyTierHudCharacterIcons
{
    private static readonly FieldInfo? DailyLobby = typeof(NDailyRunScreen)
        .GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Dictionary<string, Texture2D?> Icons = new(StringComparer.Ordinal);

    internal static Dictionary<ulong, string> Read(INetGameService? service)
    {
        var result = new Dictionary<ulong, string>();
        if (service?.IsConnected != true) return result;

        var manager = RunManager.Instance;
        if (manager is { IsInProgress: true, IsCleaningUp: false } &&
            ReferenceEquals(manager.NetService, service) && manager.DebugOnlyGetState() is { } run)
        {
            foreach (var player in run.Players)
                if (player.Character?.Id.Entry is { } key) result[player.NetId] = key;
            return result;
        }

        var menu = NGame.Instance?.MainMenu;
        if (!GodotObject.IsInstanceValid(menu) || !menu!.IsNodeReady() || !menu.IsVisibleInTree() ||
            menu.SubmenuStack.Peek() is not { } screen || !screen.IsVisibleInTree())
            return result;
        var startup = screen switch
        {
            NCharacterSelectScreen standard => standard.Lobby,
            NDreadScreen dread => dread.Lobby,
            NCustomRunScreen custom => custom.Lobby,
            NDailyRunScreen daily => DailyLobby?.GetValue(daily) as StartRunLobby,
            _ => null,
        };
        if (startup is not null && ReferenceEquals(startup.NetService, service))
            foreach (var player in startup.Players)
                if (player.character?.Id.Entry is { } key) result[player.id] = key;
        if (EasyTierResumeLobby.GetLobby(screen) is { } load && ReferenceEquals(load.NetService, service))
            foreach (var player in load.Run.Players)
                if (player.CharacterId?.Entry is { } key) result[player.NetId] = key;
        return result;
    }

    internal static Texture2D? Get(string? key)
    {
        // Only accept a single model entry. New native portraits need no whitelist update.
        if (key is not { Length: > 0 and <= 64 } || key.Any(c => c != '_' && !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c)))
            return null;
        if (Icons.TryGetValue(key, out var icon)) return icon;
        string path = $"res://images/ui/top_panel/character_icon_{key.ToLowerInvariant()}.png";
        if (!ResourceLoader.Exists(path)) return null;
        return Icons[key] = ResourceLoader.Load<Texture2D>(path);
    }
}
