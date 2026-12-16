using System.Reflection;

// Real session with no relay links. Never call Start in UI fixtures.
internal static class IdleTransport
{
    internal static object Create(Func<string, Type> find)
    {
        var constructor = find("TransportSession").GetConstructors().Single();
        var parameters = constructor.GetParameters();
        var links = Array.CreateInstance(parameters[4].ParameterType.GetElementType()!, 0);
        var mode = Activator.CreateInstance(parameters[7].ParameterType);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var room = find("EasyTierRoom").GetMethod("Create", flags)!.Invoke(null, null);
        return constructor.Invoke([room, true, 0u, (ushort)0, links,
            false, false, mode, (Action<string>)(_ => { }), false,
            parameters[10].DefaultValue, parameters[11].DefaultValue]);
    }
}
