namespace Sts2LanConnect.Scripts;

// Session-only state, never serialized or restored.
internal static class EasyTierRememberedRooms
{
    internal sealed record State(string? Checkpoint, EasyTierRoom? Host, EasyTierRoom[] Guests);
    internal static State Current { get; private set; } = new(null, null, []);

    internal static void SetHost(string checkpoint, EasyTierRoom room) =>
        Current = Current with { Checkpoint = checkpoint, Host = room };

    internal static void RememberGuest(EasyTierRoom room) =>
        Current = Current with { Guests = Current.Guests.Where(old => old != room).Prepend(room).Take(8).ToArray() };
}
