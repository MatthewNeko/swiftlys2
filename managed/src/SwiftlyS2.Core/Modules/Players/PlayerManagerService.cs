using System.Collections.Concurrent;
using SwiftlyS2.Core.Events;
using SwiftlyS2.Core.Natives;
using SwiftlyS2.Core.Scheduler;
using SwiftlyS2.Shared.EntitySystem;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;
using SwiftlyS2.Shared.Services;
using SwiftlyS2.Shared.SteamAPI;
using SwiftlyS2.Shared.Translation;

namespace SwiftlyS2.Core.Players;

internal class PlayerManagerService : IPlayerManagerService
{
    private readonly ITranslationService _translationService;
    private readonly IEntitySystemService _entitySystemService;
    private readonly IEngineService _engineService;
    public static ConcurrentDictionary<int, IPlayer> PlayerObjects { get; } = new();
    public static ConcurrentDictionary<ulong, IPlayer> SessionIdToPlayerObjects { get; } = new();
    public static ConcurrentDictionary<ulong, IPlayer> SteamIdToPlayerObjects { get; } = new();

    // 玩家表不可变快照:仅在玩家注册/注销(主线程、低频)时重建。
    // 每 tick 热路径(GetAllPlayers/GetAllValidPlayers/Collect)只读这份快照,
    // 不再触碰 ConcurrentDictionary 的 Values/Count(它们要 AcquireAllLocks,
    // 是主线程 OnTick 与后台线程争用的根源)。
    private static IPlayer[] _playerSnapshot = [];

    /// <summary>当前玩家表快照(只读,注册/注销时整体替换)。</summary>
    public static IPlayer[] PlayerSnapshot => Volatile.Read(ref _playerSnapshot);

    private static void RebuildSnapshot()
    {
        Volatile.Write(ref _playerSnapshot, [.. PlayerObjects.Values]);
    }

    // GetAllValidPlayers 的逐 tick 缓存:同一引擎 tick 内多个插件调用共享同一份结果。
    // IsValid 过滤依赖实体状态,跨 tick 必须重建。
    private volatile List<IPlayer> _validPlayersCache = [];
    private volatile int _validPlayersCacheTick = int.MinValue;

    private int GetCacheTick()
    {
        if (_engineService is Services.EngineService engine)
        {
            try
            {
                return engine.TickCount;
            }
            catch
            {
                // GlobalVars 尚未就绪(极早期)
            }
        }
        // 退化:粗粒度 15ms 时间片,约等于一个 tick
        return (int)(Environment.TickCount64 / 15);
    }

    public PlayerManagerService( ITranslationService translationService, IEntitySystemService entitySystemService, IEngineService engineService )
    {
        _translationService = translationService;
        _entitySystemService = entitySystemService;
        _engineService = engineService;
    }

    public static void RegisterPlayerObject( int playerid, ulong unauthorizedSteamID )
    {
        UnregisterPlayerObject(playerid);
        var player = new Player(playerid, unauthorizedSteamID);
        _ = PlayerObjects.TryAdd(playerid, player);
        _ = SessionIdToPlayerObjects.TryAdd(player.SessionId, player);
        if (unauthorizedSteamID != 0)
        {
            SteamIdToPlayerObjects[unauthorizedSteamID] = player;
        }
        RebuildSnapshot();
    }

    internal static Player? GetPlayerObject( int playerid )
    {
        return PlayerObjects.TryGetValue(playerid, out var player) ? (Player)player : null;
    }

    public static void UnregisterPlayerObject( int playerid )
    {
        if (PlayerObjects.TryGetValue(playerid, out var player))
        {
            var p = (Player)player;
            _ = SessionIdToPlayerObjects.TryRemove(p.SessionId, out var _);
            var steamId = p.UnauthorizedSteamID;
            if (steamId != 0)
            {
                // 仅当映射仍指向该玩家时移除,避免误删重连玩家的最新映射
                _ = ((ICollection<KeyValuePair<ulong, IPlayer>>)SteamIdToPlayerObjects).Remove(new(steamId, player));
            }
            p.Dispose();
            _ = PlayerObjects.TryRemove(playerid, out var _);
        }
        RebuildSnapshot();
    }

