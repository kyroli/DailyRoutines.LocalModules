#nullable enable

using System.Numerics;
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
using OmenTools.Info.Game.Data;
using OmenTools.Interop.Game.Lumina;
using OmenTools.Interop.Game.Models;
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

    private WorldMeta[] worldMetas       = [];
    private WorldSlot[] slots            = [];
    private string[]    cachedDCNames    = [];
    private string[]    cachedWorldNames = [];

    private ResNode?         rootContainer;
    private NineGridNode?    hoverHighlight;
    private SeparatorNode?   noticeDivider;
    private ReadOnlySeString currentWorldTooltip;
    private ReadOnlySeString unavailableTooltip;
    private ReadOnlySeString homeWorldLabel;
    private ushort           homeLabelWorldID;
    private int              hoveredSlotIndex = -1;
    private bool             isModified;

    #region Lifecycle

    protected override void Init()
    {
        var dcWorlds   = Worlds.CNDataCenterWorlds;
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

        currentWorldTooltip = ISeStringEvaluator.Instance().EvaluateFromLogMessage(LOG_MESSAGE_CURRENT_WORLD);
        unavailableTooltip  = LuminaWrapper.GetAddonTextSeString(ADDON_TEXT_UNAVAILABLE);

        var lifecycle = IAddonLifecycle.Instance();
        lifecycle.RegisterListener(AddonEvent.PostSetup,           ADDON_NAME, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PostRefresh,         ADDON_NAME, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, ADDON_NAME, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PreFinalize,         ADDON_NAME, OnAddonEvent);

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

        isModified       = false;
        homeLabelWorldID = 0;
        homeWorldLabel   = default;
    }

    #endregion

    #region Addon Layout & Nodes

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
        SetNoticePaneBounds(addon, NOTICE_TARGET_Y, NOTICE_TARGET_HEIGHT);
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
            SetNoticePaneBounds(addon, NOTICE_ORIG_Y, NOTICE_ORIG_HEIGHT);
        }

        isModified = false;
    }

    private static void SetLeftListVisible
    (
        AtkUnitBase* addon,
        bool         visible
    )
    {
        if (addon->GetNodeById(LEFT_HEADER_NODE_ID) is var headerNode && headerNode != null && headerNode->IsVisible() != visible)
            headerNode->ToggleVisibility(visible);

        if (addon->GetNodeById(LEFT_LIST_NODE_ID) is var listNode && listNode != null && listNode->IsVisible() != visible)
            listNode->ToggleVisibility(visible);
    }

    private static void SetNoticePaneBounds
    (
        AtkUnitBase* addon,
        float        y,
        ushort       height
    )
    {
        var noticeNode = (AtkComponentNode*)addon->GetNodeById(NOTICE_PANE_NODE_ID);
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
        if (rootContainer != null && rootContainer.ResNode != null && rootContainer.ParentAddon == addon)
            return;

        if (rootContainer != null)
            DisposeCustomNodes();

        var headerTextColor    = new Vector4(216f / 255f, 187f / 255f, 125f / 255f, 1f);
        var headerOutlineColor = new Vector4(0f, 0f, 0f, 1f);
        var nativeHeader       = (AtkTextNode*)addon->GetNodeById(NATIVE_HEADER_NODE_ID);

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
            var colX = col * COLUMN_STRIDE;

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
            var colX = meta.Col * COLUMN_STRIDE;
            var rowY = ROW_START_Y + (meta.Row * ROW_STRIDE);

            var textNode = new TextNode
            {
                Position            = new(colX + 8f, rowY),
                Size                = new(112f, 26f),
                Role                = UITextRole.Body,
                AlignmentType       = AlignmentType.Left,
                FontSize            = 14,
                ShowClickableCursor = false
            };
            textNode.AddTextFlags(TextFlags.Ellipsis);
            textNode.AttachNode(rootContainer, NodePosition.AsLastChild);

            var slotIndex = i;
            textNode.AddNodeFlags(NodeFlags.Enabled);
            textNode.AddEvent(AtkEventType.MouseOver,  () => OnSlotMouseOver(slotIndex));
            textNode.AddEvent(AtkEventType.MouseOut,   () => OnSlotMouseOut(slotIndex));
            textNode.AddEvent(AtkEventType.MouseClick, args => OnSlotClick(slotIndex, args));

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

        hoveredSlotIndex = -1;
        addon->UpdateCollisionNodeList(false);
    }

    private void DisposeCustomNodes()
    {
        if (hoveredSlotIndex >= 0 && hoveredSlotIndex < slots.Length)
            slots[hoveredSlotIndex].TextNode?.HideTooltip();

        hoveredSlotIndex = -1;
        Array.Clear(slots);

        noticeDivider?.Dispose();
        noticeDivider  = null;
        hoverHighlight = null;
        rootContainer?.Dispose();
        rootContainer = null;
    }

    #endregion

    #region World State & Interaction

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
                {
                    slot.TextNode.String = cachedWorldNames[i];
                }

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

            uint reasonKey;
            if (slot.WorldID == currentWorld)
                reasonKey = REASON_CURRENT_WORLD;
            else if (!found || (entry.Flags & 1) == 0)
                reasonKey = REASON_UNAVAILABLE;
            else if (entry.LogMessageID != 0)
                reasonKey = REASON_LOG_MESSAGE_MASK | entry.LogMessageID;
            else
                reasonKey = REASON_AVAILABLE;

            if (slot.LastReasonKey == reasonKey)
                continue;

            var tooltip = reasonKey switch
            {
                REASON_CURRENT_WORLD => currentWorldTooltip,
                REASON_UNAVAILABLE   => unavailableTooltip,
                REASON_AVAILABLE     => default,
                _                    => ISeStringEvaluator.Instance().EvaluateFromLogMessage(entry.LogMessageID)
            };

            var isAvailable                   = reasonKey == REASON_AVAILABLE;
            slot.LastReasonKey                = reasonKey;
            slot.IsAvailable                  = isAvailable;
            slot.TextNode.TextTooltip         = tooltip;
            slot.TextNode.ShowClickableCursor = isAvailable;
            slot.TextNode.MultiplyColor       = new(isAvailable ? 1f : 0.55f);
            slot.TextNode.Alpha               = isAvailable ? 1f : 0.65f;

            if (hoveredSlotIndex == i && hoverHighlight != null)
                hoverHighlight.Alpha = isAvailable ? 1f : 0.45f;
        }
    }

    private void OnSlotMouseOver(int slotIndex)
    {
        if ((uint)slotIndex >= slots.Length)
            return;

        ref var slot = ref slots[slotIndex];
        if (hoverHighlight != null)
        {
            hoverHighlight.Position  = slot.HighlightPos;
            hoverHighlight.Alpha     = slot.IsAvailable ? 1f : 0.45f;
            hoverHighlight.IsVisible = true;
        }

        hoveredSlotIndex = slotIndex;
    }

    private void OnSlotMouseOut(int slotIndex)
    {
        if (hoveredSlotIndex != slotIndex)
            return;

        hoveredSlotIndex = -1;
        if (hoverHighlight != null)
            hoverHighlight.IsVisible = false;
    }

    private void OnSlotClick
    (
        int          slotIndex,
        AtkEventArgs args
    )
    {
        if (!args.IsLeftClick || (uint)slotIndex >= slots.Length)
            return;

        var addon = WorldTravelSelect;
        var agent = AgentWorldTravel.Instance();
        if (addon == null || agent == null)
            return;

        UpdateWorldStates();

        ref var slot    = ref slots[slotIndex];
        var     worldID = slot.WorldID;

        if (slot.IsAvailable)
        {
            var worlds = agent->WorldsSpan;
            for (var i = 2; i < worlds.Length; i++)
            {
                if (worlds[i].WorldID == worldID)
                {
                    UIGlobals.PlaySoundEffect(1);
                    addon->CallbackNoUpdate(0, i);
                    return;
                }
            }
        }

        if (worldID == GameState.HomeWorld && worldID != GameState.CurrentWorld)
        {
            UIGlobals.PlaySoundEffect(1);
            addon->CallbackNoUpdate(2, 0);
        }
    }

    #endregion

    #region Types & Constants

    private readonly record struct WorldMeta(ushort WorldID, byte Col, byte Row);

    private struct WorldSlot
    {
        public ushort    WorldID;
        public Vector2   HighlightPos;
        public TextNode? TextNode;
        public bool      IsAvailable;
        public ushort    LastHomeWorld;
        public uint      LastReasonKey;
    }

    private const string ADDON_NAME                = "WorldTravelSelect";
    private const uint   NATIVE_HEADER_NODE_ID     = 8;
    private const uint   LEFT_HEADER_NODE_ID       = 19;
    private const uint   LEFT_LIST_NODE_ID         = 20;
    private const uint   NOTICE_PANE_NODE_ID       = 22;
    private const float  NOTICE_ORIG_Y             = 42f;
    private const ushort NOTICE_ORIG_HEIGHT        = 490;
    private const float  NOTICE_TARGET_Y           = 316f;
    private const ushort NOTICE_TARGET_HEIGHT      = 216;
    private const float  COLUMN_STRIDE             = 128f;
    private const float  ROW_START_Y               = 34f;
    private const float  ROW_STRIDE                = 28f;
    private const uint   LOG_MESSAGE_CURRENT_WORLD = 9407;
    private const uint   ADDON_TEXT_UNAVAILABLE    = 12515;
    private const uint   REASON_AVAILABLE          = 0u;
    private const uint   REASON_CURRENT_WORLD      = 1u;
    private const uint   REASON_UNAVAILABLE        = 2u;
    private const uint   REASON_LOG_MESSAGE_MASK   = 0x8000_0000u;

    #endregion
}
