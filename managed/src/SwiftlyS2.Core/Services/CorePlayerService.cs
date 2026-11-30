using SwiftlyS2.Core.Events;
using SwiftlyS2.Core.Players;
using SwiftlyS2.Core.Scheduler;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Memory;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.SteamAPI;

namespace SwiftlyS2.Core.Services;

internal class CorePlayerService : IDisposable
{
    private delegate void ClientSettingsChanged( nint pThis, int slot );

    private readonly ISwiftlyCore core;

    private IUnmanagedFunction<ClientSettingsChanged>? clientSettingsChanged;
    private Guid clientSettingsChangedGuid;
    private readonly Guid firstSpawnHookGuid;
    private Callback<ValidateAuthTicketResponse_t>? authTicketResponse;

    public CorePlayerService( ISwiftlyCore core )
    {
        this.core = core;

        HookClientSettingsChanged();
        core.Event.OnSteamAPIActivated += OnSteamAPIActivated;

        firstSpawnHookGuid = core.GameEvent.HookPost<EventPlayerSpawn>(@event =>
        {
            if (@event.UserIdPlayer is Player player) player.IsFirstSpawn = false;
            return HookResult.Continue;
        });
    }

    private void HookClientSettingsChanged()
    {
        var offset = core.GameData.GetOffset("CSource2GameClients::ClientSettingsChanged");
        clientSettingsChanged = core.Memory.GetUnmanagedFunctionByVTable<ClientSettingsChanged>(core.Memory.GetVTableAddress(Library.Server, "CSource2GameClients")!.Value, offset);
        clientSettingsChangedGuid = clientSettingsChanged.AddHook(next =>
        {
            return ( pThis, slot ) =>
            {
                next()(pThis, slot);
                EventPublisher.InvokeOnClientSettingsChanged(slot);
            };
        });
    }

    private void OnSteamAPIActivated()
    {
        authTicketResponse?.Dispose();
        authTicketResponse = Callback<ValidateAuthTicketResponse_t>.Create(OnValidateAuthTicket);
    }

    private static void OnValidateAuthTicket( ValidateAuthTicketResponse_t response )
    {
        var steamId = response.m_SteamID.GetSteamID64();
        if (steamId == 0) return;

        var authorized = response.m_eAuthSessionResponse == EAuthSessionResponse.k_EAuthSessionResponseOK;

        // 本回调跑在 Steamworks 回调线程:直接枚举玩家表(Values 会锁全表)会与主线程
        // OnTick 争用;改用 steamid → player 字典定位,未命中时退回只读快照遍历。
        Player? player = null;
        if (PlayerManagerService.SteamIdToPlayerObjects.TryGetValue(steamId, out var mapped) &&
            mapped is Player mappedPlayer && !mappedPlayer.IsDisposed && mappedPlayer.UnauthorizedSteamID == steamId)
        {
            player = mappedPlayer;
        }
        else
        {
            foreach (var obj in PlayerManagerService.PlayerSnapshot)
            {
                if (obj is Player p && !p.IsDisposed && p.UnauthorizedSteamID == steamId)
                {
                    player = p;
                    break;
                }
            }
        }

        if (player == null) return;

        // ChangeAuthorizationState 会派发 OnClientSteamAuthorize 插件事件,
        // 事件回调假定主线程上下文,QueueOrNow 把它挪回下一 tick 执行。
        _ = SchedulerManager.QueueOrNow(() => player.ChangeAuthorizationState(authorized));
    }

    public void Dispose()
    {
        core.Event.OnSteamAPIActivated -= OnSteamAPIActivated;
        authTicketResponse?.Dispose();
        authTicketResponse = null;
        core.GameEvent.Unhook(firstSpawnHookGuid);
        clientSettingsChanged?.RemoveHook(clientSettingsChangedGuid);
        clientSettingsChanged = null;
    }
}
