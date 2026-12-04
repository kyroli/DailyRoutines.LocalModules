#nullable enable

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using AddonToolkit.BaseTypes;
using AddonToolkit.Classes;
using AddonToolkit.Enums;
using AddonToolkit.Nodes;
using DailyRoutines.Common.Extensions;
using DailyRoutines.Common.Info;
using DailyRoutines.Common.Module.Abstractions;
using DailyRoutines.Common.Module.Enums;
using DailyRoutines.Common.Module.Models;
using DailyRoutines.Extensions;
using DailyRoutines.Internal;
using DailyRoutines.Manager;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Network.Structures;
using Dalamud.Hooking;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Lumina.Text;
using Lumina.Text.ReadOnly;
using OmenTools;
using OmenTools.Dalamud.Abstractions;
using OmenTools.Dalamud.Attributes;
using OmenTools.Extensions;
using OmenTools.ImGuiOm;
using OmenTools.ImGuiOm.Widgets.Combos;
using OmenTools.Info.Game.Data;
using OmenTools.Interop.Game.AddonEvent;
using OmenTools.Interop.Game.Helpers;
using OmenTools.Interop.Game.Lumina;
using OmenTools.Interop.Game.Models;
using OmenTools.OmenService;
using OmenTools.Threading;
using OmenTools.Threading.TaskHelper;
using Action = System.Action;
using static OmenTools.Info.Game.Data.Addons;
using static OmenTools.Global.Globals;

namespace DailyRoutines.ModulesPublic;

