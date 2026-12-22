#nullable enable

using System.Numerics;
using System.Text.RegularExpressions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using OmenTools.Dalamud;
using OmenTools.Interop.Game.ExecuteCommand.Implementations;
using OmenTools.Interop.Game.Lumina;

namespace DailyRoutines.ModulesPublic;

internal unsafe class AutoQuestSay : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "自动任务说话" :
                    "Auto Quest Say",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "当任务目标要求在当前频道说出指定台词时，点击目标将自动在当前频道发送台词。" :
                          "Automatically sends the required chat line when clicking on quest targets that require saying specific lines.",
        Category  = ModuleCategory.System,
        Author    = ["nynpsu"],
        ReportURL = "https://github.com/kyroli/DailyRoutines.LocalModules/issues"
    };

    public override string ModuleName => nameof(AutoQuestSay);

    private uint lastTargetID;
    private long lastSayTime;
    private long lastUnstableEndTime;

    #region Lifecycle

    protected override void Init()
    {
        if (TaskHelper is null or { IsDisposed: true })
            TaskHelper = new() { TimeoutMS = TASK_TIMEOUT_MS, RetryIntervalMS = TASK_RETRY_INTERVAL_MS };

        TargetManager.Instance().RegPreInteractWithObject(OnPreInteractWithObject);
        ICondition.Instance().ConditionChange += OnConditionChanged;
    }

    protected override void Uninit()
    {
        ICondition.Instance().ConditionChange -= OnConditionChanged;
        TargetManager.Instance().Unreg((TargetManager.PreInteractWithObjectDelegate)OnPreInteractWithObject);

        TaskHelper?.Abort();
        TaskHelper?.Dispose();
        TaskHelper = null;

        lastTargetID        = 0;
        lastSayTime         = 0;
        lastUnstableEndTime = 0;
    }

    #endregion

    #region Interaction Handling

    private void OnConditionChanged
    (
        ConditionFlag flag,
        bool          value
    )
    {
        if (!value && flag is ConditionFlag.Jumping
                           or ConditionFlag.Jumping61
                           or ConditionFlag.Mounted
                           or ConditionFlag.MountOrOrnamentTransition)
        {
            lastUnstableEndTime = Environment.TickCount64;
        }
    }

    private static bool IsPlayerJumping(ICondition condition)
    {
        if (condition[ConditionFlag.Jumping] || condition[ConditionFlag.Jumping61])
            return true;

        var chara = LocalPlayerState.Object?.ToStruct();
        return chara != null && chara->IsJumping();
    }

    private void ResetDebounce()
    {
        lastTargetID = 0;
        lastSayTime  = 0;
    }

    private void OnPreInteractWithObject
    (
        ref bool         isPrevented,
        ref IGameObject? targetObj,
        ref bool         checkLOS
    )
    {
        if (targetObj == null                                                             ||
            targetObj.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj)     ||
            !targetObj.IsTargetable)
        {
            return;
        }

        try
        {
            var questManager = QuestManager.Instance();
            if (questManager == null || !TryMatchActiveSayQuest(questManager, targetObj.DataID, out var phrase))
                return;

            var condition = ICondition.Instance();
            if (condition.Any(BlockedConditions))
                return;

            var maxDist   = INTERACT_EXTRA_DISTANCE + targetObj.HitboxRadius;
            var maxDistSq = maxDist * maxDist;
            if (LocalPlayerState.DistanceTo3DSquared(targetObj.Position) > maxDistSq)
                return;

            // 拦截原生交互，避免弹出对话打断说话判定
            isPrevented = true;

            var now = Environment.TickCount64;
            if (targetObj.DataID == lastTargetID && now - lastSayTime < SAY_DEBOUNCE_MS)
                return;

            lastTargetID = targetObj.DataID;
            lastSayTime  = now;

            if (!condition[ConditionFlag.Mounted]                  &&
                !condition[ConditionFlag.MountOrOrnamentTransition] &&
                !IsPlayerJumping(condition)                        &&
                now - lastUnstableEndTime >= GROUNDED_SETTLE_MS)
            {
                TaskHelper?.Abort();
                ChatManager.Instance().SendMessage($"/say {phrase}");
                return;
            }

            WaitAndSay(targetObj.DataID, targetObj.Position, maxDistSq, phrase);
        }
        catch (Exception ex)
        {
            DLog.Error("AutoQuestSay: Failed to process target interaction.", ex);
        }
    }

    private void WaitAndSay
    (
        uint    targetID,
        Vector3 targetPos,
        float   maxDistSq,
        string  phrase
    )
    {
        TaskHelper?.Abort();

        var lastDismountAttempt = 0L;
        var groundedAt          = 0L;

        TaskHelper?.Enqueue(() =>
        {
            var condition = ICondition.Instance();
            if (condition.Any(BlockedConditions))
            {
                ResetDebounce();
                return true;
            }

            var now     = Environment.TickCount64;
            var jumping = IsPlayerJumping(condition);

            if (condition[ConditionFlag.Mounted])
            {
                if (!condition[ConditionFlag.MountOrOrnamentTransition]     &&
                    !jumping                                                &&
                    now - lastUnstableEndTime >= DISMOUNT_GROUNDED_MS       &&
                    now - lastDismountAttempt >= DISMOUNT_RETRY_INTERVAL_MS)
                {
                    MountCommand.Dismount();
                    lastDismountAttempt = now;
                }

                groundedAt = 0;
                return false;
            }

            if (condition[ConditionFlag.MountOrOrnamentTransition] || jumping)
            {
                groundedAt = 0;
                return false;
            }

            if (groundedAt == 0)
                groundedAt = now;

            if (now - Math.Max(groundedAt, lastUnstableEndTime) < GROUNDED_SETTLE_MS)
                return false;

            if (LocalPlayerState.DistanceTo3DSquared(targetPos) > maxDistSq)
            {
                ResetDebounce();
                return true;
            }

            lastTargetID = targetID;
            lastSayTime  = now;
            ChatManager.Instance().SendMessage($"/say {phrase}");
            return true;
        }, "WaitAndSay", timeoutAction: ResetDebounce);
    }

    private static bool TryMatchActiveSayQuest
    (
        QuestManager* questManager,
        uint          targetID,
        out string    phrase
    )
    {
        phrase = string.Empty;
        var normalQuests = questManager->NormalQuests;

        for (var i = 0; i < normalQuests.Length; i++)
        {
            var q = normalQuests[i];
            if (q.QuestId == 0)
                continue;

            var questRow = LuminaGetter.GetRow<Quest>(q.QuestId + QUEST_ROW_OFFSET);
            if (questRow == null || questRow.Value.Id.IsEmpty)
                continue;

            var matched = false;
            foreach (var param in questRow.Value.QuestListenerParams)
            {
                // QuestUInt8A 存储监听器动作类型
                if (param.QuestUInt8A == SAY_LISTENER_ACTION_TYPE && param.ActorSpawnSeq == q.Sequence && param.Listener == targetID)
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
                continue;

            var extracted = ExtractSayPhrase(questRow.Value, q.Sequence);
            if (!string.IsNullOrEmpty(extracted))
            {
                phrase = extracted;
                return true;
            }
        }

        return false;
    }

    #endregion

    #region Dialogue & Sheet Extraction

    private static string? ExtractSayPhrase
    (
        Quest questRow,
        byte  sequence
    )
    {
        var qIDStr        = questRow.Id.ToString().PadLeft(5, '0');
        var dir           = qIDStr.Length >= 5 ? qIDStr[^5..^2] : "000";
        var dialogueSheet = IDataManager.Instance().GetExcelSheet<QuestDialogue>(name: $"quest/{dir}/{qIDStr}");
        if (dialogueSheet == null)
            return null;

        string? seqPhrase      = null;
        string? pureSayPhrase  = null;
        string? fallbackPhrase = null;

        foreach (var entry in dialogueSheet)
        {
            if (entry.Value.IsEmpty)
                continue;

            var key = entry.Key.ToString();

            if (pureSayPhrase == null && (key.Contains("_SAY_") || key.Contains("_SAYTODO_")))
            {
                var text = TagRegex.Replace(entry.Value.ExtractText().Trim(), string.Empty).Trim();
                if (!string.IsNullOrEmpty(text))
                    pureSayPhrase = text;
            }

            if (TodoSuffixRegex.Match(key) is { Success: true } todo && int.TryParse(todo.Groups[1].Value, out var todoIdx))
            {
                if (TryExtractQuote(entry.Value) is { } p)
                {
                    if (todoIdx >= 0 && todoIdx < questRow.TodoParams.Count && questRow.TodoParams[todoIdx].ToDoCompleteSeq == sequence)
                        return p;

                    fallbackPhrase ??= p;
                }
            }
            else if (SeqSuffixRegex.Match(key) is { Success: true } seq && byte.TryParse(seq.Groups[1].Value, out var seqNum) && seqNum > 0)
            {
                if (TryExtractQuote(entry.Value) is { } p)
                {
                    if (seqPhrase == null && seqNum == sequence)
                        seqPhrase = p;

                    fallbackPhrase ??= p;
                }
            }
            else if (key.Contains("_SYSTEM_") && TryExtractQuote(entry.Value) is { } sysPhrase)
            {
                fallbackPhrase ??= sysPhrase;
            }
        }

        return seqPhrase ?? pureSayPhrase ?? fallbackPhrase;
    }

    private static string? TryExtractQuote(ReadOnlySeString value) =>
        ExtractQuotePhrase(TagRegex.Replace(value.ExtractText().Trim(), " ").Trim());

    private static string? ExtractQuotePhrase(string text)
    {
        foreach (Match match in QuoteRegex.Matches(text))
        {
            var p = match.Groups[1].Value.Trim();
            if (p.Length > 0 && !ChannelKeywords.Contains(p))
                return p;
        }

        var frMatch = FrenchAppelerRegex.Match(text);
        return frMatch.Success ? frMatch.Groups[1].Value.Trim() : null;
    }

    #endregion

    #region Constants & Patterns

    private const int   TASK_TIMEOUT_MS            = 5_000;
    private const int   TASK_RETRY_INTERVAL_MS     = 30;
    private const long  SAY_DEBOUNCE_MS            = 3_000;
    private const long  GROUNDED_SETTLE_MS         = 300;
    private const long  DISMOUNT_GROUNDED_MS       = 150;
    private const long  DISMOUNT_RETRY_INTERVAL_MS = 400;
    private const float INTERACT_EXTRA_DISTANCE    = 7.5f;
    private const uint  QUEST_ROW_OFFSET           = 65_536u;
    private const byte  SAY_LISTENER_ACTION_TYPE   = 23;

    private static readonly ConditionFlag[] BlockedConditions =
    [
        ConditionFlag.Occupied,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.OccupiedInCutSceneEvent,
        ConditionFlag.OccupiedInEvent,
        ConditionFlag.WatchingCutscene,
        ConditionFlag.WatchingCutscene78,
        ConditionFlag.InFlight,
        ConditionFlag.RidingPillion,
        ConditionFlag.InCombat,
        ConditionFlag.Casting,
        ConditionFlag.Casting87,
        ConditionFlag.BetweenAreas,
        ConditionFlag.BetweenAreas51,
        ConditionFlag.Crafting,
        ConditionFlag.Gathering,
        ConditionFlag.Fishing
    ];

    private static readonly HashSet<string> ChannelKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "say", "sagen", "dire", "chat mode", "chat-modus", "chatmodus", "mode de discussion",
        "说话", "说话频道"
    };

    private static readonly Regex TodoSuffixRegex    = new(@"_TODO_(\d{2})$");
    private static readonly Regex SeqSuffixRegex     = new(@"_SEQ_(\d{2})$");
    private static readonly Regex TagRegex           = new(@"<[^>]+>|\*+");
    private static readonly Regex QuoteRegex         = new(@"[""“「『„«\[]([^""”」』“«»\]\r\n]+?)[""”」』“»\]]");
    private static readonly Regex FrenchAppelerRegex = new(@"appeler\s+([A-Za-zÀ-ÿ\s\'-]+?)(?:\s+en prononçant|,|\s+devant)", RegexOptions.IgnoreCase);

    #endregion
}

#region Custom Excel Sheets

[Sheet("QuestDialogue")]
internal readonly struct QuestDialogue(RawRow row) : IExcelRow<QuestDialogue>
{
    public uint RowId => row.RowId;
    public ReadOnlySeString Key => row.ReadStringColumn(0);
    public ReadOnlySeString Value => row.ReadStringColumn(1);
    public ExcelPage ExcelPage => row.ExcelPage;
    public uint RowOffset => row.RowOffset;

    static QuestDialogue IExcelRow<QuestDialogue>.Create(ExcelPage page, uint offset, uint row) =>
        new(new RawRow(page, offset, row));
}

#endregion