    public int PlayerCount => NativePlayerManager.GetPlayerCount();

    public int PlayerCap => NativePlayerManager.GetPlayerCap();

    public int MaxPlayers => _engineService.GlobalVars.MaxClients;

    public void ClearAllBlockedTransmitEntities()
    {
        NativePlayerManager.ClearAllBlockedTransmitEntity();
    }

    public IPlayer? GetPlayer( int playerid )
    {
        return PlayerObjects.TryGetValue(playerid, out var player) ? player : null;
    }

    public IPlayer? GetPlayerFromController( CBasePlayerController controller )
    {
        return controller.ToPlayer();
    }

    public IPlayer? GetPlayerFromPawn( CBasePlayerPawn pawn )
    {
        return pawn.ToPlayer();
    }

    public bool IsPlayerOnline( int playerid )
    {
        return PlayerObjects.ContainsKey(playerid);
    }

    public void SendMessage( MessageType kind, string message )
    {
        NativePlayerManager.SendMessage((int)kind, message, 5000);
    }

    public Task SendMessageAsync( MessageType kind, string message )
    {
        return SchedulerManager.QueueOrNow(() => SendMessage(kind, message));
    }

    public void ShouldBlockTransmitEntity( int entityid, bool shouldBlockTransmit )
    {
        NativePlayerManager.ShouldBlockTransmitEntity(entityid, shouldBlockTransmit);
    }

    public IEnumerable<IPlayer> GetAllPlayers()
    {
        return PlayerSnapshot;
    }

    public IEnumerable<IPlayer> GetAllValidPlayers()
    {
        var tick = GetCacheTick();
        var cached = _validPlayersCache;
        if (_validPlayersCacheTick == tick)
        {
            return cached;
        }

        var result = Collect(false, -1, false);
        _validPlayersCacheTick = tick;
        _validPlayersCache = result;
        return result;
    }

    public IEnumerable<IPlayer> FindTargettedPlayers( IPlayer player, string target, TargetSearchMode searchMode,
        StringComparison nameComparison = StringComparison.OrdinalIgnoreCase )
    {
        if (target == "@aim")
        {
            var pickerEntity = _entitySystemService.GetGameRules()?.FindPickerEntity<CCSPlayerPawn>(player.Controller);
            if (pickerEntity == null || !pickerEntity.IsValid || pickerEntity.DesignerName != "player")
                return [];

            var aimedPlayer = pickerEntity.ToPlayer();
            return aimedPlayer is { IsValid: true } && MatchesSearchMode(player, aimedPlayer, searchMode)
                && EventPublisher.InvokeOnFindTargettedPlayers(player, target, searchMode, aimedPlayer, true) ? [aimedPlayer] : [];
        }
        else if(target == "@me")
        {
            return player != null && player.IsValid && MatchesSearchMode(player, player, searchMode)
                && EventPublisher.InvokeOnFindTargettedPlayers(player, target, searchMode, player, true) ? [player] : [];
        }

        List<IPlayer> allPlayers = [];

        var players = GetAllValidPlayers();
        foreach (var targetPlayer in players)
        {
            if (searchMode.HasFlag(TargetSearchMode.NoMultipleTargets) && allPlayers.Count != 0)
                break;

            if (!MatchesSearchMode(player, targetPlayer, searchMode))
                continue;

            if (EventPublisher.InvokeOnFindTargettedPlayers(player, target, searchMode, targetPlayer, MatchesTarget(targetPlayer, target, nameComparison)))
                allPlayers.Add(targetPlayer);
        }

        return allPlayers;
    }

