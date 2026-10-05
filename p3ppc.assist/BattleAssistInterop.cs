using System.Threading;

namespace p3ppc.assist;

public static class BattleAssistInterop
{
    private static Mod? _instance;

    public static bool Installed => Volatile.Read(ref _instance) != null;

    internal static void Bind(Mod instance) => Volatile.Write(ref _instance, instance);

    public static bool AttachHost() => Volatile.Read(ref _instance)?.AttachBattleControlsHost() ?? false;

    public static void NotifyTurn(nint task, nint action) => Volatile.Read(ref _instance)?.HostedTurnInitialized(task, action);

    public static int PreMenu(nint menu, int flags) => Volatile.Read(ref _instance)?.HostedPreMenu(menu, flags) ?? -1;

    public static ushort PostMenu(nint menu, int flags, ushort nativeResult) => Volatile.Read(ref _instance)?.HostedPostMenu(menu, flags, nativeResult) ?? nativeResult;
}
