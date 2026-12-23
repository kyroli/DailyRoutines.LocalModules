#nullable enable

using DailyRoutines.Extensions;
using DailyRoutines.Module;
using DailyRoutines.Module.Abstractions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using OmenTools.Interop.Game.AddonEvent;

namespace DailyRoutines.ModulesPublic;

internal class AutoJumboCactpotCustom : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "自动每周仙人仙彩(改)" :
                    "Auto Jumbo Cactpot (Custom)",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "基于官方同名模块修改，自动购买并选择每周仙人仙彩号码。\n※ 增加了“一号多买”模式：首张票随机生成，15 秒内购买的后续票自动沿用该号码。" :
                          "Automatically purchases and selects Jumbo Cactpot numbers.\n※ Added 'Synchronized' mode: the first ticket is random, and purchases within 15 seconds reuse that number.",
        Category        = ModuleCategory.System,
        Author          = ["AtmoOmen", "nypasu"],
        ReportURL       = "https://github.com/nypasu/DailyRoutines.LocalModules/issues",
        ModulesConflict = [ModuleIDs.AutoJumboCactpot]
    };

    public override string ModuleName => nameof(AutoJumboCactpotCustom);

    private const int  TASK_TIMEOUT_MS   = 5_000;
    private const long SESSION_WINDOW_MS = 15_000;
    private const int  MAX_NUMBER        = 9_999;

    private static readonly Mode[] AllModes = [Mode.Random, Mode.Fixed, Mode.RandomOnce];

    private Config config = null!;
    private bool   isChinese;
    private int    sessionRandomNumber = -1;
    private long   lastExecuteTime;

    #region Lifecycle

    protected override unsafe void Init()
    {
        config    = Config.Load(this) ?? new();
        isChinese = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;

        if (TaskHelper is null or { IsDisposed: true })
            TaskHelper = new() { TimeoutMS = TASK_TIMEOUT_MS };

        IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostSetup, "LotteryWeeklyInput", OnAddon);
        if (LotteryWeeklyInput->IsAddonAndNodesReady())
            EnqueuePurchase();
    }

    protected override void Uninit()
    {
        IAddonLifecycle.Instance().UnregisterListener(OnAddon);

        TaskHelper?.Abort();
        TaskHelper?.Dispose();
        TaskHelper = null;

        sessionRandomNumber = -1;
        lastExecuteTime     = 0;
    }

    #endregion

    #region UI

    protected override void ConfigUI()
    {
        ImGui.SetNextItemWidth(180f * GlobalUIScale);

        using (var combo = ImRaii.Combo(isChinese ? "选号模式" : "Selection Mode", GetModeLabel(config.NumberMode)))
        {
            if (combo)
            {
                foreach (var mode in AllModes)
                {
                    if (ImGui.Selectable(GetModeLabel(mode), mode == config.NumberMode))
                    {
                        config.NumberMode = mode;
                        config.Save(this);
                    }
                }
            }
        }

        if (config.NumberMode == Mode.Fixed)
        {
            ImGui.SameLine();

            ImGui.SetNextItemWidth(100f * GlobalUIScale);
            ImGui.InputInt(isChinese ? "指定号码" : "Input Number", ref config.FixedNumber);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                config.FixedNumber = Math.Clamp(config.FixedNumber, 0, MAX_NUMBER);
                config.Save(this);
            }
        }
        else if (config.NumberMode == Mode.RandomOnce)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(
                isChinese ?
                    "(首张随机；15 秒内再次购买沿用同一号码)" :
                    "(Randomize first; purchases within 15 seconds share the number)"
            );
        }
    }

    private string GetModeLabel(Mode mode) =>
        mode switch
        {
            Mode.Random     => isChinese ? "完全随机" : "Fully Random",
            Mode.Fixed      => isChinese ? "固定号码" : "Fixed Number",
            Mode.RandomOnce => isChinese ? "一号多买" : "Synchronized",
            _               => string.Empty
        };

    #endregion

    #region Core Logic

    private void OnAddon
    (
        AddonEvent type,
        AddonArgs  args
    ) => EnqueuePurchase();

    private unsafe void EnqueuePurchase()
    {
        TaskHelper?.Abort();

        TaskHelper?.Enqueue(() =>
        {
            if (!ICondition.Instance().IsOccupiedInEvent)
            {
                TaskHelper?.Abort();
                return true;
            }

            if (!LotteryWeeklyInput->IsAddonAndNodesReady())
                return false;

            var number = config.NumberMode switch
            {
                Mode.Random     => Random.Shared.Next(0, MAX_NUMBER + 1),
                Mode.Fixed      => Math.Clamp(config.FixedNumber, 0, MAX_NUMBER),
                Mode.RandomOnce => GetOrGenerateSessionNumber(Environment.TickCount64),
                _               => 0
            };

            LotteryWeeklyInput->Callback(number);
            return true;
        }, "SelectLotteryNumber");

        TaskHelper?.Enqueue(() =>
        {
            if (!ICondition.Instance().IsOccupiedInEvent)
                return true;

            // 前两张票依次弹出“确认购买”与“再买一张”两个 SelectYesno，末张票仅弹前者，故返回 false 直至事件结束或下次选号中止
            AddonSelectYesnoEvent.ClickYes();
            return false;
        }, "ConfirmLotteryTicket");
    }

    private int GetOrGenerateSessionNumber(long currentTime)
    {
        if (currentTime - lastExecuteTime > SESSION_WINDOW_MS || sessionRandomNumber == -1)
            sessionRandomNumber = Random.Shared.Next(0, MAX_NUMBER + 1);

        lastExecuteTime = currentTime;
        return sessionRandomNumber;
    }

    #endregion

    #region Types

    private class Config : ModuleConfig
    {
        public int  FixedNumber = 1;
        public Mode NumberMode  = Mode.Random;
    }

    private enum Mode
    {
        Random,
        Fixed,
        RandomOnce
    }

    #endregion
}
