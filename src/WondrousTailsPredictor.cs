#nullable enable

using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text;
using OmenTools.Info.Game.Data;
using OmenTools.Interop.Game.Lumina;

namespace DailyRoutines.ModulesPublic;

internal unsafe class WondrousTailsPredictor : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "天书连线概率" :
                    "Wondrous Tails Predictor",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "在天书界面实时计算并显示连线概率，辅助洗牌决策。" :
                          "Calculates and displays line probabilities in Wondrous Tails, assisting with shuffle decisions.",
        Category  = ModuleCategory.Interface,
        Author    = ["nypasu"],
        ReportURL = "https://github.com/nypasu/DailyRoutines.LocalModules/issues"
    };

    public override string ModuleName => nameof(WondrousTailsPredictor);

    private readonly byte[]?[] cachedLineTexts = new byte[3][];
    private          string[]  baseTitles      = [];
    private          ushort    cachedMask      = INVALID_MASK;

    static WondrousTailsPredictor()
    {
        ReadOnlySpan<ushort> winLines =
        [
            0x000F, 0x00F0, 0x0F00, 0xF000,
            0x1111, 0x2222, 0x4444, 0x8888,
            0x8421, 0x1248
        ];

        for (var state = 0; state < 65_536; state++)
        {
            foreach (var lineMask in winLines)
            {
                if ((state & lineMask) == lineMask)
                    LineTable[state]++;
            }
        }
    }

    #region Lifecycle

    protected override void Init()
    {
        var lifecycle = IAddonLifecycle.Instance();
        lifecycle.RegisterListener(AddonEvent.PostSetup,   ADDON_NAME, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PostRefresh, ADDON_NAME, OnAddonEvent);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, ADDON_NAME, OnAddonEvent);

        baseTitles =
        [
            LuminaWrapper.GetAddonText(ADDON_TEXT_ONE_LINE),
            LuminaWrapper.GetAddonText(ADDON_TEXT_TWO_LINES),
            LuminaWrapper.GetAddonText(ADDON_TEXT_THREE_LINES)
        ];

        ClearCache();

        var addon = (AddonWeeklyBingo*)Addons.WeeklyBingo;
        if (addon != null && addon->RootNode != null)
            UpdateProbabilities(addon);
    }

    protected override void Uninit()
    {
        IAddonLifecycle.Instance().UnregisterListener(OnAddonEvent);
        RestoreAddon();
        ClearCache();
    }

    private void ClearCache()
    {
        cachedMask = INVALID_MASK;
        Array.Clear(cachedLineTexts);
    }

    #endregion

    #region UI Sync

    private void OnAddonEvent
    (
        AddonEvent type,
        AddonArgs  args
    )
    {
        if (type == AddonEvent.PreFinalize)
            ClearCache();
        else
            UpdateProbabilities((AddonWeeklyBingo*)args.Addon.Address);
    }

    private void UpdateProbabilities(AddonWeeklyBingo* addon)
    {
        if (addon == null || addon->RootNode == null || baseTitles.Length < 3)
            return;

        var lineOneNode   = addon->GetTextNodeById(LINE_ONE_NODE_ID);
        var lineTwoNode   = addon->GetTextNodeById(LINE_TWO_NODE_ID);
        var lineThreeNode = addon->GetTextNodeById(LINE_THREE_NODE_ID);
        if (lineOneNode == null || lineTwoNode == null || lineThreeNode == null)
            return;

        var player = PlayerState.Instance();
        if (player == null || !player->HasWeeklyBingoJournal)
            return;

        ushort currentMask = 0;
        var    stickers    = 0;
        for (var i = 0; i < BOARD_SLOTS; i++)
        {
            if (player->IsWeeklyBingoStickerPlaced(i))
            {
                currentMask |= (ushort)(1 << i);
                stickers++;
            }
        }

        if (currentMask != cachedMask)
        {
            var prob = CalculateExactProbabilities(currentMask, stickers);
            cachedLineTexts[0] = BuildLineTextBytes(baseTitles[0], prob.Line1, THRESHOLD_LINE_ONE);
            cachedLineTexts[1] = BuildLineTextBytes(baseTitles[1], prob.Line2, THRESHOLD_LINE_TWO);
            cachedLineTexts[2] = BuildLineTextBytes(baseTitles[2], prob.Line3, THRESHOLD_LINE_THREE);
            cachedMask         = currentMask;
        }

        // 原生 PostRefresh 会重置节点文本，掩码未变时仍须回写缓存
        if (cachedLineTexts[0] is { } bytes1)
            lineOneNode->SetText(bytes1);
        if (cachedLineTexts[1] is { } bytes2)
            lineTwoNode->SetText(bytes2);
        if (cachedLineTexts[2] is { } bytes3)
            lineThreeNode->SetText(bytes3);
    }

    private void RestoreAddon()
    {
        if (baseTitles.Length < 3)
            return;

        var addon = (AddonWeeklyBingo*)Addons.WeeklyBingo;
        if (addon == null || addon->RootNode == null)
            return;

        var node1 = addon->GetTextNodeById(LINE_ONE_NODE_ID);
        if (node1 != null)
            node1->SetText(baseTitles[0]);

        var node2 = addon->GetTextNodeById(LINE_TWO_NODE_ID);
        if (node2 != null)
            node2->SetText(baseTitles[1]);

        var node3 = addon->GetTextNodeById(LINE_THREE_NODE_ID);
        if (node3 != null)
            node3->SetText(baseTitles[2]);
    }

    private static byte[] BuildLineTextBytes
    (
        string title,
        double value,
        double highThreshold
    )
    {
        var text = $"{value:P2}";
        ushort color = value switch
        {
            >= 0.9999                     => COLOR_GUARANTEED,
            <= 0                          => COLOR_IMPOSSIBLE,
            _ when value >= highThreshold => COLOR_HIGH_CHANCE,
            _                             => 0
        };

        using var _ = SeStringBuilder.Rent(out var sb);
        sb.Append(title).Append(" (");
        if (color != 0)
            sb.PushColorType(color).Append(text).PopColorType();
        else
            sb.Append(text);
        sb.Append(")");

        // AtkTextNode.SetText(ReadOnlySpan<byte>) 按 C 字符串读取且不补 \0，须显式预留终止符
        var view   = sb.GetViewAsSpan();
        var result = new byte[view.Length + 1];
        view.CopyTo(result);
        return result;
    }

    #endregion

    #region Probability Calculation

    private ref struct SearchContext
    {
        public int                Line1;
        public int                Line2;
        public int                Line3;
        public ReadOnlySpan<byte> EmptySlots;
    }

    private static (double Line1, double Line2, double Line3) CalculateExactProbabilities
    (
        ushort state,
        int    placed
    )
    {
        if (placed >= MAX_STICKERS)
        {
            var lines = LineTable[state];
            return (lines >= 1 ? 1 : 0, lines >= 2 ? 1 : 0, lines >= 3 ? 1 : 0);
        }

        Span<byte> emptySlots = stackalloc byte[BOARD_SLOTS];
        var        emptyCount = 0;
        for (var i = 0; i < BOARD_SLOTS; i++)
        {
            if ((state & (1 << i)) == 0)
                emptySlots[emptyCount++] = (byte)i;
        }

        var ctx = new SearchContext { EmptySlots = emptySlots[..emptyCount] };
        Enumerate(0, MAX_STICKERS - placed, state, ref ctx);

        var total = TotalPaths[placed];
        return ((double)ctx.Line1 / total, (double)ctx.Line2 / total, (double)ctx.Line3 / total);

        static void Enumerate
        (
            int               startIdx,
            int               need,
            ushort            board,
            ref SearchContext ctx
        )
        {
            if (need == 1)
            {
                for (var i = startIdx; i < ctx.EmptySlots.Length; i++)
                {
                    var lines = LineTable[board | (1 << ctx.EmptySlots[i])];
                    if (lines >= 1)
                        ctx.Line1++;
                    if (lines >= 2)
                        ctx.Line2++;
                    if (lines >= 3)
                        ctx.Line3++;
                }

                return;
            }

            var limit = ctx.EmptySlots.Length - need;
            for (var i = startIdx; i <= limit; i++)
                Enumerate(i + 1, need - 1, (ushort)(board | (1 << ctx.EmptySlots[i])), ref ctx);
        }
    }

    #endregion

    #region Constants

    private const string ADDON_NAME               = "WeeklyBingo";
    private const uint   LINE_ONE_NODE_ID         = 78;
    private const uint   LINE_TWO_NODE_ID         = 89;
    private const uint   LINE_THREE_NODE_ID       = 100;
    private const uint   ADDON_TEXT_ONE_LINE      = 5611;
    private const uint   ADDON_TEXT_TWO_LINES     = 5612;
    private const uint   ADDON_TEXT_THREE_LINES   = 5613;
    private const int    BOARD_SLOTS              = 16;
    private const int    MAX_STICKERS             = 9;
    private const ushort INVALID_MASK             = 0xFFFF;
    private const double THRESHOLD_LINE_ONE       = 0.70;
    private const double THRESHOLD_LINE_TWO       = 0.20;
    private const double THRESHOLD_LINE_THREE     = 0.05;
    private const ushort COLOR_GUARANTEED         = 32;
    private const ushort COLOR_IMPOSSIBLE         = 3;
    private const ushort COLOR_HIGH_CHANCE        = 45;

    private static readonly byte[] LineTable  = new byte[65_536];
    private static readonly int[]  TotalPaths = [11_440, 6_435, 3_432, 1_716, 792, 330, 120, 36, 8, 1];

    #endregion
}