public unsafe partial class AutoRetainerWorkCustom : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified
                    ? "自动雇员作业(改)"
                    : "Auto Retainer Work (Custom)",
        Description = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified
                          ? "基于官方同名模块修改，自动收取并重新派遣雇员。\n※ 增加了与雇员交互期间会自动开启“跳过对话”模块的功能。\n※ 增加了自动改价时的异常低价跳过保护，防止因个例错价导致改价异常。"
                          : "Automatically collects and dispatches retainers.\n※ Added auto 'Skip Dialogue' when interacting with retainers.\n※ Added fallback protection for abnormal low prices when auto adjusting market price.",
        Category  = ModuleCategory.Interface,
        Author    = ["AtmoOmen", "nynpsu"],
        ReportURL = "https://github.com/kyroli/DailyRoutines.LocalModules/issues",
        ModulesPrerequisite = ["AutoTalkSkip", "AutoRefreshMarketSearchResult", "BetterMarketBoard"]
    };

    public override string ModuleName => nameof(AutoRetainerWorkCustom);

    [IPCSubscriber("DailyRoutines.Modules.BetterMarketBoard.SearchItem")]
    private static IPCSubscriber<uint, bool>? SearchItemIPC = null;

    [IPCSubscriber("DailyRoutines.Modules.BetterMarketBoard.ToggleOverlay")]
    private static IPCSubscriber<bool?, bool>? ToggleOverlayIPC = null;

    private readonly Throttler<string> retainerThrottler = new();
    private readonly HashSet<ulong>    playerRetainers   = [];

    private DRAutoRetainerWork? addon;
    private RetainerWorkerBase[] workers = null!;
    private Config config = null!;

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
            InternalName = "DRAutoRetainerWorkCustom",
            Title        = Info.Title,
            Size         = new(260f, 320f),
        };

        ICondition.Instance().ConditionChange    += OnConditionChanged;
        GameState.Instance().Logout              += OnLogout;
        IClientState.Instance().TerritoryChanged += OnTerritoryChanged;

        if (ICondition.Instance()[ConditionFlag.OccupiedSummoningBell])
            EnableTalkSkipIfDisabled();
    }

    private static bool isTalkSkipAutoEnabled;
    private static readonly object talkSkipLock = new();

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

    private static void OnConditionChanged(ConditionFlag flag, bool value)
    {
        if (flag == ConditionFlag.OccupiedSummoningBell)
        {
            if (value) EnableTalkSkipIfDisabled();
            else DisableTalkSkipIfAutoEnabled();
        }
        else if ((flag == ConditionFlag.BoundByDuty || flag == ConditionFlag.BetweenAreas) && value)
        {
            DisableTalkSkipIfAutoEnabled();
        }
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
            {
                module.UnloadAsync(false);
            }
        }
    }

    protected override void ConfigUI()
    {
        foreach (var worker in workers)
        {
            if (!worker.DrawConfigCondition()) continue;
            worker.DrawConfig();
            ImGui.NewLine();
        }
    }

    private static string GetAbortConditionName(AbortCondition condition)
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

    private static uint GetValidRetainerCount(
        Func<RetainerManager.Retainer, bool> predicateFunc,
        out List<uint>                       validRetainers)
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

    private static bool TrySearchFirstItemInInventory(
        uint               itemID,
        bool               isHQ,
        out InventoryItem* foundItem) =>
        Inventories.Player.TryGetFirstItem(
            slot => slot.ItemId == itemID &&
                    (!isHQ || slot.Flags.HasFlag(InventoryItem.ItemFlags.HighQuality)),
            out foundItem
        );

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

    private bool EnterRetainer(uint index)
    {
        if (!retainerThrottler.Throttle("EnterRetainer", 100)) return false;
        if (!RetainerList->IsAddonAndNodesReady()) return false;

        RetainerList->Callback(2, (int)index, 0, 0);
        return true;
    }

    private static bool LeaveRetainer()
    {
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

    private bool IsAnyOtherWorkerBusy(Type currentWorkerType) =>
        workers.Any(w => w.GetType() != currentWorkerType && w.IsWorkerBusy());

    #region DRAutoRetainerWork Overlay

    private class DRAutoRetainerWork(AutoRetainerWorkCustom module) : AttachedAddon("RetainerList")
    {
        private readonly List<CollapsingHeaderNode> categoryNodes = [];

        private FlexLayoutNode? treeListNode;

        protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValues)
        {
            categoryNodes.Clear();

            var width = ContentSize.X;
            treeListNode = new()
            {
                Orientation = LayoutOrientation.Vertical,
                CrossAlign  = LayoutAlignment.Stretch,
                AutoSize    = LayoutAutoSize.Height,
                Position    = ContentStartPosition,
                Size        = new(width, 0f),
                ItemSpacing = 4f,
                OnSizeUpdated = () =>
                {
                    if (treeListNode != null)
                        SetWindowSize(Size.X, ContentStartPosition.Y + treeListNode.Height + 16f);
                }
            };

            foreach (var worker in module.workers)
            {
                var categoryNode = worker.CreateOverlayCategory(width);
                if (categoryNode == null) continue;

                categoryNodes.Add(categoryNode);
                treeListNode.AddNode(categoryNode);

                var updateLayout = () =>
                {
                    treeListNode.RecalculateLayout();
                    ApplyControllerNavigation(addon);
                };
                categoryNode.OnCollapse   = updateLayout;
                categoryNode.OnUncollapse = updateLayout;
            }

            var hintTextNode = new TextNode
            {
                Width     = ContentSize.X,
                TextFlags = TextFlags.WordWrap | TextFlags.MultiLine,
                String    = GetConflictKeyHintText(),
                FontSize  = 12
            };
            AtkColors.Hint.ApplyTo(hintTextNode);
            hintTextNode.Height = hintTextNode.GetTextDrawSize(false).Y;

            treeListNode.AddNode(hintTextNode);

            treeListNode.AttachNode(this);

            treeListNode.RecalculateLayout();

            ApplyControllerNavigation(addon);

            if (categoryNodes.Count > 0)
                addon->FocusNode = categoryNodes[0].HeaderNode.FocusNode.ResNode;
        }

        protected override void OnUpdate(AtkUnitBase* addon)
        {
            foreach (var worker in module.workers)
                worker.UpdateOverlayActionButton();

            base.OnUpdate(addon);
        }

        private void ApplyControllerNavigation(AtkUnitBase* addon)
        {
            if (treeListNode == null) return;

            List<ComponentNode> navigationNodes = [];

            foreach (var categoryNode in categoryNodes)
            {
                var headerNode = categoryNode.HeaderNode;
                navigationNodes.Add(headerNode);

                foreach (var contentNode in categoryNode.GetNodes<ComponentNode>())
                {
                    if (categoryNode.IsCollapsed)
                    {
                        contentNode.NavIndex = 0;
                        contentNode.NavUp    = 0;
                        contentNode.NavDown  = 0;

                        if (addon->FocusNode == contentNode.ResNode || addon->FocusNode == contentNode.FocusNode.ResNode)
                            addon->FocusNode = headerNode.FocusNode.ResNode;
                    }
                    else
                        navigationNodes.Add(contentNode);
                }
            }

            if (navigationNodes.Count == 0) return;

            for (var index = 0; index < navigationNodes.Count; index++)
            {
                navigationNodes[index].NavIndex = index + 1;
                navigationNodes[index].NavUp    = index == 0 ? navigationNodes.Count : index;
                navigationNodes[index].NavDown  = index == navigationNodes.Count - 1 ? 1 : index + 2;
            }
        }
    }

    #endregion

    #region WorkerBase

    private abstract class RetainerWorkerBase(AutoRetainerWorkCustom module)
    {
        protected AutoRetainerWorkCustom Module = module;

        private ButtonNode? overlayActionButton;

        public abstract bool IsWorkerBusy();
        public virtual bool DrawConfigCondition() => true;
        public abstract void Init();
        public abstract void Uninit();
        public virtual void DrawConfig() { }

        public virtual CollapsingHeaderNode? CreateOverlayCategory(float width) => null;

        protected static uint GetValidRetainerCount(
            Func<RetainerManager.Retainer, bool> predicate,
            out List<uint> validRetainers) =>
            AutoRetainerWorkCustom.GetValidRetainerCount(predicate, out validRetainers);

        protected bool LeaveRetainer() => AutoRetainerWorkCustom.LeaveRetainer();

        protected static CollapsingHeaderNode CreateOverlayCategory(
            string            title,
            float             width,
            params NodeBase[] nodes)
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

        protected ButtonNode CreateOverlayActionButton(
            Action startAction,
            Action stopAction,
            float  width)
        {
            overlayActionButton = new()
            {
                Size        = new(width, 36f),
                TextureType = ButtonTextureType.ButtonB,
                String      = GetLoc("Start"),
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

            overlayActionButton.String = IsWorkerBusy() ? GetLoc("Stop") : GetLoc("Start");
        }

        protected static CheckboxNode CreateOverlayCheckbox(
            string title,
            bool isChecked,
            Action<bool> onClick,
            float width,
            string? tooltip = null)
        {
            var node = new CheckboxNode
            {
                IsVisible = true,
                IsEnabled = true,
                Size      = new(width, 24f),
                IsChecked = isChecked,
                String    = title,
                OnClick   = onClick
            };

            if (!string.IsNullOrWhiteSpace(tooltip))
                node.TextTooltip = tooltip;

            return node;
        }

        protected static TextNode CreateOverlayText(string text, float width)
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

    #endregion

    #region CollectWorker

    private class CollectWorker(AutoRetainerWorkCustom module) : RetainerWorkerBase(module)
    {
        private TaskHelper? taskHelper;

        public override bool DrawConfigCondition() => false;
        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init()
        {
            taskHelper ??= new() { TimeoutMS = 15_000, ShowDebug = true };

            IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostSetup, "RetainerList", OnRetainerList);
            IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostDraw,  "RetainerList", OnRetainerList);
        }

        public override void Uninit()
        {
            IAddonLifecycle.Instance().UnregisterListener(OnRetainerList);

            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        public override CollapsingHeaderNode CreateOverlayCategory(float width) =>
            CreateOverlayCategory(
                GetLoc("AutoRetainerWork-Collect-Title"),
                width,
                CreateOverlayCheckbox(
                    GetLoc("AutoRetainerWork-Collect-AutoCollect"),
                    Module.config.AutoRetainerCollect,
                    isChecked =>
                    {
                        Module.config.AutoRetainerCollect = isChecked;
                        if (Module.config.AutoRetainerCollect)
                            EnqueueRetainersCollect();
                        Module.SaveConfig(Module.config);
                    },
                    width
                ),
                CreateOverlayCheckbox(
                    GetLoc("AutoRetainerWork-Collect-AutoPriceAdjustAfterCollect"),
                    Module.config.AutoPriceAdjustAfterCollect,
                    isChecked =>
                    {
                        Module.config.AutoPriceAdjustAfterCollect = isChecked;
                        Module.SaveConfig(Module.config);
                    },
                    width
                ),
                CreateOverlayActionButton(EnqueueRetainersCollect, () => taskHelper?.Abort(), width)
            );

        private void OnRetainerList(AddonEvent type, AddonArgs args)
        {
            if (taskHelper == null || Module.IsAnyOtherWorkerBusy(typeof(CollectWorker))) return;

            switch (type)
            {
                case AddonEvent.PostSetup:
                    Module.ObtainPlayerRetainers();
                    if (taskHelper.IsBusy) return;
                    if (!Module.config.AutoRetainerCollect) break;
                    if (taskHelper.AbortByConflictKey(Module)) break;
                    EnqueueRetainersCollect();
                    break;
                case AddonEvent.PostDraw:
                    if (!Module.config.AutoRetainerCollect) break;
                    if (!Module.retainerThrottler.Throttle("AutoRetainerCollect-AFK", 5_000)) return;

                    IFramework.Instance().RunOnTick(
                        () =>
                        {
                            if (taskHelper is not { IsBusy: false }) return;
                            EnqueueRetainersCollect();
                        },
                        TimeSpan.FromSeconds(1)
                    );
                    break;
            }
        }

        private void EnqueueRetainersCollect()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;

            var serverTime = Framework.GetServerTime();
            var count = GetValidRetainerCount(
                x => x.VentureId != 0 && x.VentureComplete != 0 && x.VentureComplete + 1 <= serverTime,
                out var validRetainers
            );

            if (count == 0)
            {
                if (taskHelper.IsBusy)
                {
                    taskHelper.Enqueue(LeaveRetainer, "确保所有雇员均已返回");

                    if (Module.config.AutoPriceAdjustAfterCollect)
                    {
                        taskHelper.Enqueue(
                            () =>
                            {
                                if (taskHelper.AbortByConflictKey(Module)) return true;
                                IFramework.Instance().RunOnTick(() =>
                                {
                                    if (!Module.config.AutoPriceAdjustAfterCollect) return;
                                    var priceAdjustWorker = Array.Find(Module.workers, w => w is PriceAdjustWorker) as PriceAdjustWorker;
                                    priceAdjustWorker?.EnqueuePriceAdjustAllRetainers();
                                });
                                return true;
                            },
                            "收取完成后触发自动改价"
                        );
                    }
                }

                return;
            }

            foreach (var index in validRetainers)
            {
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return Module.EnterRetainer(index);
                    },
                    $"选择进入 {index} 号雇员"
                );

                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        if (!SelectString->IsAddonAndNodesReady()) return false;
                        if (RetainerList != null) return false;

                        if (!AddonSelectStringEvent.TryScanSelectStringText(VentureCompleteTexts, out var i))
                        {
                            taskHelper.Abort();
                            taskHelper.Enqueue(LeaveRetainer, "回到雇员列表");
                            return true;
                        }

                        return AddonSelectStringEvent.Select(i);
                    },
                    "确认雇员探险完成"
                );

                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        if (!RetainerTaskResult->IsAddonAndNodesReady()) return false;

                        RetainerTaskResult->Callback(14);
                        return true;
                    },
                    "重新派遣雇员探险"
                );

                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        if (!RetainerTaskAsk->IsAddonAndNodesReady()) return false;

                        RetainerTaskAsk->Callback(12);
                        return true;
                    },
                    "确认派遣雇员探险"
                );

                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return LeaveRetainer();
                    },
                    "回到雇员列表"
                );
            }

            taskHelper.Enqueue(EnqueueRetainersCollect, "重新检查是否有其他雇员需要收取");
        }

        private static readonly string[] VentureCompleteTexts =
        [
            "结束",
            "結束",
            "Complete",
            "完了",
            "완료",
            "Abgeschlossen",
            "Terminée"
        ];
    }

    #endregion

    #region PriceAdjustWorker

    private class PriceAdjustWorker(AutoRetainerWorkCustom module) : RetainerWorkerBase(module)
    {
        private Hook<InventoryManager.Delegates.MoveToRetainerMarket>? MoveToRetainerMarketHook;

        private TaskHelper?     taskHelper;
        private ItemSelectCombo itemSelectCombo = null!;

        private ItemConfig?     selectedItemConfig;
        private readonly Vector2 childSizeLeft     = ScaledVector2(200, 400);
        private Vector2         childSizeRight    = ScaledVector2(450, 400);
        private string          presetSearchInput = string.Empty;
        private bool            newConfigItemHQ;
        private AbortCondition  conditionInput = AbortCondition.低于最小值;
        private AbortBehavior   behaviorInput  = AbortBehavior.无;

        private PriceAdjustContextMenuEntry? contextMenuEntry;
        private PriceAdjustAddon?            priceAdjustAddon;

        private AtkEventWrapper? openMarketEvent;
        private AtkEventWrapper? priceAdjustAllSameEvent;
        private ResNode?         autoPriceAdjustWarningNode;

        private bool isPriceAdjustAllSameItems;

        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init()
        {
            itemSelectCombo = new("AddNewItem");

            MoveToRetainerMarketHook ??= IGameInteropProvider.Instance().HookFromMemberFunction(
                typeof(InventoryManager.MemberFunctionPointers),
                "MoveToRetainerMarket",
                (InventoryManager.Delegates.MoveToRetainerMarket)MoveToRetainerMarketDetour
            );
            MoveToRetainerMarketHook.Enable();

            taskHelper ??= new() { TimeoutMS = 30_000, ShowDebug = true };

            taskHelper.EnterBusyState += OnEnterBusyState;
            taskHelper.LeaveBusyState += OnLeaveBusyState;

            contextMenuEntry = new(this);
            priceAdjustAddon = new(this)
            {
                InternalName = "DRRetainerPriceAdjustCustom",
                Title        = GetLoc("AutoRetainerWork-PriceAdjust-Title"),
                Size         = new(260f, 320f)
            };

            IMarketBoard.Instance().HistoryReceived   += OnHistoryReceived;
            IMarketBoard.Instance().OfferingsReceived += OnOfferingReceived;

            IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostSetup, "RetainerSell", OnRetainerSell);
            IAddonLifecycle.Instance().RegisterListener(AddonEvent.PreFinalize, "RetainerSell", OnRetainerSell);
            if (RetainerSell->IsAddonAndNodesReady())
                OnRetainerSell(AddonEvent.PostSetup, null!);

            ContextMenuManager.Instance().Reg(contextMenuEntry);
        }

        public override void Uninit()
        {
            if (contextMenuEntry != null)
                ContextMenuManager.Instance().Unreg(contextMenuEntry);

            priceAdjustAddon?.Dispose();
            priceAdjustAddon = null;

            openMarketEvent?.Dispose();
            openMarketEvent = null;

            priceAdjustAllSameEvent?.Dispose();
            priceAdjustAllSameEvent = null;

            MoveToRetainerMarketHook?.Dispose();
            MoveToRetainerMarketHook = null;

            IAddonLifecycle.Instance().UnregisterListener(OnRetainerSell);

            autoPriceAdjustWarningNode?.Dispose();
            autoPriceAdjustWarningNode = null;

            IMarketBoard.Instance().HistoryReceived   -= OnHistoryReceived;
            IMarketBoard.Instance().OfferingsReceived -= OnOfferingReceived;

            PriceCacheManager.ClearCache();

            contextMenuEntry = null;

            if (taskHelper != null)
            {
                taskHelper.EnterBusyState -= OnEnterBusyState;
                taskHelper.LeaveBusyState -= OnLeaveBusyState;
            }

            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        private static void OnEnterBusyState() =>
            ToggleOverlayIPC?.TryInvokeFunc(true);

        private static void OnLeaveBusyState() =>
            ToggleOverlayIPC?.TryInvokeFunc(false);

        public override void DrawConfig()
        {
            ImGui.TextColored(KnownColor.LightSkyBlue.ToVector4(), GetLoc("AutoRetainerWork-PriceAdjust-Title"));

            ItemConfigSelector();

            ImGui.SameLine();
            ItemConfigEditor();
        }

        public override CollapsingHeaderNode CreateOverlayCategory(float width) =>
            CreateOverlayCategory(
                GetLoc("AutoRetainerWork-PriceAdjust-Title"),
                width,
                CreateOverlayText(GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-AllRetainers"), width),
                CreateOverlayActionButton(
                    () =>
                    {
                        if (taskHelper is not { IsBusy: false }) return;
                        EnqueuePriceAdjustAllRetainers();
                    },
                    () => taskHelper?.Abort(),
                    width
                ),
                CreateOverlayCheckbox(
                    GetLoc("AutoRetainerWork-PriceAdjust-SendProcessMessage"),
                    Module.config.SendPriceAdjustProcessMessage,
                    isChecked =>
                    {
                        Module.config.SendPriceAdjustProcessMessage = isChecked;
                        Module.SaveConfig(Module.config);
                    },
                    width
                )
            );

        #region Config UI

        private void ItemConfigSelector()
        {
            using var child = ImRaii.Child("ItemConfigSelectorChild", childSizeLeft, true);
            if (!child) return;

            if (ImGuiOm.ButtonIcon("AddNewConfig", FontAwesomeIcon.Plus, GetLoc("Add")))
                ImGui.OpenPopup("AddNewPreset");

            ImGui.SameLine();

            if (ImGuiOm.ButtonIcon("ImportConfig", FontAwesomeIcon.FileImport, GetLoc("ImportFromClipboard")))
            {
                var itemConfig = ImportFromClipboard<ItemConfig>();
                if (itemConfig != null)
                {
                    var itemKey = new ItemKey(itemConfig.ItemID, itemConfig.IsHQ).ToString();
                    Module.config.ItemConfigs[itemKey] = itemConfig;
                    Module.SaveConfig(Module.config);
                }
            }

            using (var popup0 = ImRaii.Popup("AddNewPreset"))
            {
                if (popup0)
                {
                    AddNewConfigItemPopup(() =>
                    {
                        var newConfigStr = new ItemKey(itemSelectCombo.SelectedID, newConfigItemHQ).ToString();
                        var newConfig    = new ItemConfig(itemSelectCombo.SelectedID, newConfigItemHQ);

                        if (Module.config.ItemConfigs.TryAdd(newConfigStr, newConfig))
                        {
                            Module.SaveConfig(Module.config);
                            ImGui.CloseCurrentPopup();
                        }
                    });
                }
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(-1f);
            ImGui.InputTextWithHint("###PresetSearchInput", GetLoc("PleaseSearch"), ref presetSearchInput, 100);

            ImGui.Separator();

            foreach (var itemConfig in Module.config.ItemConfigs.ToList())
            {
                if (!string.IsNullOrWhiteSpace(presetSearchInput) && !itemConfig.Value.ItemName.Contains(presetSearchInput))
                    continue;

                if (ImGui.Selectable(
                        $"{itemConfig.Value.ItemName} {(itemConfig.Value.IsHQ ? "(HQ)" : "")}",
                        itemConfig.Value == selectedItemConfig
                    ))
                    selectedItemConfig = itemConfig.Value;

                var isOpenPopup = false;

                using (var popup1 = ImRaii.ContextPopupItem($"{itemConfig.Value}_{itemConfig.Key}_{itemConfig.Value.ItemID}"))
                {
                    if (popup1)
                    {
                        if (ImGui.MenuItem(GetLoc("ExportToClipboard")))
                            ExportToClipboard(itemConfig.Value);

                        if (ImGui.MenuItem(GetLoc("AutoRetainerWork-PriceAdjust-CreateNewBaseOnExisted")))
                            isOpenPopup = true;

                        if (itemConfig.Value.ItemID != 0)
                        {
                            if (ImGui.MenuItem(GetLoc("Delete")))
                            {
                                Module.config.ItemConfigs.Remove(itemConfig.Key);
                                Module.SaveConfig(Module.config);

                                selectedItemConfig = null;
                            }
                        }
                    }
                }

                if (isOpenPopup)
                    ImGui.OpenPopup($"AddNewPresetBasedOnExisted_{itemConfig.Key}");

                using (var popup2 = ImRaii.Popup($"AddNewPresetBasedOnExisted_{itemConfig.Key}"))
                {
                    if (popup2)
                    {
                        AddNewConfigItemPopup(() =>
                        {
                            var newConfigStr = new ItemKey(itemSelectCombo.SelectedID, newConfigItemHQ).ToString();
                            var newConfig = new ItemConfig
                            {
                                ItemID            = itemSelectCombo.SelectedID,
                                IsHQ              = newConfigItemHQ,
                                ItemName          = itemSelectCombo.SelectedItem.Name.ToString() ?? string.Empty,
                                AbortLogic        = new(itemConfig.Value.AbortLogic),
                                AdjustBehavior    = itemConfig.Value.AdjustBehavior,
                                AdjustValues      = new(itemConfig.Value.AdjustValues),
                                PriceExpected     = itemConfig.Value.PriceExpected,
                                PriceMaximum      = itemConfig.Value.PriceMaximum,
                                PriceMaxReduction = itemConfig.Value.PriceMaxReduction,
                                PriceMinimum      = itemConfig.Value.PriceMinimum,
                                UpshelfCount      = itemConfig.Value.UpshelfCount,
                                AnomalyDropRatio  = itemConfig.Value.AnomalyDropRatio
                            };

                            if (Module.config.ItemConfigs.TryAdd(newConfigStr, newConfig))
                            {
                                Module.SaveConfig(Module.config);
                                ImGui.CloseCurrentPopup();
                            }
                        });
                    }
                }

                if (itemConfig.Value is { ItemID: 0, IsHQ: true })
                    ImGui.Separator();
            }
        }

        private void AddNewConfigItemPopup(Action confirmAction)
        {
            ImGui.SetNextItemWidth(200f * GlobalUIScale);
            itemSelectCombo.DrawRadio();

            ImGui.SameLine();
            ImGui.Checkbox("HQ", ref newConfigItemHQ);

            ImGui.SameLine();
            if (ImGui.Button(GetLoc("Confirm")))
                confirmAction();
        }

        private void ItemConfigEditor()
        {
            childSizeRight.X = ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X;
            using var child = ImRaii.Child("ItemConfigEditorChild", childSizeRight, true);

            if (selectedItemConfig == null) return;

            if (!LuminaGetter.TryGetRow<Item>(selectedItemConfig.ItemID, out var item)) return;

            var itemName = selectedItemConfig.ItemID == 0 ?
                               GetLoc("AutoRetainerWork-PriceAdjust-CommonItemPreset") :
                               item.Name.ToString() ?? string.Empty;

            var itemLogo = ITextureProvider.Instance()
                                           .GetFromGameIcon(
                                               new(
                                                   selectedItemConfig.ItemID == 0 ?
                                                       65002 :
                                                       (uint)item.Icon,
                                                   selectedItemConfig.IsHQ
                                               )
                                           )
                                           .GetWrapOrDefault();
            if (itemLogo == null) return;

            if (!child) return;

            ImGui.Image(itemLogo.Handle, ScaledVector2(48f));

            ImGui.SameLine();

            using (FontManager.Instance().UIFont140.Push())
                ImGui.TextUnformatted(itemName);

            ImGui.SameLine();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (6f * GlobalUIScale));
            ImGui.TextUnformatted(
                selectedItemConfig.IsHQ ?
                    "(HQ)" :
                    string.Empty
            );

            ImGui.Separator();

            using (ImRaii.Group())
            {
                foreach (var behavior in Enum.GetValues<AdjustBehavior>())
                {
                    if (ImGui.RadioButton(GetLoc(behavior), behavior == selectedItemConfig.AdjustBehavior))
                    {
                        selectedItemConfig.AdjustBehavior = behavior;
                        Module.SaveConfig(Module.config);
                    }
                }
            }

            ImGui.SameLine();

            using (ImRaii.Group())
            {
                if (selectedItemConfig.AdjustBehavior == AdjustBehavior.固定值)
                {
                    var originalValue = selectedItemConfig.AdjustValues[AdjustBehavior.固定值];
                    ImGui.SetNextItemWidth(100f * GlobalUIScale);
                    ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-ValueReduction"), ref originalValue);

                    if (ImGui.IsItemDeactivatedAfterEdit())
                    {
                        selectedItemConfig.AdjustValues[AdjustBehavior.固定值] = originalValue;
                        Module.SaveConfig(Module.config);
                    }
                }
                else
                    ImGui.Dummy(new(ImGui.GetTextLineHeightWithSpacing()));

                if (selectedItemConfig.AdjustBehavior == AdjustBehavior.百分比)
                {
                    var originalValue = selectedItemConfig.AdjustValues[AdjustBehavior.百分比];
                    ImGui.SetNextItemWidth(100f * GlobalUIScale);
                    ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-PercentageReduction"), ref originalValue);

                    if (ImGui.IsItemDeactivatedAfterEdit())
                    {
                        selectedItemConfig.AdjustValues[AdjustBehavior.百分比] = Math.Clamp(originalValue, -99, 99);
                        Module.SaveConfig(Module.config);
                    }
                }
                else
                    ImGui.Dummy(new(ImGui.GetTextLineHeightWithSpacing()));
            }

            ImGuiOm.ScaledDummy(10f);

            var originalMin = selectedItemConfig.PriceMinimum;
            ImGui.SetNextItemWidth(200f * GlobalUIScale);
            ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-PriceMinimum"), ref originalMin);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                selectedItemConfig.PriceMinimum = Math.Max(1, originalMin);
                Module.SaveConfig(Module.config);
            }

            ImGui.SameLine();

            using (ImRaii.Disabled(selectedItemConfig.ItemID == 0))
            {
                if (ImGuiOm.ButtonIcon("ObtainBuyingPrice", FontAwesomeIcon.Store, GetLoc("AutoRetainerWork-PriceAdjust-ObtainBuyingPrice")))
                {
                    selectedItemConfig.PriceMinimum = Math.Max(1, (int)GetVendorPrice(item, selectedItemConfig.IsHQ));
                    Module.SaveConfig(Module.config);
                }
            }

            var originalMax = selectedItemConfig.PriceMaximum;
            ImGui.SetNextItemWidth(200f * GlobalUIScale);
            ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-PriceMaximum"), ref originalMax);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                selectedItemConfig.PriceMaximum = Math.Min(int.MaxValue, originalMax);
                Module.SaveConfig(Module.config);
            }

            var originalExpected = selectedItemConfig.PriceExpected;
            ImGui.SetNextItemWidth(200f * GlobalUIScale);
            ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-PriceExpected"), ref originalExpected);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                selectedItemConfig.PriceExpected = Math.Max(originalMin + 1, originalExpected);
                Module.SaveConfig(Module.config);
            }

            ImGui.SameLine();

            using (ImRaii.Disabled(selectedItemConfig.ItemID == 0))
            {
                if (ImGuiOm.ButtonIcon("OpenUniversalis", FontAwesomeIcon.Globe, GetLoc("AutoRetainerWork-PriceAdjust-OpenUniversalis")))
                    Util.OpenLink($"https://universalis.app/market/{selectedItemConfig.ItemID}");
            }

            var originalPriceReduction = selectedItemConfig.PriceMaxReduction;
            ImGui.SetNextItemWidth(200f * GlobalUIScale);
            ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-PriceMaxReduction"), ref originalPriceReduction);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                selectedItemConfig.PriceMaxReduction = Math.Max(0, originalPriceReduction);
                Module.SaveConfig(Module.config);
            }

            var originalUpshelfCount = selectedItemConfig.UpshelfCount;
            ImGui.SetNextItemWidth(200f * GlobalUIScale);
            ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-UpshelfCount"), ref originalUpshelfCount);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                selectedItemConfig.UpshelfCount = originalUpshelfCount;
                Module.SaveConfig(Module.config);
            }

            var originalDropRatio = selectedItemConfig.AnomalyDropRatio;
            ImGui.SetNextItemWidth(200f * GlobalUIScale);
            ImGui.InputInt(GetLoc("AutoRetainerWork-PriceAdjust-AnomalyDropRatio"), ref originalDropRatio);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                selectedItemConfig.AnomalyDropRatio = Math.Clamp(originalDropRatio, 0, 99);
                Module.SaveConfig(Module.config);
            }
            ImGuiOm.TooltipHover(GetLoc("AutoRetainerWork-PriceAdjust-AnomalyDropRatio-Help"));

            ImGuiOm.ScaledDummy(10f);

            using (ImRaii.Group())
            {
                ImGui.SetNextItemWidth(250f * GlobalUIScale);

                using (var combo = ImRaii.Combo("###AddNewLogicConditionCombo", GetAbortConditionName(conditionInput), ImGuiComboFlags.HeightLarge))
                {
                    if (combo)
                    {
                        foreach (var condition in AbortConditions)
                        {
                            if (condition == AbortCondition.无) continue;

                            var isSelected = (conditionInput & condition) == condition;

                            if (ImGui.Selectable(GetLoc(condition), isSelected, ImGuiSelectableFlags.DontClosePopups))
                            {
                                var combinedCondition = conditionInput;
                                if (isSelected)
                                    combinedCondition &= ~condition;
                                else
                                    combinedCondition |= condition;

                                conditionInput = combinedCondition;
                            }
                        }
                    }
                }

                ImGui.SetNextItemWidth(250f * GlobalUIScale);

                using (var combo = ImRaii.Combo("###AddNewLogicBehaviorCombo", GetLoc(behaviorInput), ImGuiComboFlags.HeightLarge))
                {
                    if (combo)
                    {
                        foreach (var behavior in Enum.GetValues<AbortBehavior>())
                        {
                            if (ImGui.Selectable(GetLoc(behavior), behaviorInput == behavior, ImGuiSelectableFlags.DontClosePopups))
                                behaviorInput = behavior;
                        }
                    }
                }
            }

            var groupSize0 = ImGui.GetItemRectSize();

            ImGui.SameLine();

            if (ImGuiOm.ButtonIconWithTextVertical(
                    FontAwesomeIcon.Plus,
                    GetLoc("Add"),
                    groupSize0 with { X = ImGui.CalcTextSize(GetLoc("Add")).X * 2f }
                ))
            {
                if (conditionInput != AbortCondition.无)
                {
                    selectedItemConfig.AbortLogic.TryAdd(conditionInput, behaviorInput);
                    Module.SaveConfig(Module.config);
                }
            }

            ImGui.Separator();

            foreach (var logic in selectedItemConfig.AbortLogic.ToList())
            {
                var origConditionStr = GetAbortConditionName(logic.Key);
                ImGui.SetNextItemWidth(300f * GlobalUIScale);
                ImGui.InputText($"###Condition_{origConditionStr}", ref origConditionStr, 100, ImGuiInputTextFlags.ReadOnly);

                if (ImGui.IsItemClicked())
                    ImGui.OpenPopup($"###ConditionSelectPopup_{origConditionStr}");

                using (var popup = ImRaii.Popup($"###ConditionSelectPopup_{origConditionStr}"))
                {
                    if (popup)
                    {
                        foreach (var condition in AbortConditions)
                        {
                            var isSelected = (logic.Key & condition) == condition;

                            if (ImGui.Selectable(GetLoc(condition), isSelected))
                            {
                                var combinedCondition = logic.Key;
                                if (isSelected)
                                    combinedCondition &= ~condition;
                                else
                                    combinedCondition |= condition;

                                if (!selectedItemConfig.AbortLogic.ContainsKey(combinedCondition))
                                {
                                    var origBehavior = logic.Value;
                                    selectedItemConfig.AbortLogic[combinedCondition] = origBehavior;
                                    selectedItemConfig.AbortLogic.Remove(logic.Key);
                                    Module.SaveConfig(Module.config);
                                }
                            }
                        }
                    }
                }

                ImGui.SameLine();
                ImGui.TextUnformatted("→");

                var origBehaviorStr = GetLoc(logic.Value);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(300f * GlobalUIScale);
                ImGui.InputText($"###Behavior_{origBehaviorStr}", ref origBehaviorStr, 128, ImGuiInputTextFlags.ReadOnly);

                if (ImGui.IsItemClicked())
                    ImGui.OpenPopup($"###BehaviorSelectPopup_{origBehaviorStr}");

                using (var popup = ImRaii.Popup($"###BehaviorSelectPopup_{origBehaviorStr}"))
                {
                    if (popup)
                    {
                        foreach (var behavior in Enum.GetValues<AbortBehavior>())
                        {
                            if (ImGui.Selectable(GetLoc(behavior), behavior == logic.Value))
                            {
                                selectedItemConfig.AbortLogic[logic.Key] = behavior;
                                Module.SaveConfig(Module.config);
                            }
                        }
                    }
                }

                ImGui.SameLine();
                if (ImGuiOm.ButtonIcon($"Delete_{logic.Key}_{logic.Value}", FontAwesomeIcon.TrashAlt, GetLoc("Delete")))
                {
                    selectedItemConfig.AbortLogic.Remove(logic.Key);
                    Module.SaveConfig(Module.config);
                }
            }
        }

        private void OnRetainerSell(AddonEvent type, AddonArgs args)
        {
            if (!ICondition.Instance()[ConditionFlag.OccupiedSummoningBell]) return;

            switch (type)
            {
                case AddonEvent.PostSetup:
                    var slot = InventoryManager.Instance()->GetInventorySlot(
                        AgentRetainer.Instance()->SellItemInventoryType,
                        AgentRetainer.Instance()->SellItemInventorySlot
                    );
                    if (slot == null) return;

                    if (AgentRetainer.Instance()->SellItemInventoryType != InventoryType.RetainerMarket)
                    {
                        var itemConfig = GetItemConfigByItemKey(new(slot->GetBaseItemId(), slot->IsHighQuality()));
                        if (itemConfig.UpshelfCount > 0)
                        {
                            var quantityInput = (AtkComponentNumericInput*)RetainerSell->GetComponentByNodeId(14);
                            if (quantityInput != null)
                                quantityInput->InnerSetValue(itemConfig.UpshelfCount, true, false);
                        }

                        if (Module.config.AutoOnSale)
                        {
                            RetainerSell->Callback(0);
                            return;
                        }

                        if (Module.config.AutoPriceAdjustWhenNewOnSale)
                        {
                            var countInputComponent = (AtkComponentNumericInput*)RetainerSell->GetComponentByNodeId(14);
                            var priceInputComponent = (AtkComponentNumericInput*)RetainerSell->GetComponentByNodeId(10);

                            if (countInputComponent != null &&
                                priceInputComponent != null)
                            {
                                priceInputComponent->SetEnabledState(false);

                                var ownerNode = priceInputComponent->OwnerNode;
                                if (ownerNode == null) return;

                                var parentNode = ownerNode->ParentNode;
                                if (parentNode == null) return;

                                autoPriceAdjustWarningNode = new()
                                {
                                    Size        = new(ownerNode->Width, ownerNode->Height),
                                    Position    = new(ownerNode->X, ownerNode->Y),
                                    TextTooltip = GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale-Warning")
                                };
                                autoPriceAdjustWarningNode.AttachNode(parentNode);
                            }
                        }
                    }

                    var marketButton = RetainerSell->GetComponentButtonById(4);
                    if (marketButton != null)
                    {
                        marketButton->OwnerNode->ClearEvents();

                        openMarketEvent = new((_, _, _, _) => RequestMarketItemData(slot->GetBaseItemId(), true));
                        openMarketEvent.Add(RetainerSell, (AtkResNode*)marketButton->OwnerNode, AtkEventType.ButtonClick);
                    }

                    if (isPriceAdjustAllSameItems)
                    {
                        var confirmButton = RetainerSell->GetComponentButtonById(21);
                        if (confirmButton != null)
                        {
                            confirmButton->OwnerNode->ClearEvents();

                            priceAdjustAllSameEvent = new((_, _, _, _) =>
                            {
                                if (TryGetSameItemSlots(slot->GetBaseItemId(), out var slots))
                                {
                                    foreach (var s in slots)
                                        EnqueuePriceAdjustSlot(s, (uint)AgentRetainer.Instance()->SellItemUnitPrice);
                                }

                                RetainerSell->Close(true);
                                isPriceAdjustAllSameItems = false;
                            });
                            priceAdjustAllSameEvent.Add(RetainerSell, (AtkResNode*)confirmButton->OwnerNode, AtkEventType.ButtonClick);
                        }
                    }
                    break;

                case AddonEvent.PreFinalize:
                    if (taskHelper is not { IsBusy: true })
                        ToggleOverlayIPC?.TryInvokeFunc(false);

                    autoPriceAdjustWarningNode?.Dispose();
                    autoPriceAdjustWarningNode = null;

                    openMarketEvent?.Dispose();
                    openMarketEvent = null;

                    priceAdjustAllSameEvent?.Dispose();
                    priceAdjustAllSameEvent = null;

                    isPriceAdjustAllSameItems = false;
                    break;
            }
        }

        private void OnOfferingReceived(IMarketBoardCurrentOfferings data) =>
            PriceCacheManager.OnOfferingReceived(Module, data);

        private static void OnHistoryReceived(IMarketBoardHistory history) =>
            PriceCacheManager.OnHistoryReceived(history);

        private void MoveToRetainerMarketDetour(
            InventoryManager* manager,
            InventoryType     srcInv,
            ushort            srcSlot,
            InventoryType     dstInv,
            ushort            dstSlot,
            uint              quantity,
            uint              unitPrice)
        {
            var slot = manager->GetInventorySlot(srcInv, srcSlot);
            if (slot == null)
            {
                InvokeOriginal();
                return;
            }

            if (Module.config.AutoPriceAdjustWhenNewOnSale && !PluginConfig.Instance().ConflictKeyBinding.IsPressed())
            {
                MoveToRetainerMarketHook?.Original(manager, srcInv, srcSlot, dstInv, dstSlot, quantity, 9_9999_9999);
                EnqueuePriceAdjustSlot(dstSlot);
                return;
            }

            InvokeOriginal();
            return;

            void InvokeOriginal() =>
                MoveToRetainerMarketHook?.Original(manager, srcInv, srcSlot, dstInv, dstSlot, quantity, unitPrice);
        }

        #endregion

        #region Queue & Dispatch

        internal void EnqueuePriceAdjustAllRetainers()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(PriceAdjustWorker))) return;

            Module.ObtainPlayerRetainers();

            var count = GetValidRetainerCount(x => x is { Available: true, MarketItemCount: > 0 }, out var validRetainers);
            if (count == 0) return;

            validRetainers.ForEach(index =>
            {
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return Module.EnterRetainer(index);
                    },
                    $"选择进入 {index} 号雇员"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return SelectString->IsAddonAndNodesReady() && RetainerManager.Instance()->GetActiveRetainer() != null;
                    },
                    $"等待接收 {index} 号雇员的数据"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return AddonSelectStringEvent.Select(SellInventoryItemsText);
                    },
                    "点击进入出售玩家所持物品列表"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        if (!RetainerSellList->IsAddonAndNodesReady()) return false;

                        var container = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerMarket);
                        if (container == null || !container->IsLoaded) return false;

                        EnqueuePriceAdjustRetainer();
                        return true;
                    },
                    "等待出售品列表界面就绪并接管改价"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        if (!RetainerSellList->IsAddonAndNodesReady()) return false;
                        RetainerSellList->Callback(-1);
                        return true;
                    },
                    "单一雇员改价完成, 退出出售品列表界面"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return LeaveRetainer();
                    },
                    "单一雇员改价完成, 返回至雇员列表界面"
                );
            });
        }

        private void EnqueuePriceAdjustRetainer()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(PriceAdjustWorker))) return;

            var retainer = RetainerManager.Instance()->GetActiveRetainer();
            if (retainer == null || retainer->MarketItemCount <= 0) return;

            var container = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded) return;

            for (ushort i = 0; i < container->Size; i++)
                EnqueuePriceAdjustSlot(i);
        }

        private void EnqueuePriceAdjustSlot(ushort slotIndex, uint forcePrice = 0)
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(PriceAdjustWorker))) return;

            taskHelper.Enqueue(
                () =>
                {
                    var retainer = RetainerManager.Instance()->GetActiveRetainer();
                    if (retainer == null) return;

                    var container = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerMarket);
                    if (container == null || !container->IsLoaded) return;

                    var slot = container->GetInventorySlot(slotIndex);
                    if (slot == null || slot->ItemId == 0) return;
                    var itemID = slot->ItemId;

                    var itemName      = LuminaGetter.GetRow<Item>(itemID)?.Name.ToString() ?? string.Empty;
                    var isItemHQ      = slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
                    var isPriceCached = PriceCacheManager.TryGetPriceCache(itemID, isItemHQ, out var price);

                    if (!isPriceCached)
                    {
                        var isNothingSearched = InfoProxyItemSearch.Instance()->SearchItemId == 0;

                        taskHelper.Enqueue(
                            () =>
                            {
                                if (taskHelper.AbortByConflictKey(Module)) return;
                                RequestMarketItemData(itemID, false);
                            },
                            $"请求雇员 {retainer->NameString} {slotIndex} 号位置处 {itemName} 的市场价格数据",
                            weight: 2
                        );
                        if (isNothingSearched)
                            taskHelper.DelayNext(1000, "初始无数据, 等待 1 秒", 2);
                        taskHelper.Enqueue(
                            () =>
                            {
                                if (taskHelper.AbortByConflictKey(Module)) return true;
                                return IsMarketItemDataReady(itemID);
                            },
                            $"等待 {itemName} 市场价格数据完全到达",
                            weight: 2
                        );
                        taskHelper.Enqueue(
                            () =>
                            {
                                if (taskHelper.AbortByConflictKey(Module)) return;
                                if (!PriceCacheManager.TryGetPriceCache(itemID, isItemHQ, out price))
                                    price = 0;

                                EnqueuePriceAdjustSingleItem(slotIndex, price, forcePrice);
                            },
                            "由单一物品改价接管后续逻辑",
                            weight: 2
                        );
                        return;
                    }

                    taskHelper.Enqueue(() => EnqueuePriceAdjustSingleItem(slotIndex, price, forcePrice), "由单一物品改价接管后续逻辑", weight: 2);
                },
                $"检查当前市场第 {slotIndex} 栏的物品数据, 强制价格: {forcePrice}",
                weight: 1
            );
        }

        /// <summary>
        ///     过滤孤立的异常超低价格，返回合理的当前市场最低参考价
        /// </summary>
        private static uint GetFinalMarketPrice(List<uint> prices, int dropRatioPercent, uint minGap)
        {
            if (prices == null || prices.Count == 0) return 0;
            if (prices.Count == 1) return prices[0];

            var effectiveRatio  = dropRatioPercent <= 0 ? 60 : dropRatioPercent;
            var dropRatio       = Math.Clamp(effectiveRatio, 1, 100) / 100.0;
            var effectiveMinGap = minGap == 0 ? 5U : minGap;
            var skippedCount    = 0;
            for (var i = 0; i < prices.Count - 1; i++)
            {
                var current = prices[i];
                var next    = prices[i + 1];
                if (next == 0) continue;

                var gap = next - current;

                // 如果相邻价格跌幅未达设定阈值或绝对差额小于指定 Gil，说明 current 是合理的起始物价
                if ((double)gap / next < dropRatio || gap < effectiveMinGap)
                    return current;

                // 否则 current 属于孤立超低价，跳过 current 尝试下一个
                skippedCount++;
                if (skippedCount >= 2)
                    return next;
            }

            return prices[^1];
        }

        private void EnqueuePriceAdjustSingleItem(ushort slot, uint marketPrice, uint forcePrice = 0)
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(PriceAdjustWorker))) return;

            var itemMarketData = GetRetainerMarketItem(slot);
            if (itemMarketData == null) return;

            var itemConfig = GetItemConfigByItemKey(itemMarketData.Value.Item);

            var finalMarketPrice = marketPrice;
            if (forcePrice == 0 && itemConfig.AnomalyDropRatio > 0)
            {
                if (PriceCacheManager.TryGetPricesCache(itemMarketData.Value.Item.ItemID, itemMarketData.Value.Item.IsHQ, out var prices))
                {
                    finalMarketPrice = GetFinalMarketPrice(prices, itemConfig.AnomalyDropRatio, 5);
                }
            }

            if (finalMarketPrice != marketPrice && Module.config.SendPriceAdjustProcessMessage)
            {
                var isCN     = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
                var itemLink = CreateSafeItemLink(itemMarketData.Value.Item.ItemID, itemMarketData.Value.Item.IsHQ);
                using var _  = SeStringBuilder.Rent(out var builder);
                if (isCN)
                {
                    builder.Append("检测到 ")
                           .Append(itemLink)
                           .Append($" 存在异常超低价 {marketPrice.ToChineseString()}，已跳过并基于 {finalMarketPrice.ToChineseString()} 进行改价。");
                }
                else
                {
                    builder.Append("Detected abnormal low price ")
                           .Append(marketPrice.ToChineseString())
                           .Append(" for ")
                           .Append(itemLink)
                           .Append($", skipped and adjusted based on {finalMarketPrice.ToChineseString()}.");
                }

                NotifyHelper.Instance().Chat(builder.ToReadOnlySeString());
            }

            var modifiedPrice = forcePrice > 0 ? forcePrice : GetModifiedPrice(itemConfig, finalMarketPrice);

            // 价格为 0
            if (modifiedPrice == 0) return;

            if (IsAnyAbortConditionsMet(
                    itemConfig,
                    itemMarketData.Value.Price,
                    modifiedPrice,
                    itemMarketData.Value.VendorPrice,
                    out var abortCondition,
                    out var abortBehavior
                ))
            {
                NotifyAbortCondition(itemMarketData.Value.Item.ItemID, itemMarketData.Value.Item.IsHQ, abortCondition, finalMarketPrice);
                EnqueueAbortBehavior(abortBehavior);
                return;
            }

            // 价格不变
            if (modifiedPrice == itemMarketData.Value.Price) return;

            SetRetainerMarketItemPrice(slot, modifiedPrice);
            NotifyPriceAdjustSuccessfully(
                itemMarketData.Value.Item.ItemID,
                itemMarketData.Value.Item.IsHQ,
                itemMarketData.Value.Price,
                modifiedPrice
            );
            return;

            void EnqueueAbortBehavior(AbortBehavior behavior)
            {
                if (Module.config.SendPriceAdjustProcessMessage)
                {
                    var isCN    = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
                    using var _ = SeStringBuilder.Rent(out var builder);
                    if (isCN)
                    {
                        builder.Append("执行设定逻辑: ")
                               .PushColorType(67)
                               .Append(GetLoc(behavior))
                               .PopColorType();
                    }
                    else
                    {
                        builder.Append("Logic ")
                               .PushColorType(67)
                               .Append(GetLoc(behavior))
                               .PopColorType()
                               .Append(" executed.");
                    }

                    NotifyHelper.Instance().Chat(builder.ToReadOnlySeString());
                }

                if (behavior == AbortBehavior.无) return;

                switch (behavior)
                {
                    case AbortBehavior.改价至最小值:
                        if (itemMarketData.Value.Price == (uint)itemConfig.PriceMinimum) break;
                        SetRetainerMarketItemPrice(slot, (uint)itemConfig.PriceMinimum);
                        NotifyPriceAdjustSuccessfully(
                            itemMarketData.Value.Item.ItemID,
                            itemMarketData.Value.Item.IsHQ,
                            itemMarketData.Value.Price,
                            (uint)itemConfig.PriceMinimum
                        );
                        break;
                    case AbortBehavior.改价至预期值:
                        if (itemMarketData.Value.Price == (uint)itemConfig.PriceExpected) break;
                        SetRetainerMarketItemPrice(slot, (uint)itemConfig.PriceExpected);
                        NotifyPriceAdjustSuccessfully(
                            itemMarketData.Value.Item.ItemID,
                            itemMarketData.Value.Item.IsHQ,
                            itemMarketData.Value.Price,
                            (uint)itemConfig.PriceExpected
                        );
                        break;
                    case AbortBehavior.改价至最高值:
                        if (itemMarketData.Value.Price == (uint)itemConfig.PriceMaximum) break;
                        SetRetainerMarketItemPrice(slot, (uint)itemConfig.PriceMaximum);
                        NotifyPriceAdjustSuccessfully(
                            itemMarketData.Value.Item.ItemID,
                            itemMarketData.Value.Item.IsHQ,
                            itemMarketData.Value.Price,
                            (uint)itemConfig.PriceMaximum
                        );
                        break;
                    case AbortBehavior.收回至雇员:
                        ReturnRetainerMarketItemToInventory(slot, false);
                        break;
                    case AbortBehavior.收回至背包:
                        ReturnRetainerMarketItemToInventory(slot, true);
                        break;
                    case AbortBehavior.出售至系统商店:
                        taskHelper.Enqueue(() => ReturnRetainerMarketItemToInventory(slot, true), "将物品收回背包, 以待出售", weight: 3);
                        taskHelper.Enqueue(
                            () =>
                            {
                                if (!TrySearchFirstItemInInventory(itemMarketData.Value.Item.ItemID, itemMarketData.Value.Item.IsHQ, out var foundItem) ||
                                    foundItem == null)
                                    return false;

                                return (*foundItem).OpenContext();
                            },
                            "找到物品并打开其右键菜单",
                            weight: 3
                        );
                        taskHelper.Enqueue(() => ContextMenuAddon->IsAddonAndNodesReady(),                       "等待右键菜单出现",  weight: 3);
                        taskHelper.Enqueue(() => AddonContextMenuEvent.Select(LuminaWrapper.GetAddonText(5480)), "出售物品至系统商店", weight: 3);
                        break;
                }
            }
        }

        private ItemConfig GetItemConfigByItemKey(ItemKey key)
        {
            if (Module.config.ItemConfigs.TryGetValue(key.ToString(), out var itemConfig))
                return itemConfig;

            var common = Module.config.ItemConfigs[new ItemKey(0, key.IsHQ).ToString()];
            return new ItemConfig
            {
                ItemID            = key.ItemID,
                IsHQ              = key.IsHQ,
                ItemName          = LuminaGetter.GetRow<Item>(key.ItemID)?.Name.ToString() ?? string.Empty,
                AbortLogic        = common.AbortLogic,
                AdjustBehavior    = common.AdjustBehavior,
                AdjustValues      = common.AdjustValues,
                PriceExpected     = common.PriceExpected,
                PriceMaximum      = common.PriceMaximum,
                PriceMaxReduction = common.PriceMaxReduction,
                PriceMinimum      = common.PriceMinimum,
                UpshelfCount      = common.UpshelfCount,
                AnomalyDropRatio  = common.AnomalyDropRatio,
            };
        }

        #endregion

        #region Adjustment Logic

        private bool ReturnRetainerMarketItemToInventory(ushort slot, bool isInventory)
        {
            if (!Module.retainerThrottler.Throttle("ReturnMarketItemToInventory", 100)) return false;

            var manager = InventoryManager.Instance();
            if (manager == null) return false;

            var container = manager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded) return false;

            var inventoryItem = container->GetInventorySlot(slot);
            if (inventoryItem == null || inventoryItem->ItemId == 0) return true;

            if (isInventory)
                InventoryManager.Instance()->MoveFromRetainerMarketToPlayerInventory(InventoryType.RetainerMarket, slot, (uint)inventoryItem->Quantity);
            else
                InventoryManager.Instance()->MoveFromRetainerMarketToRetainerInventory(InventoryType.RetainerMarket, slot, (uint)inventoryItem->Quantity);
            return false;
        }

        private static bool SetRetainerMarketItemPrice(ushort slot, uint price)
        {
            if (slot >= 20) return false;

            var manager = InventoryManager.Instance();
            if (manager == null) return false;

            manager->SetRetainerMarketPrice((short)slot, price);
            RaptureAtkModule.Instance()->AgentUpdateFlag |= RaptureAtkModule.AgentUpdateFlags.RetainerMarketInventoryUpdate;
            return true;
        }

        private static RetainerMarketItem? GetRetainerMarketItem(ushort slot)
        {
            if (slot >= 20) return null;

            var manager = InventoryManager.Instance();
            if (manager == null) return null;

            var container = manager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded) return null;

            var slotData = container->GetInventorySlot(slot);
            if (slotData == null) return null;

            var item = new ItemKey(slotData->ItemId, slotData->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality));
            var vendorPrice = LuminaGetter.TryGetRow<Item>(item.ItemID, out var itemRow) ?
                                  GetVendorPrice(itemRow, item.IsHQ, slotData->GetMateriaCount()) :
                                  0;
            return new(item, GetRetainerMarketPrice(slot), vendorPrice);
        }

        private static uint GetRetainerMarketPrice(ushort slot)
        {
            if (slot >= 20) return 0;

            var manager = InventoryManager.Instance();
            if (manager == null) return 0;

            return (uint)manager->GetRetainerMarketPrice((short)slot);
        }

        private static void RequestMarketItemData(uint itemID, bool openOverlay = false)
        {
            var info = InfoProxyItemSearch.Instance();
            if (info == null) return;

            if (info->SearchItemId != itemID)
                SearchItemIPC?.TryInvokeFunc(itemID);
            if (openOverlay)
                ToggleOverlayIPC?.TryInvokeFunc(true);
        }

        private static bool IsMarketItemDataReady(uint itemID)
        {
            var proxy = InfoProxyItemSearch.Instance();
            if (proxy == null) return false;

            return proxy->IsFullyReceived(itemID);
        }

        private static bool IsAnyAbortConditionsMet(
            ItemConfig         config,
            uint               origPrice,
            uint               modifiedPrice,
            uint               vendorPrice,
            out AbortCondition conditionMet,
            out AbortBehavior  behaviorNeeded)
        {
            conditionMet   = AbortCondition.无;
            behaviorNeeded = AbortBehavior.无;

            foreach (var condition in PriceCheckConditions.GetAll())
            {
                var hasBehavior = false;

                foreach (var logic in config.AbortLogic)
                {
                    if ((logic.Key & condition.Condition) != condition.Condition) continue;

                    behaviorNeeded = logic.Value;
                    hasBehavior    = true;
                    break;
                }

                if (!hasBehavior || !condition.Predicate(config, origPrice, modifiedPrice, vendorPrice)) continue;

                conditionMet = condition.Condition;
                return true;
            }

            return false;
        }

        private static uint GetVendorPrice(
            Item item,
            bool isHQ,
            byte materiaCount = 0)
        {
            var price = item.PriceLow;
            if (isHQ)
                price = ((price * 11) + 9) / 10;

            if (materiaCount > 0)
                price = ((price * (uint)(materiaCount + 10)) + 9) / 10;

            return price;
        }

        private static uint GetModifiedPrice(ItemConfig config, uint marketPrice)
        {
            if (marketPrice == 0) return 0;

            var calculatedPrice = config.AdjustBehavior switch
            {
                AdjustBehavior.固定值 => (long)marketPrice - config.AdjustValues[AdjustBehavior.固定值],
                AdjustBehavior.百分比 => (long)Math.Round(marketPrice * (1.0 - (config.AdjustValues[AdjustBehavior.百分比] / 100.0))),
                _                   => marketPrice
            };

            return (uint)Math.Clamp(calculatedPrice, 1, 999_999_999);
        }

        private static ReadOnlySeString CreateSafeItemLink(uint itemID, bool isHQ)
        {
            try
            {
                var rawID       = ItemUtil.GetRawId(itemID, isHQ ? ItemKind.Hq : ItemKind.Normal);
                var displayName = ItemUtil.GetItemName(rawID);
                if (displayName.IsEmpty)
                    return $"#{itemID}";

                var textColor     = ItemUtil.GetItemRarityColorType(rawID);
                var textEdgeColor = textColor + 1U;

                using var _ = SeStringBuilder.Rent(out var builder);
                var itemName = builder
                               .PushColorType(textColor)
                               .PushEdgeColorType(textEdgeColor)
                               .Append(displayName)
                               .PopEdgeColorType()
                               .PopColorType()
                               .ToReadOnlySeString();

                itemName = ISeStringEvaluator.Instance().EvaluateFromAddon(371, [itemName]);

                builder.Clear();
                builder.PushLinkItem(rawID)
                       .Append(itemName)
                       .PopLink();

                return builder.ToReadOnlySeString();
            }
            catch
            {
                return $"#{itemID}";
            }
        }

        private void NotifyPriceAdjustSuccessfully(
            uint itemID,
            bool isHQ,
            uint origPrice,
            uint modifiedPrice)
        {
            if (!Module.config.SendPriceAdjustProcessMessage) return;

            var itemLink          = CreateSafeItemLink(itemID, isHQ);
            var priceChangedValue = (long)modifiedPrice - origPrice;

            var priceChangeText = priceChangedValue.ToChineseString();
            if (!priceChangeText.StartsWith('-'))
                priceChangeText = $"+{priceChangeText}";

            var priceChangeRate = origPrice == 0 ? 0 : (double)priceChangedValue / origPrice * 100;
            var priceChangeRateText = priceChangeRate.ToString("+0.##;-0.##", CultureInfo.CurrentCulture) + "%";

            var retainer = RetainerManager.Instance()->GetActiveRetainer();
            var retainerName = retainer != null ? retainer->NameString : string.Empty;

            var isCN    = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
            using var _ = SeStringBuilder.Rent(out var msg);
            if (isCN)
            {
                msg.Append("物品价格修改成功\n物品: ")
                   .Append(itemLink)
                   .Append($"\n雇员: {retainerName}\n原价: {origPrice.ToChineseString()}\n现价: {modifiedPrice.ToChineseString()} ({priceChangeText} / {priceChangeRateText})");
            }
            else
            {
                msg.Append("The asking price has been updated.\nItem: ")
                   .Append(itemLink)
                   .Append($"\nRetainer: {retainerName}\nPrice Before: {origPrice.ToChineseString()}\nPrice Now: {modifiedPrice.ToChineseString()} ({priceChangeText} / {priceChangeRateText})");
            }

            NotifyHelper.Instance().Chat(msg.ToReadOnlySeString());
        }

        private void NotifyAbortCondition(
            uint           itemID,
            bool           isHQ,
            AbortCondition condition,
            uint           marketPrice)
        {
            if (!Module.config.SendPriceAdjustProcessMessage) return;

            var itemLink     = CreateSafeItemLink(itemID, isHQ);
            var retainer     = RetainerManager.Instance()->GetActiveRetainer();
            var retainerName = retainer != null ? retainer->NameString : string.Empty;

            var isCN    = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
            using var _ = SeStringBuilder.Rent(out var msg);
            if (isCN)
            {
                msg.Append("检测到意外情况: ")
                   .PushColorType(60)
                   .Append(GetAbortConditionName(condition))
                   .PopColorType()
                   .Append("\n物品: ")
                   .Append(itemLink)
                   .Append($"\n雇员: {retainerName} [当前市场最低价: {marketPrice.ToChineseString()}]");
            }
            else
            {
                msg.Append("Exception Occurred: ")
                   .PushColorType(60)
                   .Append(GetAbortConditionName(condition))
                   .PopColorType()
                   .Append("\nItem: ")
                   .Append(itemLink)
                   .Append($"\nRetainer: {retainerName} [Current Market Min Price: {marketPrice.ToChineseString()}]");
            }

            NotifyHelper.Instance().Chat(msg.ToReadOnlySeString());
        }

        private static bool TryGetSameItemSlots(uint itemID, out List<ushort> slots)
        {
            slots = [];

            var manager = InventoryManager.Instance();
            if (manager == null) return false;

            var container = manager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded) return false;

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId != itemID) continue;

                slots.Add((ushort)i);
            }

            return slots.Count > 0;
        }

        #endregion

        #region ContextMenu & Addon Hooks

        private class PriceAdjustContextMenuEntry(PriceAdjustWorker worker) : ContextMenuEntry
        {
            public override string Identifier => nameof(AutoRetainerWorkCustom);

            public override IReadOnlyList<ContextMenuItem>? CreateMultiple(ContextMenuOpenedArgs args)
            {
                if (args.Addon is null ||
                    args.Addon->NameString != "RetainerSellList")
                    return null;

                var agent = AgentRetainer.Instance();
                if (agent->ContextMenuIndex   < 0  ||
                    agent->SellListEntryCount == 0 ||
                    agent->ContextMenuIndex   >= agent->SellListEntryCount)
                    return null;

                var manager = InventoryManager.Instance();
                var selectedSellListEntry = agent->SellListEntries[agent->ContextMenuIndex];
                var inventoryItem = manager->GetInventorySlot(
                    InventoryType.RetainerMarket,
                    selectedSellListEntry.InventorySlot
                );
                if (inventoryItem == null) return null;

                var itemID = inventoryItem->GetBaseItemId();
                if (!LuminaGetter.TryGetRow(itemID, out Item _))
                    return null;

                return
                [
                    new()
                    {
                        Name      = GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustPrice"),
                        OnClicked = _ => worker.EnqueuePriceAdjustSlot(inventoryItem->GetSlot())
                    },
                    new()
                    {
                        Name = GetLoc("AutoRetainerWork-PriceAdjust-ManualAdjustPrice-AllSame"),
                        OnClicked = _ =>
                        {
                            worker.isPriceAdjustAllSameItems = true;
                            AgentRetainer.Instance()->OpenRetainerSell(inventoryItem->GetInventoryType(), inventoryItem->GetSlot());
                        }
                    },
                    new()
                    {
                        Name = GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-AllSame"),
                        OnClicked = _ =>
                        {
                            if (TryGetSameItemSlots(itemID, out var slots))
                            {
                                foreach (var slot in slots)
                                    worker.EnqueuePriceAdjustSlot(slot);
                            }
                        }
                    }
                ];
            }
        }

        private class PriceAdjustAddon(PriceAdjustWorker worker) : AttachedAddon("RetainerSellList")
        {
            protected override bool CanOpen =>
                ICondition.Instance()[ConditionFlag.OccupiedSummoningBell];

            public ButtonNode?   PriceAdjustButton         { get; private set; }
            public CheckboxNode? AutoAdjustPriceCheckbox   { get; private set; }
            public CheckboxNode? AutoOnSaleCheckbox        { get; private set; }
            public CheckboxNode? NotifyPriceAdjustCheckbox { get; private set; }

            protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValues)
            {
                var iconRow = new FlexLayoutNode
                {
                    Orientation = LayoutOrientation.Horizontal,
                    Justify     = LayoutJustify.End,
                    ItemSpacing = 2f,
                    Position    = ContentStartPosition + new Vector2(0f, -2f),
                    Size        = new(ContentSize.X, 28f)
                };
                iconRow.AttachNode(this);

                var clearPriceCacheButton = new ButtonNode
                {
                    CircleIcon  = CircleButtonIcon.Refresh,
                    TextTooltip = GetLoc("AutoRetainerWork-PriceAdjust-ClearCache"),
                    Size        = new(28f),
                    OnClick = () =>
                    {
                        PriceCacheManager.ClearCache();
                        NotifyHelper.Toast(GetLoc("AutoRetainerWork-PriceAdjust-CacheCleared"));
                    }
                };
                iconRow.AddNode(clearPriceCacheButton);

                var settingsButton = new ButtonNode
                {
                    CircleIcon  = CircleButtonIcon.Gear,
                    Size        = new(28f),
                    TextTooltip = GetLoc("Settings"),
                    OnClick     = () => ChatManager.Instance().SendCommand("/pdr search AutoRetainerWorkCustom")
                };
                iconRow.AddNode(settingsButton);

                var rootContainer = new FlexLayoutNode
                {
                    Orientation = LayoutOrientation.Vertical,
                    CrossAlign  = LayoutAlignment.Stretch,
                    AutoSize    = LayoutAutoSize.Height,
                    ItemSpacing = 2f,
                    Padding     = LayoutEdges.FromTop(30f),
                    Position    = ContentStartPosition,
                    Width       = ContentSize.X
                };
                rootContainer.AttachNode(this);

                PriceAdjustButton = new()
                {
                    String      = GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-Batch"),
                    Size        = new(rootContainer.Width, 36),
                    TextureType = ButtonTextureType.ButtonB,
                    OnClick = () =>
                    {
                        if (worker.taskHelper != null && worker.taskHelper.IsBusy)
                            worker.taskHelper.Abort();
                        else
                            worker.EnqueuePriceAdjustRetainer();
                    }
                };
                rootContainer.AddNode(PriceAdjustButton);

                var hintText = new TextNode
                {
                    Width     = rootContainer.Width,
                    TextFlags = TextFlags.WordWrap | TextFlags.MultiLine,
                    String    = GetConflictKeyHintText(),
                    FontSize  = 12
                };
                AtkColors.Hint.ApplyTo(hintText);
                hintText.Height = hintText.GetTextDrawSize(false).Y;

                rootContainer.AddNode(hintText);

                rootContainer.AddSpacer(4f);

                var returnToInventory = new ButtonNode
                {
                    String = GetLoc("AutoRetainerWork-PriceAdjust-ReturnAllToInventory"),
                    Size   = new(rootContainer.Width, 28),
                    OnClick = () =>
                    {
                        var container = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerMarket);
                        if (container == null || worker.taskHelper == null) return;

                        for (var i = 0; i < container->Size; i++)
                        {
                            var index = i;
                            worker.taskHelper.Enqueue(
                                () => worker.ReturnRetainerMarketItemToInventory((ushort)index, true),
                                $"将市场中的第{index}栏物品收回至自己"
                            );
                        }
                    }
                };
                returnToInventory.LabelNode.FontSize = 14;
                rootContainer.AddNode(returnToInventory);

                var returnToRetainer = new ButtonNode
                {
                    String = GetLoc("AutoRetainerWork-PriceAdjust-ReturnAllToRetainer"),
                    Size   = new(rootContainer.Width, 28),
                    OnClick = () =>
                    {
                        var container = InventoryManager.Instance()->GetInventoryContainer(InventoryType.RetainerMarket);
                        if (container == null || worker.taskHelper == null) return;

                        for (var i = 0; i < container->Size; i++)
                        {
                            var index = i;
                            worker.taskHelper.Enqueue(
                                () => worker.ReturnRetainerMarketItemToInventory((ushort)index, false),
                                $"将市场中的第{index}栏物品收回至雇员"
                            );
                        }
                    }
                };
                returnToRetainer.LabelNode.FontSize = 14;
                rootContainer.AddNode(returnToRetainer);

                rootContainer.AddSpacer(4f);

                AutoAdjustPriceCheckbox = new()
                {
                    String      = GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale"),
                    TextTooltip = GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustWhenNewOnSale-Help"),
                    Size        = new(rootContainer.Width, 28),
                    IsChecked   = worker.Module.config.AutoPriceAdjustWhenNewOnSale,
                    OnClick = value =>
                    {
                        worker.Module.config.AutoPriceAdjustWhenNewOnSale = value;
                        worker.Module.SaveConfig(worker.Module.config);
                    }
                };
                rootContainer.AddNode(AutoAdjustPriceCheckbox);

                AutoOnSaleCheckbox = new()
                {
                    String      = GetLoc("AutoRetainerWork-PriceAdjust-AutoOnSale"),
                    TextTooltip = GetLoc("AutoRetainerWork-PriceAdjust-AutoOnSale-Help"),
                    Size        = new(rootContainer.Width, 28),
                    IsChecked   = worker.Module.config.AutoOnSale,
                    OnClick = value =>
                    {
                        worker.Module.config.AutoOnSale = value;
                        worker.Module.SaveConfig(worker.Module.config);
                    }
                };
                rootContainer.AddNode(AutoOnSaleCheckbox);

                NotifyPriceAdjustCheckbox = new()
                {
                    String    = GetLoc("AutoRetainerWork-PriceAdjust-SendProcessMessage"),
                    Size      = new(rootContainer.Width, 28),
                    IsChecked = worker.Module.config.SendPriceAdjustProcessMessage,
                    OnClick = value =>
                    {
                        worker.Module.config.SendPriceAdjustProcessMessage = value;
                        worker.Module.SaveConfig(worker.Module.config);
                    }
                };
                rootContainer.AddNode(NotifyPriceAdjustCheckbox);

                iconRow.RecalculateLayout();
                rootContainer.RecalculateLayout();

                SetWindowSize(Size.X, ContentStartPosition.Y + rootContainer.Height + 16f);
            }

            protected override void OnUpdate(AtkUnitBase* addon)
            {
                if (PriceAdjustButton != null)
                {
                    PriceAdjustButton.String = (worker.taskHelper?.IsBusy ?? false) ?
                                                   GetLoc("Stop") :
                                                   GetLoc("AutoRetainerWork-PriceAdjust-AutoAdjustPrice-Batch");
                }

                base.OnUpdate(addon);
            }
        }

        #endregion

        #region PriceCache

        public static class PriceCacheManager
        {
            private const int CACHE_EXPIRATION_MINUTES = 10;
            private static readonly PriceCache CurrentPriceCache = new();
            private static readonly PriceCache HistoryPriceCache = new();
            private static readonly List<uint> EmptyPrices       = [];

            public static void UpdateCache<T>(
                AutoRetainerWorkCustom module,
                PriceCache             cache,
                uint                   itemID,
                IEnumerable<T>         listings,
                Func<T, bool>          isHQSelector,
                Func<T, bool>          onMannequinSelector,
                Func<T, uint>          priceSelector,
                Func<T, ulong>?        retainerSelector = null)
            {
                var filteredListings = listings
                                       .Where(x => !onMannequinSelector(x))
                                       .ToLookup(isHQSelector);

                foreach (var isHQ in new[] { false, true })
                {
                    var items = filteredListings[isHQ];
                    if (retainerSelector != null)
                        items = items.Where(x => !module.playerRetainers.Contains(retainerSelector(x)));

                    var enumerable = items as T[] ?? [.. items];
                    if (enumerable.Length == 0) continue;

                    var sortedPrices = enumerable.Select(priceSelector).Where(p => p > 0).OrderBy(p => p).Take(5).ToList();
                    if (sortedPrices.Count == 0) continue;

                    var cacheKey = CacheKeys.Create(itemID, isHQ);
                    if (!cache.TryGetPrice(cacheKey, out var currentPrice) || sortedPrices[0] <= currentPrice)
                        cache.SetPrices(cacheKey, sortedPrices);
                }
            }

            public static void UpdateHistoryCache<T>(
                PriceCache     cache,
                uint           itemID,
                IEnumerable<T> listings,
                Func<T, bool>  isHQSelector,
                Func<T, bool>  onMannequinSelector,
                Func<T, uint>  priceSelector)
            {
                var filteredListings = listings
                                       .Where(x => !onMannequinSelector(x))
                                       .ToLookup(isHQSelector);

                foreach (var isHQ in new[] { false, true })
                {
                    var items      = filteredListings[isHQ];
                    var enumerable = items as T[] ?? [.. items];
                    if (enumerable.Length == 0) continue;

                    var sortedPrices = enumerable.Select(priceSelector).Where(p => p > 0).OrderBy(p => p).Take(5).ToList();
                    if (sortedPrices.Count == 0) continue;

                    var cacheKey = CacheKeys.Create(itemID, isHQ);
                    if (!cache.TryGetPrice(cacheKey, out var currentPrice) || sortedPrices[0] <= currentPrice)
                        cache.SetPrices(cacheKey, sortedPrices);
                }
            }

            public static void OnOfferingReceived(AutoRetainerWorkCustom module, IMarketBoardCurrentOfferings data)
            {
                if (!data.ItemListings.Any()) return;
                UpdateCache(
                    module,
                    CurrentPriceCache,
                    data.ItemListings[0].ItemId,
                    data.ItemListings,
                    x => x.IsHq,
                    x => x.OnMannequin,
                    x => x.PricePerUnit,
                    x => x.RetainerId
                );
            }

            public static void OnHistoryReceived(IMarketBoardHistory history)
            {
                if (!history.HistoryListings.Any()) return;
                UpdateHistoryCache(
                    HistoryPriceCache,
                    history.ItemId,
                    history.HistoryListings,
                    x => x.IsHq,
                    x => x.OnMannequin,
                    x => x.SalePrice
                );
            }

            public static bool TryGetPriceCache(uint itemID, bool isHQ, out uint price)
            {
                price = 0;
                var cacheKey         = CacheKeys.Create(itemID, isHQ);
                var oppositeCacheKey = CacheKeys.Create(itemID, !isHQ);

                CurrentPriceCache.RemoveExpiredEntries(TimeSpan.FromMinutes(CACHE_EXPIRATION_MINUTES));
                HistoryPriceCache.RemoveExpiredEntries(TimeSpan.FromMinutes(CACHE_EXPIRATION_MINUTES));

                return (CurrentPriceCache.TryGetPrice(cacheKey,         out price) ||
                        CurrentPriceCache.TryGetPrice(oppositeCacheKey, out price) ||
                        HistoryPriceCache.TryGetPrice(cacheKey,         out price) ||
                        HistoryPriceCache.TryGetPrice(oppositeCacheKey, out price)) &&
                       price != 0;
            }

            public static bool TryGetPricesCache(uint itemID, bool isHQ, out List<uint> prices)
            {
                prices = EmptyPrices;
                var cacheKey         = CacheKeys.Create(itemID, isHQ);
                var oppositeCacheKey = CacheKeys.Create(itemID, !isHQ);

                CurrentPriceCache.RemoveExpiredEntries(TimeSpan.FromMinutes(CACHE_EXPIRATION_MINUTES));
                HistoryPriceCache.RemoveExpiredEntries(TimeSpan.FromMinutes(CACHE_EXPIRATION_MINUTES));

                if (CurrentPriceCache.TryGetPrices(cacheKey, out prices) && prices.Count > 0)
                    return true;
                if (CurrentPriceCache.TryGetPrices(oppositeCacheKey, out prices) && prices.Count > 0)
                    return true;
                if (HistoryPriceCache.TryGetPrices(cacheKey, out prices) && prices.Count > 0)
                    return true;
                if (HistoryPriceCache.TryGetPrices(oppositeCacheKey, out prices) && prices.Count > 0)
                    return true;

                return false;
            }

            public static void ClearCache(bool clearCurrent = true, bool clearHistory = true)
            {
                if (clearCurrent)
                    CurrentPriceCache.Clear();
                if (clearHistory)
                    HistoryPriceCache.Clear();
            }

            private static class CacheKeys
            {
                public static string Create(uint itemID, bool isHQ) => $"{itemID}_{(isHQ ? "HQ" : "NQ")}";
            }
        }

        public sealed class PriceCache
        {
            private readonly Dictionary<string, CacheEntry> data = [];
            public DateTime LastUpdateTime { get; private set; } = DateTime.MinValue;

            public void RemoveExpiredEntries(TimeSpan expirationTime)
            {
                var now = StandardTimeManager.Instance().Now;
                var expiredKeys = data
                                  .Where(kvp => now - kvp.Value.LastUpdateTime > expirationTime)
                                  .Select(kvp => kvp.Key)
                                  .ToList();

                foreach (var key in expiredKeys)
                    data.Remove(key);

                if (!data.Any())
                    LastUpdateTime = DateTime.MinValue;
            }

            public bool TryGetPrice(string key, out uint price)
            {
                price = 0;
                if (data.TryGetValue(key, out var entry))
                {
                    price = entry.Price;
                    return true;
                }
                return false;
            }

            public bool TryGetPrices(string key, out List<uint> prices)
            {
                prices = [];
                if (data.TryGetValue(key, out var entry))
                {
                    prices = entry.Prices;
                    return true;
                }
                return false;
            }

            public void SetPrices(string key, List<uint> prices)
            {
                data[key] = new CacheEntry
                {
                    Price          = prices.Count > 0 ? prices[0] : 0,
                    Prices         = prices,
                    LastUpdateTime = StandardTimeManager.Instance().Now
                };
                LastUpdateTime = StandardTimeManager.Instance().Now;
            }

            public void Clear()
            {
                data.Clear();
                LastUpdateTime = DateTime.MinValue;
            }

            private class CacheEntry
            {
                public uint         Price          { get; init; }
                public List<uint>   Prices         { get; init; } = [];
                public DateTime     LastUpdateTime { get; init; }
            }
        }

        #endregion

        #region Constants

        private static readonly string[] SellInventoryItemsText =
        [
            "玩家所持物品",
            "Sell items in your inventory",
            "プレイヤー所持品から",
            "플레이어 소지품에서 선택",
            "Gegenstände aus dem eigenen Inventar verkaufen",
            "Mettre en vente un objet de votre inventaire"
        ];

        #endregion
    }

    #endregion

    #region EntrustDupsWorker

    private class EntrustDupsWorker(AutoRetainerWorkCustom module) : RetainerWorkerBase(module)
    {
        private TaskHelper? taskHelper;

        public override bool DrawConfigCondition() => false;
        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init()
        {
            taskHelper ??= new() { TimeoutMS = 15_000 };

            IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostSetup, "RetainerItemTransferList",     OnEntrustDupsAddons);
            IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostSetup, "RetainerItemTransferProgress", OnEntrustDupsAddons);
        }

        public override void Uninit()
        {
            IAddonLifecycle.Instance().UnregisterListener(OnEntrustDupsAddons);

            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        public override CollapsingHeaderNode CreateOverlayCategory(float width) =>
            CreateOverlayCategory(
                GetLoc("AutoRetainerWork-EntrustDups-Title"),
                width,
                CreateOverlayActionButton(EnqueueRetainersEntrust, () => taskHelper?.Abort(), width)
            );

        private void EnqueueRetainersEntrust()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(EntrustDupsWorker))) return;

            var count = GetValidRetainerCount(x => x.ItemCount > 0, out var validRetainers);
            if (count == 0) return;

            validRetainers.ForEach(index =>
            {
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || Module.EnterRetainer(index),
                    $"选择进入 {index} 号雇员"
                );
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || AddonSelectStringEvent.Select(ItemEntrustWithdrawTexts),
                    "选择道具管理"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (!Module.retainerThrottler.Throttle("AutoRetainerEntrustDups", 100)) return false;
                        if (taskHelper.AbortByConflictKey(Module)) return true;

                        var agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.Retainer);
                        if (agent == null || !agent->IsAgentActive()) return false;
                        AgentId.Retainer.SendEvent(0, 0);
                        return true;
                    },
                    "选择同类道具合并提交"
                );
                taskHelper.DelayNext(500, "等待同类道具合并提交开始");
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || ExitRetainerInventory(),
                    "离开雇员背包界面"
                );
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || LeaveRetainer(),
                    "回到雇员列表"
                );
            });
        }

        private void OnEntrustDupsAddons(AddonEvent type, AddonArgs args)
        {
            if (taskHelper == null || !taskHelper.IsBusy) return;

            switch (args.AddonName)
            {
                case "RetainerItemTransferList":
                    args.Addon.ToStruct()->Callback(1);
                    break;
                case "RetainerItemTransferProgress":
                    taskHelper.Enqueue(
                        () =>
                        {
                            if (taskHelper.AbortByConflictKey(Module)) return true;
                            var addon = RetainerItemTransferProgress;
                            if (!addon->IsAddonAndNodesReady()) return false;

                            var progress = addon->AtkValues[2].Float;

                            if (progress >= 1)
                            {
                                addon->Callback(-2);
                                addon->Close(true);
                                return true;
                            }

                            return false;
                        },
                        "等待同类道具合并提交完成",
                        weight: 2
                    );
                    break;
            }
        }

        private static readonly string[] ItemEntrustWithdrawTexts =
        [
            "道具管理",
            "Entrust or withdraw items",
            "アイテムの受け渡し",
            "아이템 주고받기",
            "Gegenstände übergeben oder entnehmen",
            "Échanger des objets"
        ];
    }

    #endregion

    #region GilsWithdrawWorker

    private class GilsWithdrawWorker(AutoRetainerWorkCustom module) : RetainerWorkerBase(module)
    {
        private TaskHelper? taskHelper;

        public override bool DrawConfigCondition() => false;
        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init() => taskHelper ??= new() { TimeoutMS = 15_000 };

        public override void Uninit()
        {
            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        public override CollapsingHeaderNode CreateOverlayCategory(float width) =>
            CreateOverlayCategory(
                GetLoc("AutoRetainerWork-GilsWithdraw-Title"),
                width,
                CreateOverlayActionButton(EnqueueRetainersGilWithdraw, () => taskHelper?.Abort(), width)
            );

        private void EnqueueRetainersGilWithdraw()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(GilsWithdrawWorker))) return;

            var count = GetValidRetainerCount(x => x.Gil > 0, out var validRetainers);
            if (count == 0) return;

            validRetainers.ForEach(index =>
            {
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || Module.EnterRetainer(index),
                    $"选择进入 {index} 号雇员"
                );
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || AddonSelectStringEvent.Select(GilManageTexts),
                    "选择进入金币管理"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        if (!Bank->IsAddonAndNodesReady()) return false;

                        var gils = AddonBankEvent.RetainerGilAmount;
                        if (gils <= 0)
                            AddonBankEvent.ClickCancel();
                        else
                        {
                            AddonBankEvent.SetNumber((uint)gils);
                            AddonBankEvent.ClickConfirm();
                        }

                        Bank->Close(true);
                        return true;
                    },
                    "取出所有的金币"
                );
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || LeaveRetainer(),
                    "回到雇员列表"
                );
            });
        }

        private static readonly string[] GilManageTexts =
        [
            "金币管理",
            "Gil管理",
            "Entrust or withdraw gil",
            "ギルの受け渡し",
            "길 주고받기",
            "Gil geben oder nehmen",
            "Confier ou récupérer de l'argent"
        ];
    }

    #endregion

    #region GilsShareWorker

    private class GilsShareWorker(AutoRetainerWorkCustom module) : RetainerWorkerBase(module)
    {
        private TaskHelper? taskHelper;

        public override bool DrawConfigCondition() => false;
        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init() => taskHelper ??= new() { TimeoutMS = 15_000 };

        public override void Uninit()
        {
            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        public override CollapsingHeaderNode CreateOverlayCategory(float width) =>
            CreateOverlayCategory(
                GetLoc("AutoRetainerWork-GilsShare-Title"),
                width,
                CreateOverlayActionButton(EnqueueRetainersGilShare, () => taskHelper?.Abort(), width)
            );

        private void EnqueueRetainersGilShare()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(GilsShareWorker))) return;

            var playerGil = LocalPlayerState.GetItemCount(1);

            if (playerGil >= MAX_PLAYER_GIL)
            {
                NotifyHelper.Instance().NotificationWarning(
                    GetLoc("AutoRetainerWork-GilsShare-PlayerGilFull"),
                    Module.Info.Title
                );
                return;
            }

            var retainerManager = RetainerManager.Instance();
            if (retainerManager == null) return;

            var retainerCount = retainerManager->GetRetainerCount();
            if (retainerCount == 0) return;

            var totalGilAmount = 0UL;
            for (var i = 0U; i < retainerCount; i++)
            {
                var retainer = retainerManager->GetRetainerBySortedIndex(i);
                if (retainer != null)
                    totalGilAmount += retainer->Gil;
            }

            var avgAmount = (uint)(totalGilAmount / retainerCount);

            if (avgAmount <= 1)
            {
                NotifyHelper.Instance().NotificationInfo(
                    GetLoc("AutoRetainerWork-GilsShare-NoNeedToShare"),
                    Module.Info.Title
                );
                return;
            }

            var richRetainers = new List<(uint Index, uint Excess)>();
            var poorRetainers = new List<(uint Index, uint Deficit)>();

            for (var i = 0U; i < retainerCount; i++)
            {
                var retainer = retainerManager->GetRetainerBySortedIndex(i);
                if (retainer == null) continue;

                var gil = retainer->Gil;
                if (gil > avgAmount)
                    richRetainers.Add((i, gil - avgAmount));
                else if (gil < avgAmount)
                    poorRetainers.Add((i, avgAmount - gil));
            }

            if (richRetainers.Count == 0)
            {
                NotifyHelper.Instance().NotificationInfo(
                    GetLoc("AutoRetainerWork-GilsShare-NoNeedToShare"),
                    Module.Info.Title
                );
                return;
            }

            var operations    = new List<(uint Index, uint Amount, bool IsWithdraw)>();
            var richIdx       = 0;
            var poorIdx       = 0;
            var pendingExcess = richRetainers[0].Excess;
            var pendingDeficit = poorRetainers.Count > 0 ?
                                     poorRetainers[0].Deficit :
                                     0U;

            while (richIdx < richRetainers.Count || poorIdx < poorRetainers.Count)
            {
                var madeProgress = false;

                while (poorIdx < poorRetainers.Count && playerGil > 0 && pendingDeficit > 0)
                {
                    var amount = Math.Min(playerGil, pendingDeficit);
                    operations.Add((poorRetainers[poorIdx].Index, amount, false));
                    playerGil      -= amount;
                    pendingDeficit -= amount;
                    madeProgress   =  true;

                    if (pendingDeficit == 0)
                    {
                        poorIdx++;
                        if (poorIdx < poorRetainers.Count)
                            pendingDeficit = poorRetainers[poorIdx].Deficit;
                    }
                }

                if (richIdx < richRetainers.Count && pendingExcess > 0)
                {
                    var maxCanHold = MAX_PLAYER_GIL - playerGil;

                    if (maxCanHold > 0)
                    {
                        var amount = Math.Min(pendingExcess, maxCanHold);
                        operations.Add((richRetainers[richIdx].Index, amount, true));
                        playerGil     += amount;
                        pendingExcess -= amount;
                        madeProgress  =  true;

                        if (pendingExcess == 0)
                        {
                            richIdx++;
                            if (richIdx < richRetainers.Count)
                                pendingExcess = richRetainers[richIdx].Excess;
                        }
                    }
                }

                if (!madeProgress) break;
            }

            foreach (var (index, amount, isWithdraw) in operations)
                EnqueueRetainerGilOperation(index, amount, isWithdraw);

            taskHelper.Enqueue(
                () =>
                {
                    NotifyHelper.Instance().NotificationSuccess(
                        GetLoc("AutoRetainerWork-GilsShare-Complete"),
                        Module.Info.Title
                    );
                    return true;
                },
                "发送完成通知"
            );
        }

        private void EnqueueRetainerGilOperation(uint index, uint amount, bool isWithdraw)
        {
            if (taskHelper == null) return;

            taskHelper.Enqueue(
                () => taskHelper.AbortByConflictKey(Module) || Module.EnterRetainer(index),
                $"选择进入 {index} 号雇员"
            );
            taskHelper.Enqueue(
                () => taskHelper.AbortByConflictKey(Module) || AddonSelectStringEvent.Select(GilManageTexts),
                "选择进入金币管理"
            );
            taskHelper.Enqueue(
                () =>
                {
                    if (taskHelper.AbortByConflictKey(Module)) return true;
                    if (!Bank->IsAddonAndNodesReady()) return false;

                    if (!isWithdraw)
                        AddonBankEvent.SwitchMode();

                    AddonBankEvent.SetNumber(amount);
                    AddonBankEvent.ClickConfirm();
                    Bank->Close(true);
                    return true;
                },
                $"{(isWithdraw ? "取出" : "存入")} {amount} 金币 ({index} 号雇员)"
            );
            taskHelper.Enqueue(
                () => taskHelper.AbortByConflictKey(Module) || LeaveRetainer(),
                "回到雇员列表"
            );
        }

        private const uint MAX_PLAYER_GIL = 999_999_999U;

        private static readonly string[] GilManageTexts =
        [
            "金币管理",
            "Gil管理",
            "Entrust or withdraw gil",
            "ギルの受け渡し",
            "길 주고받기",
            "Gil geben oder nehmen",
            "Confier ou récupérer de l'argent"
        ];
    }

    #endregion

    #region RefreshWorker

    private class RefreshWorker(AutoRetainerWorkCustom module) : RetainerWorkerBase(module)
    {
        private TaskHelper? taskHelper;

        public override bool DrawConfigCondition() => false;
        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init() => taskHelper ??= new() { TimeoutMS = 15_000 };

        public override void Uninit()
        {
            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        public override CollapsingHeaderNode CreateOverlayCategory(float width) =>
            CreateOverlayCategory(
                GetLoc("AutoRetainerWork-Refresh-Title"),
                width,
                CreateOverlayActionButton(EnqueueRetainersRefresh, () => taskHelper?.Abort(), width)
            );

        private void EnqueueRetainersRefresh()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(RefreshWorker))) return;

            var count = GetValidRetainerCount(_ => true, out var validRetainers);
            if (count == 0) return;

            validRetainers.ForEach(index =>
            {
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || Module.EnterRetainer(index),
                    $"选择进入 {index} 号雇员"
                );
                taskHelper.Enqueue(
                    () => taskHelper.AbortByConflictKey(Module) || LeaveRetainer(),
                    "回到雇员列表"
                );
            });
        }
    }

    #endregion

    #region TownDispatchWorker

    private class TownDispatchWorker(AutoRetainerWorkCustom module) : RetainerWorkerBase(module)
    {
        private TaskHelper? taskHelper;

        public override bool DrawConfigCondition() => true;
        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init() => taskHelper ??= new() { TimeoutMS = 15_000 };

        public override void Uninit()
        {
            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        public override void DrawConfig()
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(KnownColor.LightSkyBlue.ToVector4(), GetLoc("AutoRetainerWork-Dispatch-Title"));

            var imageState = ImageHelper.Instance().TryGetImage(
                "https://gh.atmoomen.top/StaticAssets/main/DailyRoutines/image/AutoRetainersDispatch-1.png",
                out var imageHandle
            );
            ImGui.SameLine();
            ImGui.TextDisabled(FontAwesomeIcon.InfoCircle.ToIconString());

            if (ImGui.IsItemHovered())
            {
                using (ImRaii.Tooltip())
                {
                    ImGui.TextUnformatted(GetLoc("AutoRetainerWork-Dispatch-Description"));
                    if (imageState && imageHandle != null)
                        ImGui.Image(imageHandle.Handle, imageHandle.Size * 0.8f);
                }
            }

            using var indent = ImRaii.PushIndent();

            if (ImGui.Button(GetLoc("Start")))
                EnqueueRetainersDispatch();

            ImGui.SameLine();
            if (ImGui.Button(GetLoc("Stop")))
                taskHelper?.Abort();
        }

        private void EnqueueRetainersDispatch()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(TownDispatchWorker))) return;

            var addon = (AddonSelectString*)SelectString;
            if (addon == null) return;

            var entryCount = addon->PopupMenu.PopupMenu.EntryCount;
            if (entryCount - 1 <= 0) return;

            for (var i = 0; i < entryCount - 1; i++)
            {
                var tempI = i;
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return AddonSelectStringEvent.Select(tempI);
                    },
                    $"点击第 {tempI} 位雇员, 拉起市场变更请求"
                );
                taskHelper.Enqueue(
                    () =>
                    {
                        if (taskHelper.AbortByConflictKey(Module)) return true;
                        return AddonSelectYesnoEvent.ClickYes();
                    },
                    "确认市场变更"
                );
            }
        }
    }

    #endregion

    #region Config & Models

    public enum AdjustBehavior
    {
        固定值,
        百分比
    }

    [Flags]
    public enum AbortCondition
    {
        无        = 1,
        低于最小值    = 2,
        低于预期值    = 4,
        低于收购价    = 8,
        大于可接受降价值 = 16,
        高于预期值    = 32,
        高于最大值    = 64
    }

    public enum AbortBehavior
    {
        无,
        收回至雇员,
        收回至背包,
        出售至系统商店,
        改价至最小值,
        改价至预期值,
        改价至最高值
    }

    private readonly record struct RetainerMarketItem(
        ItemKey Item,
        uint    Price,
        uint    VendorPrice);

    private class PriceCheckCondition(
        AbortCondition                           condition,
        Func<ItemConfig, uint, uint, uint, bool> predicate)
    {
        public AbortCondition                           Condition { get; } = condition;
        public Func<ItemConfig, uint, uint, uint, bool> Predicate { get; } = predicate;
    }

    private static class PriceCheckConditions
    {
        private static readonly PriceCheckCondition[] Conditions =
        [
            new(
                AbortCondition.高于最大值,
                (cfg, _, modified, _) =>
                    modified > cfg.PriceMaximum
            ),
            new(
                AbortCondition.高于预期值,
                (cfg, _, modified, _) =>
                    modified > cfg.PriceExpected
            ),
            new(
                AbortCondition.大于可接受降价值,
                (cfg, orig, modified, _) =>
                    cfg.PriceMaxReduction > 0          &&
                    orig                  != 999999999 &&
                    orig                  > modified   &&
                    orig - modified       > (uint)cfg.PriceMaxReduction
            ),
            new(
                AbortCondition.低于收购价,
                (_, _, modified, vendorPrice) =>
                    modified <= vendorPrice
            ),
            new(
                AbortCondition.低于最小值,
                (cfg, _, modified, _) =>
                    modified < cfg.PriceMinimum
            ),
            new(
                AbortCondition.低于预期值,
                (cfg, _, modified, _) =>
                    modified < cfg.PriceExpected
            )
        ];

        public static IEnumerable<PriceCheckCondition> GetAll() => Conditions;
    }

    public class Config : ModuleConfig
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

        public float MarketItemsWindowFontScale    = 0.8f;
        public bool  SendPriceAdjustProcessMessage = true;
    }

    public class ItemKey
    (
        uint itemID,
        bool isHQ
    ) : IEquatable<ItemKey>
    {
        public uint ItemID { get; } = itemID;
        public bool IsHQ   { get; } = isHQ;

        public bool Equals(ItemKey? other)
        {
            if (other is null || GetType() != other.GetType()) return false;
            return ItemID == other.ItemID && IsHQ == other.IsHQ;
        }

        public override string ToString() => $"{ItemID}_{(IsHQ ? "HQ" : "NQ")}";
        public override bool Equals(object? obj) => Equals(obj as ItemKey);
        public override int GetHashCode() => HashCode.Combine(ItemID, IsHQ);

        public static bool operator ==(ItemKey? lhs, ItemKey? rhs)
        {
            if (lhs is null) return rhs is null;
            return lhs.Equals(rhs);
        }

        public static bool operator !=(ItemKey? lhs, ItemKey? rhs) => !(lhs == rhs);
    }

    public class ItemConfig : IEquatable<ItemConfig>
    {
        public ItemConfig() { }
        public ItemConfig(uint itemID, bool isHQ)
        {
            ItemID   = itemID;
            IsHQ     = isHQ;
            ItemName = itemID == 0 ?
                           GetLoc("AutoRetainerWork-PriceAdjust-CommonItemPreset") :
                           LuminaGetter.GetRow<Item>(ItemID)?.Name.ToString() ?? string.Empty;
        }

        public uint   ItemID   { get; init; }
        public bool   IsHQ     { get; init; }
        public string ItemName { get; init; } = string.Empty;

        public AdjustBehavior AdjustBehavior { get; set; } = AdjustBehavior.固定值;
        public Dictionary<AdjustBehavior, int> AdjustValues { get; set; } = new()
        {
            { AdjustBehavior.固定值, 1 },
            { AdjustBehavior.百分比, 10 }
        };

        public int PriceMinimum { get; set; } = 100;
        public int PriceMaximum { get; set; } = 100000000;
        public int PriceExpected { get; set; } = 200;
        public int PriceMaxReduction { get; set; }
        public int UpshelfCount { get; set; }
        public int AnomalyDropRatio { get; set; } = 60;

        public Dictionary<AbortCondition, AbortBehavior> AbortLogic { get; set; } = [];

        public bool Equals(ItemConfig? other)
        {
            if (other is null || GetType() != other.GetType()) return false;
            return ItemID == other.ItemID && IsHQ == other.IsHQ;
        }

        public override bool Equals(object? obj) => Equals(obj as ItemConfig);
        public override int GetHashCode() => HashCode.Combine(ItemID, IsHQ);

        public static bool operator ==(ItemConfig? lhs, ItemConfig? rhs)
        {
            if (lhs is null) return rhs is null;
            return lhs.Equals(rhs);
        }

        public static bool operator !=(ItemConfig? lhs, ItemConfig? rhs) => !(lhs == rhs);
    }

    #endregion

    #region Localizations & Dictionaries

    private static string GetConflictKeyHintText()
    {
        var isCN = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
        return isCN
                   ? $"※按住{PluginConfig.Instance().ConflictKeyBinding}即可打断操作。"
                   : $"※Hold {PluginConfig.Instance().ConflictKeyBinding} to interrupt the action.";
    }

    private static string GetLoc(string key)
    {
        var isCN = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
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
            ("AutoRetainerWork-GilsShare-PlayerGilFull", true) => "玩家金币已满, 无法进行平分",
            ("AutoRetainerWork-GilsShare-PlayerGilFull", false) => "It's unable to half the gils since the gil cap has been reached.",
            ("AutoRetainerWork-GilsShare-NoNeedToShare", true) => "当前雇员金币无需平分",
            ("AutoRetainerWork-GilsShare-NoNeedToShare", false) => "No need to half the gils.",
            ("AutoRetainerWork-GilsShare-Complete", true) => "雇员金币平分已完成",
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
            ("AutoRetainerWork-PriceAdjust-OpenUniversalis", true) => "打开 Universalis",
            ("AutoRetainerWork-PriceAdjust-OpenUniversalis", false) => "Access Universalis",

            _ => key
        };
    }

    private static string GetLoc(AdjustBehavior behavior)
    {
        var isCN = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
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
        var isCN = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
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
        var isCN = IClientState.Instance().ClientLanguage == Dalamud.Game.ClientLanguage.ChineseSimplified;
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
            (AbortBehavior.出售至系统商店, true) => "出售至系统商店",
            (AbortBehavior.出售至系统商店, false) => "Sell To NPC Vendor",
            _ => behavior.ToString()
        };
    }

    private static readonly AbortCondition[] AbortConditions = Enum.GetValues<AbortCondition>();

    #endregion
}