    private static bool MatchesTarget( IPlayer targetPlayer, string target, StringComparison nameComparison )
    {
        var pawn = targetPlayer.Pawn;
        return target switch {
            "@all" => true,
            "@bots" or "@!human" => targetPlayer.IsFakeClient,
            "@!bots" or "@human" => !targetPlayer.IsFakeClient,
            "@alive" => pawn?.LifeState == (byte)LifeState_t.LIFE_ALIVE,
            "@dead" => pawn?.LifeState == (byte)LifeState_t.LIFE_DEAD,
            "@ct" => pawn?.TeamNum == (int)Team.CT,
            "@t" => pawn?.TeamNum == (int)Team.T,
            "@spec" => pawn?.TeamNum == (int)Team.Spectator,
            _ when target.StartsWith('#') => int.TryParse(target[1..], out var id) && (targetPlayer.PlayerID == id || targetPlayer.UserID == id),
            _ => targetPlayer.Controller.PlayerName.Contains(target, nameComparison)
                || (new CSteamID(target) is var steamId && steamId.IsValid() && steamId.GetSteamID64() == targetPlayer.SteamID),
        };
    }

    private static bool MatchesSearchMode( IPlayer player, IPlayer targetPlayer, TargetSearchMode searchMode )
    {
        if (searchMode.HasFlag(TargetSearchMode.NoBots) && targetPlayer.IsFakeClient)
            return false;

        if (!searchMode.HasFlag(TargetSearchMode.IncludeSelf) && targetPlayer.PlayerID == player.PlayerID)
            return false;

        var targetPawn = targetPlayer.Pawn;
        if(targetPawn == null || !targetPawn.IsValid) return false;

        var targetLifeState = targetPawn.LifeState;
        if (searchMode.HasFlag(TargetSearchMode.Alive) && targetLifeState != (byte)LifeState_t.LIFE_ALIVE)
            return false;

        if (searchMode.HasFlag(TargetSearchMode.Dead) && targetLifeState != (byte)LifeState_t.LIFE_DEAD)
            return false;

        if(player != null)
        {
            var playerPawn = player.Pawn;

            if(playerPawn == null || !playerPawn.IsValid)
                return false;

            var targetTeam = targetPawn.TeamNum;
            var playerTeam = playerPawn.TeamNum;

            if (searchMode.HasFlag(TargetSearchMode.TeamOnly) && targetTeam != playerTeam)
                return false;

            if (searchMode.HasFlag(TargetSearchMode.OppositeTeamOnly) && targetTeam == playerTeam)
                return false;
        }

        return true;
    }

    private List<IPlayer> Collect( bool botsOnly, int team, bool aliveOnly )
    {
        var snapshot = PlayerSnapshot;
        var result = new List<IPlayer>(snapshot.Length);
        foreach (var p in snapshot)
        {
            // 快照里可能短暂存在刚被注销(disposed)的玩家,跳过以避免抛异常
            if (p is not Player player || player.IsDisposed) continue;
            if (!p.IsValid) continue;
            if (botsOnly && !p.IsFakeClient) continue;

            if (team != -1 || aliveOnly)
            {
                var pawn = p.Pawn;
                if (pawn == null) continue;
                if (team != -1 && pawn.TeamNum != team) continue;
                if (aliveOnly && pawn.LifeState != (byte)LifeState_t.LIFE_ALIVE) continue;
            }

            result.Add(p);
        }
        return result;
    }

    public IEnumerable<IPlayer> GetBots() => Collect(true, -1, false);

    public IEnumerable<IPlayer> GetAlive() => Collect(false, -1, true);

    public IEnumerable<IPlayer> GetCT() => Collect(false, (int)Team.CT, false);

    public IEnumerable<IPlayer> GetT() => Collect(false, (int)Team.T, false);

    public IEnumerable<IPlayer> GetSpectators() => Collect(false, (int)Team.Spectator, false);

    public IEnumerable<IPlayer> GetInTeam( Team team ) => Collect(false, (int)team, false);

    public IEnumerable<IPlayer> GetTAlive() => Collect(false, (int)Team.T, true);

    public IEnumerable<IPlayer> GetCTAlive() => Collect(false, (int)Team.CT, true);

