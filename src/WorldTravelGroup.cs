#nullable enable

using System.Numerics;
using AddonToolkit.Classes;
using AddonToolkit.Enums;
using AddonToolkit.Nodes;
using AddonToolkit.Styles;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;
using OmenTools.Info.Lumina;
using OmenTools.Interop.Game.Lumina;
using AgentWorldTravel = FFXIVClientStructs.Expansion.FFXIV.Client.UI.Agent.AgentWorldTravel;

namespace DailyRoutines.ModulesPublic;

internal unsafe class WorldTravelGroup : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "“跨界传送”大区分组" :
                    "World Travel Data Center Grouping",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "优化原生“跨界传送”界面，在窗口内按国服原四大区（陆行鸟、莫古力、猫小胖、豆豆柴）四列分组显示全部服务器，便于快速查找并直接发起传送。" :
                          "Optimizes the native World Travel window by grouping all CN worlds into four data center columns while preserving the native layout and confirmation flow.",
        Category  = ModuleCategory.Interface,
        Author    = ["nynpsu"],
        ReportURL = "https://github.com/kyroli/DailyRoutines.LocalModules/issues"
    };

    public override ModuleBehaviour Behaviour { get; } = new() { CNOnly = true };

    public override string ModuleName => nameof(WorldTravelGroup);

    private const string AddonName            = "WorldTravelSelect";
    private const uint   NoticePaneNodeID     = 22;
    private const float  NoticeOrigY          = 42f;
    private const ushort NoticeOrigHeight     = 490;
    private const float  NoticeTargetY        = 316f;
    private const ushort NoticeTargetHeight   = 216;
    private const uint   ReasonAvailable      = 0u;
    private const uint   ReasonCurrentWorld   = 1u;
    private const uint   ReasonUnavailable    = 2u;
    private const uint   ReasonLogMessageMask = 0x8000_0000u;

    private WorldMeta[] worldMetas       = [];
    private WorldSlot[] slots            = [];
    private string[]    cachedDCNames    = [];
    private string[]    cachedWorldNames = [];

    private CustomEventListener? sharedEventListener;
    private ResNode?          rootContainer;
    private NineGridNode?     hoverHighlight;
    private SeparatorNode?    noticeDivider;
    private ReadOnlySeString  currentWorldTooltip;
    private ReadOnlySeString  unavailableTooltip;
    private ReadOnlySeString  homeWorldLabel;
    private ushort            homeLabelWorldID;
    private int               hoveredSlotIndex = -1;
    private ushort            attachedAddonID;
    private bool              isModified;

    protected override void Init()
    {
        var dcWorlds   = Sheets.CNDataCenterWorlds;
        var worldCount = 0;

        cachedDCNames = new string[dcWorlds.Length];
        for (var col = 0; col < dcWorlds.Length; col++)
        {
            cachedDCNames[col]  = LuminaWrapper.GetDataCenterName(dcWorlds[col].DataCenterID);
            worldCount         += dcWorlds[col].WorldIDs.Length;
        }

        worldMetas       = new WorldMeta[worldCount];
        slots            = new WorldSlot[worldCount];
        cachedWorldNames = new string[worldCount];

        var index = 0;
        for (var col = 0; col < dcWorlds.Length; col++)
        {
            var worldIDs = dcWorlds[col].WorldIDs;
            for (var row = 0; row < worldIDs.Length; row++)
            {
                var worldID = (ushort)worldIDs[row];
                worldMetas[index]       = new WorldMeta(worldID, (byte)col, (byte)row);
                cachedWorldNames[index] = LuminaWrapper.GetWorldName(worldID);
                index++;
            }
        }

        currentWorldTooltip = ISeStringEvaluator.Instance().EvaluateFromLogMessage(9407);
        unavailableTooltip  = LuminaWrapper.GetAddonText(12515);

        sharedEventListener = new CustomEventListener(OnNativeEvent);

        var lifecycle = IAddonLifecycle.Instance();
        lifecycle.RegisterListener(AddonEvent.PostSetup,           AddonName, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PostRefresh,         AddonName, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, AddonName, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PreFinalize,         AddonName, OnAddonEvent);

        if (WorldTravelSelect->IsAddonAndNodesReady())
            SyncAddon(WorldTravelSelect);
    }

    protected override void Uninit()
    {
        IAddonLifecycle.Instance().UnregisterListener(OnAddonEvent);

        var addon = WorldTravelSelect;
        if (addon != null && addon->RootNode != null)
            FinalizeAddon(addon);
        else
            DisposeCustomNodes();

        sharedEventListener?.Dispose();
        sharedEventListener = null;
    }

    private void OnAddonEvent
    (
        AddonEvent eventType,
        AddonArgs  args
    )
    {
        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon == null)
            return;

        switch (eventType)
        {
            case AddonEvent.PostSetup:
                SyncAddon(addon);
                break;

            case AddonEvent.PostRefresh or AddonEvent.PostRequestedUpdate when args.Addon.IsReady:
                SyncAddon(addon);
                break;

            case AddonEvent.PreFinalize:
                FinalizeAddon(addon);
                break;
        }
    }

    private void SyncAddon(AtkUnitBase* addon)
    {
        if (addon->RootNode == null)
            return;

        SetLeftListVisible(addon, false);
        SetNoticePaneBounds(addon, NoticeTargetY, NoticeTargetHeight);
        isModified = true;

        EnsureCustomNodes(addon);
        UpdateWorldStates();
    }

    private void FinalizeAddon(AtkUnitBase* addon)
    {
        DisposeCustomNodes();

        if (isModified && addon->RootNode != null)
        {
            SetLeftListVisible(addon, true);
            SetNoticePaneBounds(addon, NoticeOrigY, NoticeOrigHeight);
        }

        isModified = false;
    }

    private static void SetLeftListVisible
    (
        AtkUnitBase* addon,
        bool         visible
    )
    {
        if (addon->GetNodeById(19) is var headerNode && headerNode != null && headerNode->IsVisible() != visible)
            headerNode->ToggleVisibility(visible);

        if (addon->GetNodeById(20) is var listNode && listNode != null && listNode->IsVisible() != visible)
            listNode->ToggleVisibility(visible);
    }

    private static void SetNoticePaneBounds
    (
        AtkUnitBase* addon,
        float        y,
        ushort       height
    )
    {
        var noticeNode = (AtkComponentNode*)addon->GetNodeById(NoticePaneNodeID);
        if (noticeNode == null || noticeNode->Component == null)
            return;

        if (MathF.Abs(noticeNode->Y - y) < 0.5f && noticeNode->Height == height)
            return;

        ref var uld        = ref noticeNode->Component->UldManager;
        var     clipHeight = (ushort)(height - 20);
        var     scrollNode = uld.SearchNodeByID<AtkComponentNode>(9);
        var     scrollBar  = scrollNode != null ?
                                 (AtkComponentScrollBar*)scrollNode->Component :
                                 null;

        noticeNode->SetYFloat(y);
        noticeNode->SetHeight(height);

        if (uld.SearchNodeById(4) is var clipNode && clipNode != null)
            clipNode->SetHeight(clipHeight);

        if (uld.SearchNodeById(8) is var imageNode && imageNode != null)
            imageNode->SetHeight(clipHeight);

        if (uld.SearchNodeById(7) is var collisionNode && collisionNode != null)
            collisionNode->SetHeight(clipHeight);

        if (uld.SearchNodeById(3) is var fadeNode && fadeNode != null)
            fadeNode->SetYFloat(height - 40f);

        if (scrollNode != null)
            scrollNode->SetHeight(height);

        if (scrollBar != null)
        {
            if (scrollBar->TrackNode != null)
                scrollBar->TrackNode->SetHeight(height);

            scrollBar->ScrollbarLength = (short)height;
            scrollBar->SetContentNode(scrollBar->ContentNode, scrollBar->ContentCollisionNode, clipHeight);
        }

        addon->UpdateCollisionNodeList(false);
    }

    private void EnsureCustomNodes(AtkUnitBase* addon)
    {
        if (rootContainer != null)
            return;

        var headerTextColor    = new Vector4(216f / 255f, 187f / 255f, 125f / 255f, 1f);
        var headerOutlineColor = new Vector4(0f, 0f, 0f, 1f);
        var nativeHeader       = (AtkTextNode*)addon->GetNodeById(8);

        if (nativeHeader != null && nativeHeader->Type == NodeType.Text)
        {
            headerTextColor    = nativeHeader->TextColor.ToVector4();
            headerOutlineColor = nativeHeader->EdgeColor.ToVector4();
        }

        rootContainer = new ResNode
        {
            Position  = new(256f, 44f),
            Size      = new(504f, 260f),
            NodeFlags = NodeFlags.Visible | NodeFlags.Enabled | NodeFlags.EmitsEvents
        };
        rootContainer.AttachNode(addon, NodePosition.AsLastChild);

        hoverHighlight = new NineGridNode
        {
            Size      = new(120f, 26f),
            IsVisible = false
        };
        hoverHighlight.NineGrid = hoverHighlight.ResolvedStyle.GetButtonSpec(ButtonStyle.ListItem).Background;
        hoverHighlight.AttachNode(rootContainer, NodePosition.AsLastChild);

        for (var col = 0; col < cachedDCNames.Length; col++)
        {
            var colX = col * 128f;

            var header = new TextNode
            {
                Position         = new(colX + 8f, 0f),
                Size             = new(112f, 22f),
                AlignmentType    = AlignmentType.Left,
                FontSize         = 16,
                TextFlags        = TextFlags.Emboss,
                TextColor        = headerTextColor,
                TextOutlineColor = headerOutlineColor,
                String           = cachedDCNames[col]
            };
            header.AttachNode(rootContainer, NodePosition.AsLastChild);

            var separator = new SeparatorNode(SeparatorKind.Solid)
            {
                Position = new(colX + 8f, 26f),
                Size     = new(104f, 2f),
                Alpha    = 0.65f
            };
            separator.AttachNode(rootContainer, NodePosition.AsLastChild);
        }

        for (var i = 0; i < worldMetas.Length; i++)
        {
            var meta = worldMetas[i];
            var colX = meta.Col * 128f;
            var rowY = 34f + (meta.Row * 28f);

            var textNode = new TextNode
            {
                Position            = new(colX + 8f, rowY),
                Size                = new(112f, 26f),
                Role                = UITextRole.Body,
                AlignmentType       = AlignmentType.Left,
                FontSize            = 14,
                ShowClickableCursor = true
            };
            textNode.AddTextFlags(TextFlags.Ellipsis);
            textNode.AttachNode(rootContainer, NodePosition.AsLastChild);

            var resNode = textNode.ResNode;
            resNode->NodeFlags |= NodeFlags.Enabled | NodeFlags.HasCollision | NodeFlags.RespondToMouse | NodeFlags.EmitsEvents;
            if (sharedEventListener != null)
            {
                resNode->AtkEventManager.RegisterEvent(AtkEventType.MouseOver,  (uint)i, resNode, &resNode->AtkEventTarget, sharedEventListener, false);
                resNode->AtkEventManager.RegisterEvent(AtkEventType.MouseOut,   (uint)i, resNode, &resNode->AtkEventTarget, sharedEventListener, false);
                resNode->AtkEventManager.RegisterEvent(AtkEventType.MouseClick, (uint)i, resNode, &resNode->AtkEventTarget, sharedEventListener, false);
            }

            slots[i] = new WorldSlot
            {
                WorldID       = meta.WorldID,
                HighlightPos  = new(colX, rowY),
                TextNode      = textNode,
                LastHomeWorld = ushort.MaxValue,
                LastReasonKey = uint.MaxValue
            };
        }

        noticeDivider = new SeparatorNode(SeparatorKind.Solid)
        {
            Position = new(264f, 308f),
            Size     = new(492f, 4f),
            Alpha    = 0.85f
        };
        noticeDivider.AttachNode(addon, NodePosition.AsLastChild);

        attachedAddonID  = addon->Id;
        hoveredSlotIndex = -1;
        addon->UpdateCollisionNodeList(false);
    }

    private void DisposeCustomNodes()
    {
        if (hoveredSlotIndex >= 0 && attachedAddonID != 0)
            AtkStage.Instance()->TooltipManager.HideTooltip(attachedAddonID);

        hoveredSlotIndex = -1;
        attachedAddonID  = 0;

        for (var i = 0; i < slots.Length; i++)
        {
            var resNode = slots[i].TextNode?.ResNode;
            if (resNode != null && sharedEventListener != null)
                resNode->AtkEventManager.UnregisterEvent(AtkEventType.UnregisterAll, 0, sharedEventListener, false);

            slots[i] = default;
        }

        noticeDivider?.Dispose();
        noticeDivider  = null;
        hoverHighlight = null;
        rootContainer?.Dispose();
        rootContainer = null;
    }

    private void UpdateWorldStates()
    {
        var agent = AgentWorldTravel.Instance();
        if (agent == null)
            return;

        var allWorlds        = agent->AllWorldsSpan;
        var currentWorld     = (ushort)GameState.CurrentWorld;
        var currentHomeWorld = (ushort)GameState.HomeWorld;

        for (var i = 0; i < slots.Length; i++)
        {
            ref var slot = ref slots[i];
            if (slot.TextNode == null)
                continue;

            if (slot.LastHomeWorld != currentHomeWorld)
            {
                if (slot.WorldID == currentHomeWorld)
                {
                    if (homeLabelWorldID != currentHomeWorld || homeWorldLabel.IsEmpty)
                    {
                        homeWorldLabel = Lumina.Text.SeStringBuilder.Build(
                            cachedWorldNames[i],
                            static (sb, name) => sb.Append(name).Append(" ").AppendIcon(BitmapFontIcon.CrossWorld)
                        );
                        homeLabelWorldID = currentHomeWorld;
                    }

                    slot.TextNode.String = homeWorldLabel;
                }
                else
                    slot.TextNode.String = cachedWorldNames[i];

                slot.LastHomeWorld = currentHomeWorld;
            }

            AgentWorldTravel.World entry = default;
            var                    found = false;

            for (var j = 0; j < allWorlds.Length; j++)
            {
                if (allWorlds[j].WorldID != slot.WorldID)
                    continue;

                entry = allWorlds[j];
                found = true;
                break;
            }

            uint             reasonKey;
            ReadOnlySeString tooltip;

            if (slot.WorldID == currentWorld)
            {
                reasonKey = ReasonCurrentWorld;
                tooltip   = currentWorldTooltip;
            }
            else if (!found || (entry.Flags & 1) == 0)
            {
                reasonKey = ReasonUnavailable;
                tooltip   = unavailableTooltip;
            }
            else if (entry.LogMessageID != 0)
            {
                reasonKey = ReasonLogMessageMask | entry.LogMessageID;
                tooltip = slot.LastReasonKey == reasonKey ?
                              slot.Tooltip :
                              ISeStringEvaluator.Instance().EvaluateFromLogMessage(entry.LogMessageID);
            }
            else
            {
                reasonKey = ReasonAvailable;
                tooltip   = default;
            }

            if (slot.LastReasonKey == reasonKey)
                continue;

            slot.LastReasonKey          = reasonKey;
            slot.Tooltip                = tooltip;
            var isAvailable             = reasonKey == ReasonAvailable;
            slot.TextNode.MultiplyColor = new(isAvailable ? 1f : 0.55f);
            slot.TextNode.Alpha         = isAvailable ? 1f : 0.65f;
        }
    }

    private void HandleSlotEvent
    (
        AtkEventType eventType,
        int          slotIndex,
        byte         buttonID
    )
    {
        ref var slot = ref slots[slotIndex];

        switch (eventType)
        {
            case AtkEventType.MouseOver:
                if (hoverHighlight != null)
                {
                    hoverHighlight.Position  = slot.HighlightPos;
                    hoverHighlight.Alpha     = slot.Tooltip.IsEmpty ? 1f : 0.45f;
                    hoverHighlight.IsVisible = true;
                }

                hoveredSlotIndex = slotIndex;

                if (!slot.Tooltip.IsEmpty)
                    AtkStage.Instance()->TooltipManager.ShowTooltip(attachedAddonID, null, slot.Tooltip);
                else
                    AtkStage.Instance()->TooltipManager.HideTooltip(attachedAddonID);
                break;

            case AtkEventType.MouseOut:
                if (hoveredSlotIndex != slotIndex)
                    break;

                hoveredSlotIndex = -1;
                if (hoverHighlight != null)
                    hoverHighlight.IsVisible = false;

                AtkStage.Instance()->TooltipManager.HideTooltip(attachedAddonID);
                break;

            case AtkEventType.MouseClick:
                if (buttonID != 0)
                    break;

                UIGlobals.PlaySoundEffect(1);
                OnWorldClick(slot.WorldID);
                break;
        }
    }

    private void OnWorldClick(ushort worldID)
    {
        var addon = WorldTravelSelect;
        var agent = AgentWorldTravel.Instance();
        if (addon == null || agent == null)
            return;

        UpdateWorldStates();

        var worlds = agent->WorldsSpan;
        for (var i = 2; i < worlds.Length; i++)
        {
            if (worlds[i].WorldID == worldID)
            {
                addon->CallbackNoUpdate(0, i);
                return;
            }
        }

        if (worldID == GameState.HomeWorld && worldID != GameState.CurrentWorld)
            addon->CallbackNoUpdate(2, 0);
    }

    private void OnNativeEvent
    (
        AtkEventListener* thisPtr,
        AtkEventType      eventType,
        int               eventParam,
        AtkEvent*         eventObject,
        AtkEventData*     data
    )
    {
        if ((uint)eventParam >= slots.Length)
            return;

        HandleSlotEvent(eventType, eventParam, data != null ? data->MouseData.ButtonId : (byte)0);
    }

    private readonly record struct WorldMeta(ushort WorldID, byte Col, byte Row);

    private struct WorldSlot
    {
        public ushort           WorldID;
        public Vector2          HighlightPos;
        public TextNode?        TextNode;
        public ReadOnlySeString Tooltip;
        public ushort           LastHomeWorld;
        public uint             LastReasonKey;
    }
}
