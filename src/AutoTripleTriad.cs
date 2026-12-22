#nullable enable

using System.Collections;
using System.Collections.Frozen;
using System.Reflection;
using DailyRoutines.Extensions;
using DailyRoutines.Module.Abstractions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using OmenTools.Dalamud;
using OmenTools.Info.Game.Data;
using OmenTools.Interop.Game.AddonEvent;
using OmenTools.Interop.Game.Lumina;
using OmenTools.Threading;

namespace DailyRoutines.ModulesPublic;

internal unsafe class AutoTripleTriad : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "九宫幻卡自动化" :
                    "Auto Triple Triad",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "自动与 NPC 进行九宫幻卡连续对战。\n支持直到集齐未拥有卡牌后停止、完成指定次数后停止，以及自动读取胜率最高的卡组。\n※ 本模块仅作交互辅助，【必须】配合并加载外部插件 TriadBuddy 才能正常工作。" :
                          "Auto play Triple Triad matches continuously.\nSupports stopping after collecting all cards, reaching target count, and auto recommended deck.\n※ This is only an interaction helper. MUST load external plugin TriadBuddy to work.",
        Category            = ModuleCategory.System,
        Author              = ["nynpsu"],
        ReportURL           = "https://github.com/kyroli/DailyRoutines.LocalModules/issues",
        PluginsPrerequisite =
        [
            new(
                "TriadBuddy",
                () => IDalamudPluginInterface.Instance().IsPluginEnabled("TriadBuddy") ||
                      AppDomain.CurrentDomain.GetAssemblies().Any(static a => a.GetName().Name == "TriadBuddy"),
                "TriadBuddy"
            )
        ]
    };

    public override string ModuleName => nameof(AutoTripleTriad);

    private static readonly string[] TriadAddonNames =
    [
        "TripleTriadRequest",
        "TripleTriadSelDeck",
        "TripleTriad",
        "TripleTriadResult"
    ];

    private readonly TriadBuddyBridge    triadBuddy    = new();
    private readonly Throttler<string>   throttler     = new();
    private readonly List<DropCardEntry> npcDropsCache = [];
    private readonly List<ushort>        rewardCardBuf = [];

    private FrozenDictionary<ushort, uint>? cardToItemMap;
    private Config                          config = null!;
    private bool    isChinese;
    private bool    isUpdateRegistered;
    private bool    isInMatch;
    private bool    isResultShown;
    private bool    wasPrepOpen;
    private bool    wasAnyTriadUIOpen;
    private bool    isExitingFromCompletion;
    private int     matchCount;
    private int     cachedNPCID = -1;
    private long    resultShowTime;
    private long    moveAvailableTime;
    private long    lastPrepCloseTime;
    private long    lastAnyTriadUIOpenTime;

    #region Lifecycle

    protected override void Init()
    {
        config    = Config.Load(this) ?? new();
        isChinese = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;
        triadBuddy.Reset();

        // 防止上次异常退出导致运行态自动对战开关残留在配置中
        if (config.EnableTripleTriad)
        {
            config.EnableTripleTriad = false;
            config.Save(this);
        }

        IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostSetup, TriadAddonNames, OnTriadPostSetup);

        if (IsAnyTriadUIOpen())
        {
            lastAnyTriadUIOpenTime = Environment.TickCount64;
            SetUpdateActive(true);
        }
    }

    protected override void Uninit()
    {
        SetUpdateActive(false);
        IAddonLifecycle.Instance().UnregisterListener(OnTriadPostSetup);

        if (wasAnyTriadUIOpen)
            ToggleOverlayConfig(false);

        if (config is { EnableTripleTriad: true })
        {
            config.EnableTripleTriad = false;
            config.Save(this);
        }

        isInMatch               = false;
        isResultShown           = false;
        wasPrepOpen             = false;
        wasAnyTriadUIOpen       = false;
        isExitingFromCompletion = false;
        matchCount              = 0;
        cachedNPCID             = -1;
        resultShowTime          = 0;
        moveAvailableTime       = 0;
        lastPrepCloseTime       = 0;
        lastAnyTriadUIOpenTime  = 0;

        throttler.Clear();
        npcDropsCache.Clear();
        rewardCardBuf.Clear();
        cardToItemMap = null;
        triadBuddy.Reset();
    }

    private void SetUpdateActive(bool active)
    {
        if (isUpdateRegistered == active)
            return;

        if (active)
            FrameworkManager.Instance().Reg(OnUpdate, UPDATE_THROTTLE_MS);
        else
            FrameworkManager.Instance().Unreg(OnUpdate);

        isUpdateRegistered = active;
    }

    #endregion

    #region UI

    protected override void ConfigUI()
    {
        if (config.EnableTripleTriad)
        {
            if (ImGui.Button(isChinese ? "停止自动打牌" : "Stop Auto Play"))
            {
                config.EnableTripleTriad = false;
                config.Save(this);
            }

            ImGui.Spacing();
            ImGui.Text(
                isChinese ?
                    $"状态：自动打牌中 (已战 {matchCount} 场)" :
                    $"Status: Auto Playing (Matches played: {matchCount})"
            );
        }
        else
        {
            ImGui.Text(
                isChinese ?
                    "提示：请点击游戏原生的【挑战】按钮开始自动对战。" :
                    "Hint: Please click the in-game [Challenge] button to start auto-farming."
            );
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (ImGui.Checkbox(
                isChinese ? "直到集齐该 NPC 所有未拥有卡牌后停止" : "Stop when all unowned cards from this NPC are collected",
                ref config.PlayUntilAllUnownedCardsDrop))
        {
            if (config.PlayUntilAllUnownedCardsDrop)
                config.PlayXTimes = false;

            config.Save(this);
        }

        if (ImGui.Checkbox(isChinese ? "挑战指定次数" : "Play a specific number of times", ref config.PlayXTimes))
        {
            if (config.PlayXTimes)
                config.PlayUntilAllUnownedCardsDrop = false;

            config.Save(this);
        }

        if (config.PlayXTimes)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(100f * GlobalUIScale);
                ImGui.InputInt(isChinese ? "目标挑战次数" : "Target match count", ref config.TimesToPlay);
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    if (config.TimesToPlay < 1)
                        config.TimesToPlay = 1;

                    config.Save(this);
                }
            }
        }

        if (ImGui.Checkbox(isChinese ? "自动选用胜率最高卡组" : "Automatically use recommended deck", ref config.UseRecommendedDeck))
            config.Save(this);

        if (!config.UseRecommendedDeck)
        {
            using (ImRaii.PushIndent())
            {
                ImGui.SetNextItemWidth(100f * GlobalUIScale);
                ImGui.InputInt(isChinese ? "手动指定卡组编号 (1-10)" : "Manually select deck number (1-10)", ref config.SelectedDeck);
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    config.SelectedDeck = Math.Clamp(config.SelectedDeck, 1, 10);
                    config.Save(this);
                }
            }
        }

        if (wasAnyTriadUIOpen && npcDropsCache.Count > 0)
        {
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();
            ImGui.Text(isChinese ? "卡牌掉落列表：" : "Card Drop List:");

            using (ImRaii.PushIndent())
            {
                for (var i = 0; i < npcDropsCache.Count; i++)
                {
                    var drop   = npcDropsCache[i];
                    var symbol = IsCardOwned(drop.CardID) ? "[√]" : "[  ]";
                    ImGui.Text($"{symbol} {drop.Name}");
                }
            }
        }
    }

    #endregion

    #region Automation Loop

    private void OnTriadPostSetup
    (
        AddonEvent type,
        AddonArgs  args
    )
    {
        // PostSetup 阶段窗口尚未显示，先刷新活跃时间戳以覆盖等待 Show 的缓冲期
        lastAnyTriadUIOpenTime = Environment.TickCount64;
        SetUpdateActive(true);
    }

    private void OnUpdate(IFramework framework)
    {
        var prepAddon    = Addons.TripleTriadRequest;
        var selDeckAddon = Addons.TripleTriadSelDeck;
        var gameAddon    = Addons.TripleTriad;
        var resultAddon  = Addons.TripleTriadResult;

        var isPrepOpen       = prepAddon    != null && prepAddon->IsVisible;
        var isSelDeckOpen    = selDeckAddon != null && selDeckAddon->IsVisible;
        var isGameOpen       = gameAddon    != null && gameAddon->IsVisible;
        var isResultOpen     = resultAddon  != null && resultAddon->IsVisible;
        var isAnyTriadUIOpen = isPrepOpen || isSelDeckOpen || isGameOpen || isResultOpen;

        var now = Environment.TickCount64;

        if (isAnyTriadUIOpen)
        {
            lastAnyTriadUIOpenTime = now;
            if (!wasAnyTriadUIOpen)
            {
                ToggleOverlayConfig(true);
                wasAnyTriadUIOpen = true;
            }

            if (isPrepOpen && throttler.Throttle("NPCCheck", NPC_CHECK_INTERVAL_MS))
                UpdateNPCDropsCacheIfChanged();
        }
        else if (now - lastAnyTriadUIOpenTime > UI_IDLE_GRACE_MS)
        {
            if (wasAnyTriadUIOpen)
            {
                npcDropsCache.Clear();
                cachedNPCID = -1;
                ToggleOverlayConfig(false);
                wasAnyTriadUIOpen = false;
            }

            if (config.EnableTripleTriad)
            {
                config.EnableTripleTriad = false;
                config.Save(this);
            }

            isInMatch               = false;
            isResultShown           = false;
            wasPrepOpen             = false;
            isExitingFromCompletion = false;
            moveAvailableTime       = 0;
            lastPrepCloseTime       = 0;

            SetUpdateActive(false);
            return;
        }

        if (wasPrepOpen && !isPrepOpen)
            lastPrepCloseTime = now;

        wasPrepOpen = isPrepOpen;

        if (lastPrepCloseTime > 0 && now - lastPrepCloseTime < UI_IDLE_GRACE_MS && isSelDeckOpen && !config.EnableTripleTriad)
        {
            if (triadBuddy.TryInitialize())
            {
                config.EnableTripleTriad = true;
                matchCount               = 0;
                config.Save(this);
            }

            lastPrepCloseTime = 0;
        }

        if (isExitingFromCompletion && isPrepOpen && throttler.Throttle("ExitPrep", EXIT_PREP_THROTTLE_MS))
        {
            prepAddon->Callback(-1);
            isExitingFromCompletion = false;
        }

        if (!config.EnableTripleTriad || GameState.IsInPVPArea)
            return;

        isInMatch = isGameOpen;

        if (isInMatch)
        {
            ProcessAutoPlay();
        }
        else
        {
            ProcessSelectString();
            ProcessRequest();
            ProcessSelDeck();
        }

        ProcessTripleTriadResult();
    }

    private static bool IsAnyTriadUIOpen()
    {
        var prepAddon    = Addons.TripleTriadRequest;
        var selDeckAddon = Addons.TripleTriadSelDeck;
        var gameAddon    = Addons.TripleTriad;
        var resultAddon  = Addons.TripleTriadResult;

        return (prepAddon    != null && prepAddon->IsVisible)    ||
               (selDeckAddon != null && selDeckAddon->IsVisible) ||
               (gameAddon    != null && gameAddon->IsVisible)    ||
               (resultAddon  != null && resultAddon->IsVisible);
    }

    private void ProcessSelectString()
    {
        var addon = Addons.SelectString;
        if (!addon->IsAddonAndNodesReady() || !throttler.Throttle("SelectString", ACTION_THROTTLE_MS))
            return;

        if (config.PlayXTimes && matchCount >= config.TimesToPlay)
        {
            config.EnableTripleTriad = false;
            config.Save(this);
            IChatGui.Instance().Print(
                isChinese ?
                    "已完成设定的游玩次数，自动停止九宫幻卡自动对战。" :
                    "Target match count reached, auto play stopped."
            );

            var selectString = (AddonSelectString*)addon;
            var exitIndex    = selectString->PopupMenu.PopupMenu.EntryCount - 1;
            if (exitIndex >= 0)
                AddonSelectStringEvent.Select(exitIndex);

            return;
        }

        AddonSelectStringEvent.Select(0);
    }

    private void ProcessTripleTriadResult()
    {
        var addonResult = Addons.TripleTriadResult;
        if (!addonResult->IsAddonAndNodesReady())
        {
            isResultShown = false;
            return;
        }

        var now = Environment.TickCount64;
        if (!isResultShown)
        {
            isResultShown  = true;
            resultShowTime = now;
            if (config.EnableTripleTriad)
                matchCount++;
        }

        if (now - resultShowTime < RESULT_ANIMATION_WAIT_MS || !throttler.Throttle("ResultAction", ACTION_THROTTLE_MS))
            return;

        var shouldStop = false;

        if (config.PlayUntilAllUnownedCardsDrop && triadBuddy.TryInitialize())
        {
            try
            {
                var npcID = triadBuddy.TryGetCurrentOrLastNPCID(out var resolvedID) ? resolvedID : cachedNPCID;
                if (npcID >= 0 && triadBuddy.TryGetNPCRewardCards(npcID, rewardCardBuf) && rewardCardBuf.Count > 0)
                {
                    var allCardsOwned = true;
                    for (var i = 0; i < rewardCardBuf.Count; i++)
                    {
                        if (!IsCardOwned(rewardCardBuf[i]))
                        {
                            allCardsOwned = false;
                            break;
                        }
                    }

                    if (allCardsOwned)
                    {
                        IChatGui.Instance().Print(
                            isChinese ?
                                "该 NPC 的所有卡牌已集齐，自动停止九宫幻卡自动对战。" :
                                "All unowned cards from this NPC collected, auto play stopped."
                        );
                        shouldStop = true;
                    }
                }
            }
            catch (Exception ex)
            {
                IChatGui.Instance().PrintError(isChinese ? $"检查全收集状态失败: {ex.Message}" : $"Failed to check collection status: {ex.Message}");
                DLog.Error("AutoTripleTriad: 检查全收集状态失败", ex);
            }
        }
        else if (config.PlayXTimes && matchCount >= config.TimesToPlay)
        {
            IChatGui.Instance().Print(
                isChinese ?
                    "已完成设定的游玩次数，自动停止九宫幻卡自动对战。" :
                    "Target match count reached, auto play stopped."
            );
            shouldStop = true;
        }

        if (shouldStop)
        {
            config.EnableTripleTriad = false;
            isExitingFromCompletion  = true;
            config.Save(this);
            addonResult->Callback(0, 0u);
            addonResult->Close(true);
        }
        else
        {
            addonResult->Callback(0, 1u);
        }
    }

    private void UpdateNPCDropsCacheIfChanged()
    {
        if (!triadBuddy.TryInitialize())
            return;

        try
        {
            if (!triadBuddy.TryGetPreGameNPCID(out var npcID))
                return;

            if (npcID == cachedNPCID)
                return;

            npcDropsCache.Clear();
            cachedNPCID = npcID;

            if (!triadBuddy.TryGetNPCRewardCards(npcID, rewardCardBuf))
                return;

            for (var i = 0; i < rewardCardBuf.Count; i++)
            {
                var cardID   = rewardCardBuf[i];
                var cardName = $"Card #{cardID}";
                if (LuminaGetter.TryGetRow<TripleTriadCard>(cardID, out var row))
                {
                    var tempName = row.Name.ToString();
                    if (!string.IsNullOrEmpty(tempName))
                        cardName = tempName;
                }

                npcDropsCache.Add(new(cardName, cardID));
            }
        }
        catch (Exception ex)
        {
            IChatGui.Instance().PrintError(isChinese ? $"获取NPC卡牌掉落失败: {ex.Message}" : $"Failed to get NPC card drops: {ex.Message}");
            DLog.Error("AutoTripleTriad: 获取NPC卡牌掉落失败", ex);
        }
    }

    private void ProcessAutoPlay()
    {
        if (!triadBuddy.TryInitialize())
            return;

        try
        {
            if (!triadBuddy.TryReadSolverMove(out var hasErrors, out var status, out var hasMove, out var move, out var pos))
                return;

            if (hasErrors)
            {
                if (throttler.Throttle("ErrorLog", ERROR_LOG_THROTTLE_MS))
                {
                    IChatGui.Instance().Print(
                        isChinese ?
                            $"九宫幻卡出牌受阻，外部解析器反馈状态: {status}" :
                            $"Auto play blocked, external solver status: {status}"
                    );
                }

                return;
            }

            if (!hasMove)
            {
                moveAvailableTime = 0;
                return;
            }

            var addon = (AddonTripleTriad*)Addons.TripleTriad;
            if (addon == null)
                return;

            // AtkValues[23] == 1 表示我方回合，仅在可落子状态出牌
            var turnState = addon->TurnState;
            var unit      = &addon->AtkUnitBase;
            var canAct = turnState == TurnState.MaskedMove ||
                         (turnState == TurnState.NormalMove &&
                          unit->AtkValuesCount > PLAYER_TURN_ATK_VALUE_INDEX &&
                          unit->AtkValues[PLAYER_TURN_ATK_VALUE_INDEX] is { Type: AtkValueType.Int, Int: 1 });
            if (!canAct)
                return;

            // 短暂等待高亮与翻面动画后再落子
            var now = Environment.TickCount64;
            if (moveAvailableTime == 0)
                moveAvailableTime = now;
            if (now - moveAvailableTime < MOVE_PLACEMENT_GRACE_MS)
                return;

            addon->AtkUnitBase.Callback(14, (uint)pos + ((uint)move << 16));
            addon->AtkUnitBase.Update(0);
            addon->TurnState  = TurnState.Waiting;
            moveAvailableTime = 0;
        }
        catch (Exception ex)
        {
            IChatGui.Instance().PrintError(isChinese ? $"自动出牌反射调用失败: {ex.Message}" : $"Failed to invoke external solver: {ex.Message}");
            DLog.Error("AutoTripleTriad: 自动出牌反射调用失败", ex);
            config.EnableTripleTriad = false;
            config.Save(this);
        }
    }

    private void ProcessRequest()
    {
        var addon = Addons.TripleTriadRequest;
        if (addon->IsAddonAndNodesReady() && throttler.Throttle("RequestChallenge", ACTION_THROTTLE_MS))
            addon->Callback(0);
    }

    private void ProcessSelDeck()
    {
        var addon = Addons.TripleTriadSelDeck;
        if (!addon->IsAddonAndNodesReady() || !throttler.Throttle("SelDeck", ACTION_THROTTLE_MS))
            return;

        var targetDeck = config.SelectedDeck - 1;

        if (config.UseRecommendedDeck && triadBuddy.TryInitialize())
        {
            try
            {
                if (triadBuddy.TryReadRecommendedDeck(out var isReady, out var bestID))
                {
                    if (!isReady)
                        return;

                    if (bestID != -1)
                        targetDeck = bestID;
                }
            }
            catch (Exception ex)
            {
                IChatGui.Instance().PrintError(isChinese ? $"读取推荐卡组失败: {ex.Message}" : $"Failed to read recommended deck: {ex.Message}");
                DLog.Error("AutoTripleTriad: 读取推荐卡组失败", ex);
            }
        }

        addon->Callback(targetDeck);
    }

    #endregion

    #region Card Ownership & Helpers

    private bool IsCardOwned(ushort cardID)
    {
        if (cardID == 0)
            return false;

        try
        {
            var uiState = UIState.Instance();
            if (uiState != null && uiState->IsTripleTriadCardUnlocked(cardID))
                return true;
        }
        catch (Exception ex)
        {
            DLog.Error($"AutoTripleTriad: 手册卡牌解锁检查失败 cardID={cardID}", ex);
        }

        try
        {
            var map = GetOrBuildCardToItemMap();
            if (map.TryGetValue(cardID, out var itemID) && LocalPlayerState.GetItemCount(itemID) > 0)
                return true;
        }
        catch (Exception ex)
        {
            DLog.Error($"AutoTripleTriad: 背包卡牌检查失败 cardID={cardID}", ex);
        }

        return false;
    }

    private FrozenDictionary<ushort, uint> GetOrBuildCardToItemMap()
    {
        if (cardToItemMap != null)
            return cardToItemMap;

        var itemSheet = LuminaGetter.Get<Item>();
        if (itemSheet == null)
            return FrozenDictionary<ushort, uint>.Empty;

        var map = new Dictionary<ushort, uint>(512);
        foreach (var itemRow in itemSheet)
        {
            if (itemRow.ItemUICategory.RowId != TRIPLE_TRIAD_CARD_UI_CATEGORY)
                continue;

            var cardRowID = itemRow.AdditionalData.RowId;
            if (cardRowID is > 0 and <= ushort.MaxValue)
                map[(ushort)cardRowID] = itemRow.RowId;
        }

        var frozen = map.ToFrozenDictionary();
        if (frozen.Count > 0)
            cardToItemMap = frozen;

        DLog.Debug($"AutoTripleTriad: 卡牌物品映射初始化完成，加载 {frozen.Count} 项");
        return frozen;
    }

    #endregion

    #region TriadBuddy Reflection Bridge

    private sealed class TriadBuddyBridge
    {
        private const BindingFlags INSTANCE_FLAGS = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.IgnoreCase;
        private const BindingFlags STATIC_FLAGS   = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static   | BindingFlags.IgnoreCase;

        private bool isInitialized;

        private FieldInfo?    solverGameStaticField;
        private FieldInfo?    solverPreGameDecksStaticField;
        private FieldInfo?    solverGameCurrentNPCField;
        private FieldInfo?    solverGameLastGameNPCField;
        private PropertyInfo? solverGameHasErrorsProp;
        private FieldInfo?    solverGameStatusField;
        private FieldInfo?    solverGameHasMoveField;
        private FieldInfo?    solverGameMoveCardIdxField;
        private FieldInfo?    solverGameMoveBoardIdxField;
        private FieldInfo?    solverPreGameNPCField;
        private PropertyInfo? solverPreGameProgressProp;
        private FieldInfo?    solverPreGameBestIDField;
        private MethodInfo?   gameNPCDBGetMethod;
        private FieldInfo?    gameNPCDBMapNPCsField;
        private FieldInfo?    triadNPCIDField;
        private FieldInfo?    gameNPCInfoRewardCardsField;

        public void Reset()
        {
            isInitialized                 = false;
            solverGameStaticField         = null;
            solverPreGameDecksStaticField = null;
            solverGameCurrentNPCField     = null;
            solverGameLastGameNPCField    = null;
            solverGameHasErrorsProp       = null;
            solverGameStatusField         = null;
            solverGameHasMoveField        = null;
            solverGameMoveCardIdxField    = null;
            solverGameMoveBoardIdxField   = null;
            solverPreGameNPCField         = null;
            solverPreGameProgressProp     = null;
            solverPreGameBestIDField      = null;
            gameNPCDBGetMethod            = null;
            gameNPCDBMapNPCsField         = null;
            triadNPCIDField               = null;
            gameNPCInfoRewardCardsField   = null;
        }

        public bool TryInitialize()
        {
            if (isInitialized)
                return true;

            try
            {
                var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(static a => a.GetName().Name == "TriadBuddy");
                if (assembly == null)
                    return false;

                var solverUtilsType        = assembly.GetType("TriadBuddyPlugin.SolverUtils");
                var solverGameType         = assembly.GetType("TriadBuddyPlugin.SolverGame");
                var solverPreGameDecksType = assembly.GetType("TriadBuddyPlugin.SolverPreGameDecks");
                var gameNPCDBType          = assembly.GetType("TriadBuddyPlugin.GameNpcDB");
                var gameNPCInfoType        = assembly.GetType("TriadBuddyPlugin.GameNpcInfo");
                var triadNPCType           = assembly.GetType("FFTriadBuddy.TriadNpc");

                if (solverUtilsType        == null ||
                    solverGameType         == null ||
                    solverPreGameDecksType == null ||
                    gameNPCDBType          == null ||
                    gameNPCInfoType        == null ||
                    triadNPCType           == null)
                {
                    return false;
                }

                solverGameStaticField         = solverUtilsType.GetField("solverGame", BindingFlags.Public | BindingFlags.Static);
                solverPreGameDecksStaticField = solverUtilsType.GetField("solverPreGameDecks", BindingFlags.Public | BindingFlags.Static);

                solverGameCurrentNPCField   = solverGameType.GetField("currentNpc", INSTANCE_FLAGS);
                solverGameLastGameNPCField  = solverGameType.GetField("lastGameNpc", INSTANCE_FLAGS);
                solverGameHasErrorsProp     = solverGameType.GetProperty("HasErrors", INSTANCE_FLAGS);
                solverGameStatusField       = solverGameType.GetField("status", INSTANCE_FLAGS);
                solverGameHasMoveField      = solverGameType.GetField("hasMove", INSTANCE_FLAGS);
                solverGameMoveCardIdxField  = solverGameType.GetField("moveCardIdx", INSTANCE_FLAGS);
                solverGameMoveBoardIdxField = solverGameType.GetField("moveBoardIdx", INSTANCE_FLAGS);

                solverPreGameNPCField     = solverPreGameDecksType.GetField("preGameNpc", INSTANCE_FLAGS);
                solverPreGameProgressProp = solverPreGameDecksType.GetProperty("preGameProgress", INSTANCE_FLAGS);
                solverPreGameBestIDField  = solverPreGameDecksType.GetField("preGameBestId", INSTANCE_FLAGS);

                gameNPCDBGetMethod          = gameNPCDBType.GetMethod("Get", STATIC_FLAGS);
                gameNPCDBMapNPCsField       = gameNPCDBType.GetField("mapNpcs", INSTANCE_FLAGS);
                triadNPCIDField             = triadNPCType.GetField("Id", INSTANCE_FLAGS);
                gameNPCInfoRewardCardsField = gameNPCInfoType.GetField("rewardCards", INSTANCE_FLAGS);

                if (solverGameStaticField         == null ||
                    solverPreGameDecksStaticField == null ||
                    solverGameCurrentNPCField     == null ||
                    solverGameHasErrorsProp       == null ||
                    solverGameHasMoveField        == null ||
                    solverGameMoveCardIdxField    == null ||
                    solverGameMoveBoardIdxField   == null ||
                    solverPreGameNPCField         == null ||
                    solverPreGameProgressProp     == null ||
                    solverPreGameBestIDField      == null ||
                    gameNPCDBGetMethod            == null ||
                    gameNPCDBMapNPCsField         == null ||
                    triadNPCIDField               == null ||
                    gameNPCInfoRewardCardsField   == null)
                {
                    return false;
                }

                isInitialized = true;
                return true;
            }
            catch (Exception ex)
            {
                DLog.Warning($"AutoTripleTriad: 反射初始化异常: {ex.Message}");
                return false;
            }
        }

        public bool TryGetPreGameNPCID(out int npcID)
        {
            npcID = -1;
            if (!isInitialized)
                return false;

            var preGameDecks = solverPreGameDecksStaticField!.GetValue(null);
            if (preGameDecks == null)
                return false;

            var currentNPC = solverPreGameNPCField!.GetValue(preGameDecks);
            if (currentNPC == null || triadNPCIDField!.GetValue(currentNPC) is not int id)
                return false;

            npcID = id;
            return true;
        }

        public bool TryGetCurrentOrLastNPCID(out int npcID)
        {
            npcID = -1;
            if (!isInitialized)
                return false;

            var solverGame = solverGameStaticField!.GetValue(null);
            if (solverGame == null)
                return false;

            var targetNPC = solverGameCurrentNPCField!.GetValue(solverGame) ??
                            solverGameLastGameNPCField?.GetValue(solverGame);
            if (targetNPC == null || triadNPCIDField!.GetValue(targetNPC) is not int id)
                return false;

            npcID = id;
            return true;
        }

        public bool TryGetNPCRewardCards
        (
            int          npcID,
            List<ushort> output
        )
        {
            output.Clear();
            if (!isInitialized || npcID < 0)
                return false;

            var npcDBInstance = gameNPCDBGetMethod!.Invoke(null, null);
            if (npcDBInstance == null)
                return false;

            if (gameNPCDBMapNPCsField!.GetValue(npcDBInstance) is not IDictionary dict || !dict.Contains(npcID))
                return false;

            var npcInfo = dict[npcID];
            if (npcInfo == null || gameNPCInfoRewardCardsField!.GetValue(npcInfo) is not IEnumerable rewardCards)
                return false;

            foreach (var rawCardID in rewardCards)
            {
                if (rawCardID is int cardID and > 0 and <= ushort.MaxValue)
                    output.Add((ushort)cardID);
            }

            return true;
        }

        public bool TryReadSolverMove
        (
            out bool    hasErrors,
            out object? status,
            out bool    hasMove,
            out int     cardIndex,
            out int     boardIndex
        )
        {
            hasErrors  = false;
            status     = null;
            hasMove    = false;
            cardIndex  = 0;
            boardIndex = 0;

            if (!isInitialized)
                return false;

            var solverGame = solverGameStaticField!.GetValue(null);
            if (solverGame == null)
                return false;

            hasErrors = solverGameHasErrorsProp!.GetValue(solverGame) is true;
            if (hasErrors)
            {
                status = solverGameStatusField?.GetValue(solverGame);
                return true;
            }

            hasMove = solverGameHasMoveField!.GetValue(solverGame) is true;
            if (!hasMove)
                return true;

            if (solverGameMoveCardIdxField!.GetValue(solverGame) is not int c ||
                solverGameMoveBoardIdxField!.GetValue(solverGame) is not int b)
            {
                return false;
            }

            cardIndex  = c;
            boardIndex = b;
            return true;
        }

        public bool TryReadRecommendedDeck
        (
            out bool isReady,
            out int  bestDeckID
        )
        {
            isReady    = false;
            bestDeckID = -1;

            if (!isInitialized)
                return false;

            var preGameDecks = solverPreGameDecksStaticField!.GetValue(null);
            if (preGameDecks == null)
                return false;

            if (solverPreGameProgressProp!.GetValue(preGameDecks) is not float progress)
                return false;

            isReady = progress >= 1.0f;
            if (isReady)
            {
                if (solverPreGameBestIDField!.GetValue(preGameDecks) is not int id)
                    return false;

                bestDeckID = id;
            }

            return true;
        }
    }

    #endregion

    #region Types & Constants

    private class Config : ModuleConfig
    {
        public bool EnableTripleTriad;
        public bool PlayUntilAllUnownedCardsDrop;
        public bool PlayXTimes;
        public int  TimesToPlay        = 1;
        public bool UseRecommendedDeck = true;
        public int  SelectedDeck       = 1;
    }

    private readonly record struct DropCardEntry(string Name, ushort CardID);

    private const uint UPDATE_THROTTLE_MS            = 30;
    private const int  NPC_CHECK_INTERVAL_MS         = 500;
    private const int  EXIT_PREP_THROTTLE_MS         = 500;
    private const int  ACTION_THROTTLE_MS            = 1_000;
    private const int  ERROR_LOG_THROTTLE_MS         = 5_000;
    private const long UI_IDLE_GRACE_MS              = 3_000;
    private const long RESULT_ANIMATION_WAIT_MS      = 1_800;
    private const int  PLAYER_TURN_ATK_VALUE_INDEX   = 23;
    private const long MOVE_PLACEMENT_GRACE_MS       = 150;
    private const uint TRIPLE_TRIAD_CARD_UI_CATEGORY = 86;

    #endregion
}