    public void SendMessage( MessageType kind, string message, int htmlDuration = 5000 )
    {
        NativePlayerManager.SendMessage((int)kind, message, htmlDuration);
    }

    public Task SendMessageAsync( MessageType kind, string message, int htmlDuration = 5000 )
    {
        return SchedulerManager.QueueOrNow(() => SendMessage(kind, message, htmlDuration));
    }

    public void SendNotify( string message )
    {
        SendMessage(MessageType.Notify, message);
    }

    public Task SendNotifyAsync( string message )
    {
        return SendMessageAsync(MessageType.Notify, message);
    }

    public void SendConsole( string message )
    {
        SendMessage(MessageType.Console, message);
    }

    public Task SendConsoleAsync( string message )
    {
        return SendMessageAsync(MessageType.Console, message);
    }

    public void SendChat( string message )
    {
        SendMessage(MessageType.Chat, message);
    }

    public Task SendChatAsync( string message )
    {
        return SendMessageAsync(MessageType.Chat, message);
    }

    public void SendCenter( string message )
    {
        SendMessage(MessageType.Center, message);
    }

    public Task SendCenterAsync( string message )
    {
        return SendMessageAsync(MessageType.Center, message);
    }

    public void SendAlert( string message )
    {
        SendMessage(MessageType.Alert, message);
    }

    public Task SendAlertAsync( string message )
    {
        return SendMessageAsync(MessageType.Alert, message);
    }

    public void SendCenterHTML( string message, int duration = 5000 )
    {
        SendMessage(MessageType.CenterHTML, message, duration);
    }

    public Task SendCenterHTMLAsync( string message, int duration = 5000 )
    {
        return SendMessageAsync(MessageType.CenterHTML, message, duration);
    }

    public void SendChatEOT( string message )
    {
        SendMessage(MessageType.ChatEOT, message);
    }

    public Task SendChatEOTAsync( string message )
    {
        return SendMessageAsync(MessageType.ChatEOT, message);
    }

    public void SendMessage( MessageType kind, Func<IPlayer, ILocalizer, string> messageCallback )
    {
        var players = GetAllPlayers();
        foreach (var player in players)
        {
            var localizer = _translationService.GetPlayerLocalizer(player);
            player.SendMessage(kind, messageCallback(player, localizer));
        }
    }

    public void SendMessage( MessageType kind, Func<IPlayer, ILocalizer, string> messageCallback, int htmlDuration = 5000 )
    {
        var players = GetAllPlayers();
        foreach (var player in players)
        {
            var localizer = _translationService.GetPlayerLocalizer(player);
            player.SendMessage(kind, messageCallback(player, localizer), htmlDuration);
        }
    }

    public Task SendMessageAsync( MessageType kind, Func<IPlayer, ILocalizer, string> messageCallback )
    {
        return SchedulerManager.QueueOrNow(() => SendMessage(kind, messageCallback));
    }

    public Task SendMessageAsync( MessageType kind, Func<IPlayer, ILocalizer, string> messageCallback, int htmlDuration = 5000 )
    {
        return SchedulerManager.QueueOrNow(() => SendMessage(kind, messageCallback, htmlDuration));
    }

    public IPlayer? GetPlayerFromSteamId( ulong steamId, bool allowUnauthorized = true )
    {
        foreach (var p in GetAllPlayers())
        {
            if (allowUnauthorized)
            {
                if (p.SteamID == steamId || p.UnauthorizedSteamID == steamId) return p;
            }
            else if (p.SteamID == steamId && p.IsAuthorized)
            {
                return p;
            }
        }

        return null;
    }

    public bool IsSessionIdValid( ulong sessionId )
    {
        return SessionIdToPlayerObjects.ContainsKey(sessionId);
    }

    public IPlayer? GetPlayerFromSessionId( ulong sessionId )
    {
        return SessionIdToPlayerObjects.TryGetValue(sessionId, out var player) ? player : null;
    }
}
