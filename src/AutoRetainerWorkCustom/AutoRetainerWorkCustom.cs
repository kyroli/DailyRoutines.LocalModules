#nullable enable

using System.Text;
using AddonToolkit.BaseTypes;
using AddonToolkit.Classes;
using AddonToolkit.Enums;
using AddonToolkit.Nodes;
using DailyRoutines.Module.Abstractions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using DailyRoutines.Extensions;
using DailyRoutines.Internal;
using DailyRoutines.Manager;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using OmenTools.Info.Game.Data;
using OmenTools.Interop.Game.Lumina;
using OmenTools.Threading;
using Action = System.Action;

namespace DailyRoutines.ModulesPublic;

public unsafe partial class AutoRetainerWorkCustom : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "自动雇员作业(改)" :
                    "Auto Retainer Work (Custom)",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "基于官方同名模块修改，自动收取并重新派遣雇员。\n※ 增加了与雇员交互期间会自动开启“跳过对话”模块的功能。\n※ 增加了自动改价时的异常低价跳过保护，防止因个例错价导致改价异常。" :
                          "Automatically collects and dispatches retainers.\n※ Added auto 'Skip Dialogue' when interacting with retainers.\n※ Added fallback protection for abnormal low prices when auto adjusting market price.",
        Category  = ModuleCategory.Interface,
        Author    = ["AtmoOmen", "nynpsu"],
        ReportURL = "https://github.com/kyroli/DailyRoutines.LocalModules/issues",
        ModulesPrerequisite =
        [
            "AutoTalkSkip",
            "AutoRefreshMarketSearchResult",
            "BetterMarketBoard"
        ]
    };

    public override string ModuleName => nameof(AutoRetainerWorkCustom);

    private          Config            config            = null!;
    private readonly Throttler<string> retainerThrottler = new();
    private readonly HashSet<ulong>    playerRetainers   = [];

    private DRAutoRetainerWork? addon;

    private RetainerWorkerBase[] workers = null!;

    private static          bool   isTalkSkipAutoEnabled;
    private static readonly object talkSkipLock = new();

    protected override void Init()
    {
        workers =
        [
            new CollectWorker(this),
            new EntrustDupsWorker(this),
            new GilsShareWorker(this),
            new GilsWithdrawWorker(this),
            new RefreshWorker(this),
            new TownDispatchWorker(this),
            new PriceAdjustWorker(this)
        ];

        config = Config.Load(this) ?? new();

        foreach (var worker in workers)
            worker.Init();

        addon ??= new(this)
        {
            InternalName       = "DRAutoRetainerWorkCustom",
            Title              = Info.Title,
            Size               = new(260f, 320f),
            NavigationWrapMode = NavigationWrapMode.Vertical
        };

        ICondition.Instance().ConditionChange    += OnConditionChanged;
        GameState.Instance().Logout              += OnLogout;
        IClientState.Instance().TerritoryChanged += OnTerritoryChanged;

        if (ICondition.Instance()[ConditionFlag.OccupiedSummoningBell])
            EnableTalkSkipIfDisabled();
    }

    protected override void Uninit()
    {
        addon?.Dispose();
        addon = null;

        foreach (var worker in workers)
            worker.Uninit();

        ICondition.Instance().ConditionChange    -= OnConditionChanged;
        GameState.Instance().Logout              -= OnLogout;
        IClientState.Instance().TerritoryChanged -= OnTerritoryChanged;

        DisableTalkSkipIfAutoEnabled();
    }

    #region 模块界面

    protected override void ConfigUI()
    {
        foreach (var worker in workers)
        {
            if (!worker.DrawConfigCondition()) continue;

            worker.DrawConfig();

            ImGui.NewLine();
        }
    }

    #endregion

    #region 自动跳过对话联动

    private static void OnConditionChanged
    (
        ConditionFlag flag,
        bool          value
    )
    {
        if (flag == ConditionFlag.OccupiedSummoningBell)
        {
            if (value) EnableTalkSkipIfDisabled();
            else DisableTalkSkipIfAutoEnabled();
        }
        else if ((flag == ConditionFlag.BoundByDuty || flag == ConditionFlag.BetweenAreas) && value)
            DisableTalkSkipIfAutoEnabled();
    }

    private static void OnLogout() => DisableTalkSkipIfAutoEnabled();

    private static void OnTerritoryChanged(uint territoryType) => DisableTalkSkipIfAutoEnabled();

    private static void EnableTalkSkipIfDisabled()
    {
        lock (talkSkipLock)
        {
            if (isTalkSkipAutoEnabled) return;

            if (ModuleManager.Instance().GetModuleByName("AutoTalkSkip") is { } module &&
                !(ModuleManager.Instance().IsModuleEnabled("AutoTalkSkip") ?? false))
            {
                isTalkSkipAutoEnabled = true;
                module.LoadAsync(false).ContinueWith(_ =>
                {
                    lock (talkSkipLock)
                    {
                        if (!isTalkSkipAutoEnabled)
                            module.UnloadAsync(false);
                    }
                });
            }
        }
    }

    private static void DisableTalkSkipIfAutoEnabled()
    {
        lock (talkSkipLock)
        {
            if (!isTalkSkipAutoEnabled) return;
            isTalkSkipAutoEnabled = false;

            if (ModuleManager.Instance().GetModuleByName("AutoTalkSkip") is { } module &&
                (ModuleManager.Instance().IsModuleEnabled("AutoTalkSkip") ?? false))
                module.UnloadAsync(false);
        }
    }

    #endregion

    private static string GetAbortConditionName
    (
        AbortCondition condition
    )
    {
        if (Enum.IsDefined(condition))
            return GetLoc(condition);

        var builder = new StringBuilder();

        foreach (var flag in AbortConditions)
        {
            if (flag == AbortCondition.无 || (condition & flag) != flag) continue;

            if (builder.Length > 0)
                builder.Append(" / ");

            builder.Append(GetLoc(flag));
        }

        return builder.ToString();
    }

    #region 单独操作

    /// <summary>
    ///     打开指定索引对应的雇员
    /// </summary>
    private bool EnterRetainer
    (
        uint index
    )
    {
        if (!retainerThrottler.Throttle("EnterRetainer", 100)) return false;

        if (!RetainerList->IsAddonAndNodesReady()) return false;

        RetainerList->Callback(2, (int)index, 0, 0);
        return true;
    }

    /// <summary>
    ///     离开雇员界面
    /// </summary>
    private static bool LeaveRetainer()
    {
        // 如果存在
        if (SelectYesno->IsAddonAndNodesReady())
        {
            SelectYesno->Callback(0);
            return false;
        }

        if (SelectString->IsAddonAndNodesReady())
        {
            SelectString->Callback(-1);
            return false;
        }

        return RetainerList->IsAddonAndNodesReady();
    }

    /// <summary>
    ///     根据条件获取符合要求的雇员数量
    /// </summary>
    private static uint GetValidRetainerCount
    (
        Func<RetainerManager.Retainer, bool> predicateFunc,
        out List<uint>                       validRetainers
    )
    {
        validRetainers = [];

        var manager = RetainerManager.Instance();
        if (manager == null) return 0;

        var counter = 0U;

        for (var i = 0U; i < manager->GetRetainerCount(); i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            if (retainer == null) continue;
            if (!predicateFunc(*retainer)) continue;

            validRetainers.Add(i);
            counter++;
        }

        return counter;
    }

    /// <summary>
    ///     离开雇员背包界面, 防止右键菜单残留
    /// </summary>
    private static bool ExitRetainerInventory()
    {
        var agent  = AgentModule.Instance()->GetAgentByInternalId(AgentId.Retainer);
        var agent2 = AgentModule.Instance()->GetAgentByInternalId(AgentId.Inventory);
        if (agent == null || agent2 == null || !agent->IsAgentActive()) return false;

        var addon  = RaptureAtkUnitManager.Instance()->GetAddonById((ushort)agent->GetAddonId());
        var addon2 = RaptureAtkUnitManager.Instance()->GetAddonById((ushort)agent2->GetAddonId());

        if (addon != null)
            addon->Close(true);
        if (addon2 != null)
            addon2->Callback(-1);

        AgentId.Retainer.SendEvent(0, -1);
        return true;
    }

    /// <summary>
    ///     搜索背包物品
    /// </summary>
    private static bool TrySearchFirstItemInInventory
    (
        uint               itemID,
        bool               isHQ,
        out InventoryItem* foundItem
    ) =>
        Inventories.Player.TryGetFirstItem
        (
            slot => slot.ItemId == itemID &&
                    (!isHQ || slot.Flags.HasFlag(InventoryItem.ItemFlags.HighQuality)),
            out foundItem
        );

    /// <summary>
    ///     将雇员 ID 添加至列表
    /// </summary>
    private void ObtainPlayerRetainers()
    {
        var retainerManager = RetainerManager.Instance();
        if (retainerManager == null) return;

        playerRetainers.Clear();

        for (var i = 0U; i < retainerManager->GetRetainerCount(); i++)
        {
            var retainer = retainerManager->GetRetainerBySortedIndex(i);
            if (retainer == null) break;

            playerRetainers.Add(retainer->RetainerId);
        }
    }

    /// <summary>
    ///     是否有其他 Worker 正在运行
    /// </summary>
    private bool IsAnyOtherWorkerBusy
    (
        Type current
    )
    {
        foreach (var worker in workers)
        {
            if (!worker.IsWorkerBusy()) continue;
            if (current == worker.GetType()) continue;

            return true;
        }

        return false;
    }

    #endregion

    #region 预定义

    private enum AdjustBehavior
    {
        固定值,
        百分比
    }

    [Flags]
    private enum AbortCondition
    {
        无        = 1,
        低于最小值    = 2,
        低于预期值    = 4,
        低于收购价    = 8,
        大于可接受降价值 = 16,
        高于预期值    = 32,
        高于最大值    = 64
    }

    private static readonly AbortCondition[] AbortConditions = Enum.GetValues<AbortCondition>();

    private enum AbortBehavior
    {
        无,
        收回至雇员,
        收回至背包,
        出售至系统商店,
        改价至最小值,
        改价至预期值,
        改价至最高值
    }

    private readonly record struct RetainerMarketItem
    (
        ItemKey Item,
        uint    Price,
        uint    VendorPrice
    );

    private abstract class RetainerWorkerBase
    (
        AutoRetainerWorkCustom module
    )
    {
        protected AutoRetainerWorkCustom Module = module;

        private ButtonNode? overlayActionButton;

        public abstract bool IsWorkerBusy();

        public virtual bool DrawConfigCondition() => true;

        public abstract void Init();

        public virtual CollapsingHeaderNode? CreateOverlayCategory
        (
            float width
        ) => null;

        public virtual void DrawConfig() { }

        public abstract void Uninit();

        protected static CollapsingHeaderNode CreateOverlayCategory
        (
            string            title,
            float             width,
            params NodeBase[] nodes
        )
        {
            var header = new CollapsingHeaderNode
            {
                IsVisible      = true,
                Size           = new(width, 28f),
                String         = title,
                IsCollapsed    = true,
                FitWidth       = true,
                ContentPadding = LayoutEdges.FromTop(4f),
                ItemSpacing    = 4f,
                InitialNodes   = nodes
            };
            header.HeaderNode.LabelNode.FontSize = 14;
            return header;
        }

        protected ButtonNode CreateOverlayActionButton
        (
            Action startAction,
            Action stopAction,
            float  width
        )
        {
            overlayActionButton = new ButtonNode
            {
                String      = GetLoc("Start"),
                Size        = new(width, 36f),
                TextureType = ButtonTextureType.ButtonB,
                OnClick = () =>
                {
                    if (IsWorkerBusy())
                        stopAction();
                    else
                        startAction();
                }
            };

            return overlayActionButton;
        }

        public void UpdateOverlayActionButton()
        {
            if (overlayActionButton == null) return;

            overlayActionButton.String = IsWorkerBusy() ?
                                             GetLoc("Stop") :
                                             GetLoc("Start");
        }

        protected static CheckboxNode CreateOverlayCheckbox
        (
            string       title,
            bool         isChecked,
            Action<bool> onClick,
            float        width,
            string?      tooltip = null
        )
        {
            var node = new CheckboxNode
            {
                IsVisible         = true,
                IsEnabled         = true,
                Size              = new(width, 24f),
                IsChecked         = isChecked,
                DisableAutoResize = true,
                String            = title,
                OnClick           = onClick
            };

            if (!string.IsNullOrWhiteSpace(tooltip))
                node.TextTooltip = tooltip;

            return node;
        }

        protected static TextNode CreateOverlayText
        (
            string text,
            float  width
        )
        {
            var node = new TextNode
            {
                IsVisible     = true,
                Size          = new(width, 24f),
                FontSize      = 14,
                String        = text,
                AlignmentType = AlignmentType.Left
            };
            node.AutoAdjustTextSize();

            return node;
        }
    }

    private class PriceCheckCondition
    (
        AbortCondition                           condition,
        Func<ItemConfig, uint, uint, uint, bool> predicate
    )
    {
        public AbortCondition                           Condition { get; } = condition;
        public Func<ItemConfig, uint, uint, uint, bool> Predicate { get; } = predicate;
    }

    private static class PriceCheckConditions
    {
        private static readonly PriceCheckCondition[] Conditions =
        [
            new
            (
                AbortCondition.高于最大值,
                (cfg, _, modified, _) =>
                    modified > cfg.PriceMaximum
            ),

            new
            (
                AbortCondition.高于预期值,
                (cfg, _, modified, _) =>
                    modified > cfg.PriceExpected
            ),

            new
            (
                AbortCondition.大于可接受降价值,
                (cfg, orig, modified, _) =>
                    cfg.PriceMaxReduction > 0          &&
                    orig                  != 999999999 &&
                    orig                  > modified   &&
                    orig - modified       > (uint)cfg.PriceMaxReduction
            ),

            new
            (
                AbortCondition.低于收购价,
                (_, _, modified, vendorPrice) =>
                    modified <= vendorPrice
            ),

            new
            (
                AbortCondition.低于最小值,
                (cfg, _, modified, _) =>
                    modified < cfg.PriceMinimum
            ),

            new
            (
                AbortCondition.低于预期值,
                (cfg, _, modified, _) =>
                    modified < cfg.PriceExpected
            )
        ];

        /// <summary>
        ///     获取所有价格检查条件
        /// </summary>
        public static PriceCheckCondition[] GetAll() => Conditions;
    }

    private class Config : ModuleConfig
    {
        public bool AutoPriceAdjustWhenNewOnSale = true;

        public bool AutoOnSale = true;

        public bool AutoRetainerCollect = true;

        public bool AutoPriceAdjustAfterCollect;

        public Dictionary<string, ItemConfig> ItemConfigs = new()
        {
            { new ItemKey(0, false).ToString(), new ItemConfig(0, false) },
            { new ItemKey(0, true).ToString(), new ItemConfig(0,  true) }
        };

        public bool SendPriceAdjustProcessMessage = true;
    }

    private class ItemKey
    (
        uint itemID,
        bool isHQ
    ) : IEquatable<ItemKey>
    {
        public uint ItemID { get; } = itemID;
        public bool IsHQ   { get; } = isHQ;

        public bool Equals
        (
            ItemKey? other
        )
        {
            if (other is null || GetType() != other.GetType())
                return false;

            return ItemID == other.ItemID && IsHQ == other.IsHQ;
        }

        public override string ToString() => $"{ItemID}_{(IsHQ ? "HQ" : "NQ")}";

        public override bool Equals
        (
            object? obj
        ) => Equals(obj as ItemKey);

        public override int GetHashCode() => HashCode.Combine(ItemID, IsHQ);

        public static bool operator ==
        (
            ItemKey? lhs,
            ItemKey? rhs
        )
        {
            if (lhs is null) return rhs is null;
            return lhs.Equals(rhs);
        }

        public static bool operator !=
        (
            ItemKey? lhs,
            ItemKey? rhs
        ) => !(lhs == rhs);
    }

    private class ItemConfig : IEquatable<ItemConfig>
    {
        public ItemConfig() { }

        public ItemConfig
        (
            uint itemID,
            bool isHQ
        )
        {
            ItemID = itemID;
            IsHQ   = isHQ;
            ItemName = itemID == 0 ?
                           GetLoc("AutoRetainerWork-PriceAdjust-CommonItemPreset") :
                           LuminaGetter.GetRow<Item>(ItemID)?.Name.ToString() ?? string.Empty;
        }

        public uint   ItemID   { get; init; }
        public bool   IsHQ     { get; init; }
        public string ItemName { get; init; } = string.Empty;

        /// <summary>
        ///     改价行为
        /// </summary>
        public AdjustBehavior AdjustBehavior { get; set; } = AdjustBehavior.固定值;

        /// <summary>
        ///     改价具体值
        /// </summary>
        public Dictionary<AdjustBehavior, int> AdjustValues { get; init; } = new()
        {
            { AdjustBehavior.固定值, 1 },
            { AdjustBehavior.百分比, 10 }
        };

        /// <summary>
        ///     最低可接受价格 (最小值: 1)
        /// </summary>
        public int PriceMinimum { get; set; } = 100;

        /// <summary>
        ///     最大可接受价格
        /// </summary>
        public int PriceMaximum { get; set; } = 100000000;

        /// <summary>
        ///     预期价格 (最小值: PriceMinimum + 1)
        /// </summary>
        public int PriceExpected { get; set; } = 200;

        /// <summary>
        ///     最大可接受降价值 (设置为 0 以禁用)
        /// </summary>
        public int PriceMaxReduction { get; set; }

        /// <summary>
        ///     单次上架数量 (设置为 0 以禁用)
        /// </summary>
        public int UpshelfCount { get; set; }

        /// <summary>
        ///     异常低价判定跌幅阈值 (%, 设置为 0 以禁用)
        /// </summary>
        public int AnomalyDropRatio { get; set; } = 60;

        /// <summary>
        ///     意外情况逻辑
        /// </summary>
        public Dictionary<AbortCondition, AbortBehavior> AbortLogic { get; init; } = [];

        public bool Equals
        (
            ItemConfig? other
        )
        {
            if (other is null || GetType() != other.GetType())
                return false;

            return ItemID == other.ItemID && IsHQ == other.IsHQ;
        }

        public override bool Equals
        (
            object? obj
        ) => Equals(obj as ItemConfig);

        public override int GetHashCode() => HashCode.Combine(ItemID, IsHQ);

        public static bool operator ==
        (
            ItemConfig? lhs,
            ItemConfig? rhs
        )
        {
            if (lhs is null) return rhs is null;
            return lhs.Equals(rhs);
        }

        public static bool operator !=
        (
            ItemConfig? lhs,
            ItemConfig? rhs
        ) => !(lhs == rhs);
    }

    #endregion

    #region 本地化

    private static string GetConflictKeyHintText()
    {
        var isCN = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;
        return isCN ?
                   $"※按住{PluginConfig.Instance().ConflictKeyBinding}即可打断操作。" :
                   $"※Hold {PluginConfig.Instance().ConflictKeyBinding} to interrupt the action.";
    }

    private static string GetLoc(string key)
    {
        var isCN = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;
        return (key, isCN) switch
        {
            ("Start", true) => "开始",
            ("Start", false) => "Start",
            ("Stop", true) => "停止",
            ("Stop", false) => "Stop",
            ("Add", true) => "添加",
            ("Add", false) => "Add",
            ("Delete", true) => "删除",
            ("Delete", false) => "Delete",
            ("Confirm", true) => "确认",
            ("Confirm", false) => "Confirm",
            ("Settings", true) => "设置",
            ("Settings", false) => "Settings",
            ("PleaseSearch", true) => "搜索预设...",
            ("PleaseSearch", false) => "Search preset...",
            ("ExportToClipboard", true) => "导出至剪贴板",
            ("ExportToClipboard", false) => "Export to Clipboard",
            ("ImportFromClipboard", true) => "从剪贴板导入",
            ("ImportFromClipboard", false) => "Import from Clipboard",

            ("AutoRetainerWork-Collect-Title", true) => "自动收取雇员",
            ("AutoRetainerWork-Collect-Title", false) => "Auto Collect Retainer Exploration",
            ("AutoRetainerWork-Collect-AutoCollect", true) => "打开界面后自动收取",
            ("AutoRetainerWork-Collect-AutoCollect", false) => "Auto Collect Exploration",
            ("AutoRetainerWork-Collect-AutoPriceAdjustAfterCollect", true) => "收取后自动改价",
            ("AutoRetainerWork-Collect-AutoPriceAdjustAfterCollect", false) => "Auto Adjust Price After Collecting Exploration",

            ("AutoRetainerWork-EntrustDups-Title", true) => "自动道具合并递交",
            ("AutoRetainerWork-EntrustDups-Title", false) => "Auto Entrust Duplicates",

            ("AutoRetainerWork-GilsShare-Title", true) => "自动平均雇员金币",
            ("AutoRetainerWork-GilsShare-Title", false) => "Auto Half Gils",
            ("AutoRetainerWork-GilsShare-PlayerGilFull", true) => "持有的金币达到了上限，无法继续平分。",
            ("AutoRetainerWork-GilsShare-PlayerGilFull", false) => "It's unable to half the gils since the gil cap has been reached.",
            ("AutoRetainerWork-GilsShare-NoNeedToShare", true) => "当前各雇员持有的金币无需平分。",
            ("AutoRetainerWork-GilsShare-NoNeedToShare", false) => "No need to half the gils.",
            ("AutoRetainerWork-GilsShare-Complete", true) => "完成了雇员金币平分。",
            ("AutoRetainerWork-GilsShare-Complete", false) => "Gils held by the retainer has been halved.",

            ("AutoRetainerWork-GilsWithdraw-Title", true) => "自动取出雇员金币",
            ("AutoRetainerWork-GilsWithdraw-Title", false) => "Auto Retrieve Gils",

            ("AutoRetainerWork-Refresh-Title", true) => "自动刷新雇员状态",
            ("AutoRetainerWork-Refresh-Title", false) => "Auto Update Retainer Information",

            ("AutoRetainerWork-Dispatch-Title", true) => "自动变更雇员登记市场",
            ("AutoRetainerWork-Dispatch-Title", false) => "Auto Dispatch Retainer",
            ("AutoRetainerWork-Dispatch-Description", true) => "打开雇员窗口的雇员登记市场变更列表, (如下图所示)\n点击开始后, 自动将所有雇员的登记市场改为当前城市",
            ("AutoRetainerWork-Dispatch-Description", false) => "Open the Retainer Dispatch list at the Retainer Vocate, as shown in the figure below.\nThen click start to dispatch all the retainers to the current settlement.",

            ("AutoRetainerWork-PriceAdjust-Title", true) => "自动雇员改价",
            ("AutoRetainerWork-PriceAdjust-Title", false) => "Auto Adjust Asking Price",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice", true) => "自动修改价格",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice", false) => "Auto Adjust Price",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-Batch", true) => "批量修改价格",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-Batch", false) => "Batch Adjust",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-AllRetainers", true) => "改价（全部雇员）",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-AllRetainers", false) => "Adjust (All Retainers)",
            ("AutoRetainerWork-PriceAdjust-ManualAdjustPrice-AllSame", true) => "修改同类物品价格",
            ("AutoRetainerWork-PriceAdjust-ManualAdjustPrice-AllSame", false) => "Adjust (Same Items)",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-AllSame", true) => "自动修改同类物品价格",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-AllSame", false) => "Auto Adjust Price (Same Items)",
            ("AutoRetainerWork-PriceAdjust-ReturnAllToInventory", true) => "全部收回给自己",
            ("AutoRetainerWork-PriceAdjust-ReturnAllToInventory", false) => "Retrieve All To Inventory",
            ("AutoRetainerWork-PriceAdjust-ReturnAllToRetainer", true) => "全部收回给雇员",
            ("AutoRetainerWork-PriceAdjust-ReturnAllToRetainer", false) => "Retrieve All To Retainer",
            ("AutoRetainerWork-PriceAdjust-ClearCache", true) => "清除价格缓存",
            ("AutoRetainerWork-PriceAdjust-ClearCache", false) => "Clear Price Cache",
            ("AutoRetainerWork-PriceAdjust-CacheCleared", true) => "清除了价格缓存。",
            ("AutoRetainerWork-PriceAdjust-CacheCleared", false) => "Price cache has been cleared.",
            ("AutoRetainerWork-PriceAdjust-SendProcessMessage", true) => "通知自动改价详情",
            ("AutoRetainerWork-PriceAdjust-SendProcessMessage", false) => "Send Notification For Price Adjustment",
            ("AutoRetainerWork-PriceAdjust-AnomalyDropRatio", true) => "判定跌幅 (%)",
            ("AutoRetainerWork-PriceAdjust-AnomalyDropRatio", false) => "Drop Threshold (%)",
            ("AutoRetainerWork-PriceAdjust-AnomalyDropRatio-Help", true) => "最低价相比次低价的降价幅度达到此阈值时判定为异常低价并跳过（设为 0 则不跳过，默认 60%）。",
            ("AutoRetainerWork-PriceAdjust-AnomalyDropRatio-Help", false) => "Skipped as an abnormal low price when the price reduction from the next lowest reaches this threshold (set to 0 to disable, default 60%).",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale", true) => "自动指定出售价格",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale", false) => "Auto Price While Listing",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale-Help", true) => "上架商品时，仅可在“价格调整”界面内调整上架数量，点击“确认”后，将根据配置与市场时价自动指定出售价格。",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale-Help", false) => "Allow to adjust the quantity only in the \"Adjust Price\" interface. The price will be determined automatically based on the configurations and data.",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale-Warning", true) => "无法手动调整价格，将根据配置与市场时价自动确定出售价格。",
            ("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale-Warning", false) => "The price cannot be adjusted manually due to your settings. It will be determined automatically based on the configurations and data while listing.",
            ("AutoRetainerWork-PriceAdjust-AutoOnSale", true) => "自动确认上架",
            ("AutoRetainerWork-PriceAdjust-AutoOnSale", false) => "Auto Confirm While Listing",
            ("AutoRetainerWork-PriceAdjust-AutoOnSale-Help", true) => "上架商品时，将自动点击“价格调整”界面内的“确认”按钮。",
            ("AutoRetainerWork-PriceAdjust-AutoOnSale-Help", false) => "Automatically confirm while listing in the \"Adjust Price\" interface.",
            ("AutoRetainerWork-PriceAdjust-CommonItemPreset", true) => "通用物品配置",
            ("AutoRetainerWork-PriceAdjust-CommonItemPreset", false) => "General Preset",
            ("AutoRetainerWork-PriceAdjust-CreateNewBaseOnExisted", true) => "以此为基础创建新配置",
            ("AutoRetainerWork-PriceAdjust-CreateNewBaseOnExisted", false) => "Create Based On Present",
            ("AutoRetainerWork-PriceAdjust-ValueReduction", true) => "单次降价值",
            ("AutoRetainerWork-PriceAdjust-ValueReduction", false) => "Concession Per Adjustment",
            ("AutoRetainerWork-PriceAdjust-PercentageReduction", true) => "单次降价幅度",
            ("AutoRetainerWork-PriceAdjust-PercentageReduction", false) => "Concession Per Adjustment (%)",
            ("AutoRetainerWork-PriceAdjust-PriceMinimum", true) => "最低可接受价格",
            ("AutoRetainerWork-PriceAdjust-PriceMinimum", false) => "Min",
            ("AutoRetainerWork-PriceAdjust-PriceMaximum", true) => "最高可接受价格",
            ("AutoRetainerWork-PriceAdjust-PriceMaximum", false) => "Max",
            ("AutoRetainerWork-PriceAdjust-PriceExpected", true) => "预期价格",
            ("AutoRetainerWork-PriceAdjust-PriceExpected", false) => "Price Expected",
            ("AutoRetainerWork-PriceAdjust-PriceMaxReduction", true) => "可接受降价值",
            ("AutoRetainerWork-PriceAdjust-PriceMaxReduction", false) => "Max Concession",
            ("AutoRetainerWork-PriceAdjust-UpshelfCount", true) => "单次上架数",
            ("AutoRetainerWork-PriceAdjust-UpshelfCount", false) => "Qty Per Listing",
            ("AutoRetainerWork-PriceAdjust-ObtainBuyingPrice", true) => "获取收购价格",
            ("AutoRetainerWork-PriceAdjust-ObtainBuyingPrice", false) => "Get Price At NPC Vendors",
            ("AutoRetainerWork-PriceAdjust-OpenUniversalis", true) => "在“Universalis”上查看",
            ("AutoRetainerWork-PriceAdjust-OpenUniversalis", false) => "Access Universalis",

            _ => key
        };
    }

    private static string GetLoc(AdjustBehavior behavior)
    {
        var isCN = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;
        return (behavior, isCN) switch
        {
            (AdjustBehavior.固定值, true) => "固定值",
            (AdjustBehavior.固定值, false) => "Fixed",
            (AdjustBehavior.百分比, true) => "百分比",
            (AdjustBehavior.百分比, false) => "Percentage",
            _ => behavior.ToString()
        };
    }

    private static string GetLoc(AbortCondition condition)
    {
        var isCN = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;
        return (condition, isCN) switch
        {
            (AbortCondition.无, true) => "无",
            (AbortCondition.无, false) => "None",
            (AbortCondition.低于最小值, true) => "低于最小值",
            (AbortCondition.低于最小值, false) => "Below Minimum",
            (AbortCondition.低于预期值, true) => "低于预期值",
            (AbortCondition.低于预期值, false) => "Below Expected",
            (AbortCondition.低于收购价, true) => "低于收购价",
            (AbortCondition.低于收购价, false) => "Below Buying Price",
            (AbortCondition.大于可接受降价值, true) => "大于可接受降价值",
            (AbortCondition.大于可接受降价值, false) => "Exceeds Max Concession",
            (AbortCondition.高于预期值, true) => "高于预期值",
            (AbortCondition.高于预期值, false) => "Above Expected",
            (AbortCondition.高于最大值, true) => "高于最大值",
            (AbortCondition.高于最大值, false) => "Above Maximum",
            _ => condition.ToString()
        };
    }

    private static string GetLoc(AbortBehavior behavior)
    {
        var isCN = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;
        return (behavior, isCN) switch
        {
            (AbortBehavior.无, true) => "无",
            (AbortBehavior.无, false) => "None",
            (AbortBehavior.改价至最小值, true) => "改价至最小值",
            (AbortBehavior.改价至最小值, false) => "Adjust To Min",
            (AbortBehavior.改价至预期值, true) => "改价至预期值",
            (AbortBehavior.改价至预期值, false) => "Adjust To Expected",
            (AbortBehavior.改价至最高值, true) => "改价至最高值",
            (AbortBehavior.改价至最高值, false) => "Adjust To Max",
            (AbortBehavior.收回至雇员, true) => "收回至雇员",
            (AbortBehavior.收回至雇员, false) => "Retrieve To Retainer",
            (AbortBehavior.收回至背包, true) => "收回至背包",
            (AbortBehavior.收回至背包, false) => "Retrieve To Inventory",
            (AbortBehavior.出售至系统商店, true) => "委托雇员出售物品",
            (AbortBehavior.出售至系统商店, false) => "Sell To NPC Vendor",
            _ => behavior.ToString()
        };
    }

    #endregion
}
