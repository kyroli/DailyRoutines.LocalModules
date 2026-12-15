#nullable enable

using System.Collections.Frozen;
using DailyRoutines.Module;
using DailyRoutines.Module.Abstractions;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using DailyRoutines.Extensions;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using OmenTools.Interop.Game.AddonEvent;

namespace DailyRoutines.ModulesPublic;

internal class AutoJumboCactpotCustom : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title           = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ? "自动每周仙人仙彩(改)" : "Auto Jumbo Cactpot (Custom)",
        Description     = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ? "基于官方同名模块修改，自动购买并选择每周仙人仙彩号码。\n※ 增加了“一号多买”模式：首张票随机生成，15 秒内购买的后续票自动沿用该号码。" : "Automatically purchases and selects Jumbo Cactpot numbers.\n※ Added 'Synchronized' mode: the first ticket is random, and purchases within 15 seconds reuse that number.",
        Category        = ModuleCategory.System,
        Author          = ["AtmoOmen", "nynpsu"],
        ReportURL       = "https://github.com/kyroli/DailyRoutines.LocalModules/issues",
        ModulesConflict = [ModuleIDs.AutoJumboCactpot]
    };

    public override string ModuleName => nameof(AutoJumboCactpotCustom);

    private record struct LocStrings(string SelectionMode, string ModeRandom, string ModeFixed, string ModeSync, string InputNumber, string SyncHint);
    private LocStrings Loc;

    private Config config = null!;
    private FrozenDictionary<Mode, string> NumberModeLoc = FrozenDictionary<Mode, string>.Empty;

    private int  sessionRandomNumber = -1;
    private long lastExecuteTime     = 0;

    protected override unsafe void Init()
    {
        config = Config.Load(this) ?? new();

        Loc = IClientState.Instance().ClientLanguage switch
        {
            ClientLanguage.ChineseSimplified => new(
                "选号模式", "完全随机", "固定号码", "一号多买", "指定号码", "(首张随机；15 秒内再次购买沿用同一号码)"),
            _ => new(
                "Selection Mode", "Fully Random", "Fixed Number", "Synchronized", "Input Number", "(Randomize first; purchases within 15 seconds share the number)")
        };

        NumberModeLoc = new Dictionary<Mode, string>
        {
            [Mode.Random]     = Loc.ModeRandom,
            [Mode.Fixed]      = Loc.ModeFixed,
            [Mode.RandomOnce] = Loc.ModeSync
        }.ToFrozenDictionary();

        TaskHelper ??= new() { TimeoutMS = 5_000 };

        IAddonLifecycle.Instance().RegisterListener(AddonEvent.PostSetup, "LotteryWeeklyInput", OnAddon);
        if (LotteryWeeklyInput->IsAddonAndNodesReady())
            OnAddon(AddonEvent.PostSetup, null!);
    }

    protected override void Uninit()
    {
        IAddonLifecycle.Instance().UnregisterListener(OnAddon);
        TaskHelper?.Abort();
        sessionRandomNumber = -1;
        lastExecuteTime     = 0;
    }

    protected override void ConfigUI()
    {
        ImGui.SetNextItemWidth(180f * GlobalUIScale);

        using (var combo = ImRaii.Combo(Loc.SelectionMode, NumberModeLoc.GetValueOrDefault(config.NumberMode, string.Empty)))
        {
            if (combo)
            {
                foreach (var modePair in NumberModeLoc)
                {
                    if (ImGui.Selectable(modePair.Value, modePair.Key == config.NumberMode))
                    {
                        config.NumberMode = modePair.Key;
                        config.Save(this);
                    }
                }
            }
        }

        if (config.NumberMode == Mode.Fixed)
        {
            ImGui.SameLine();

            ImGui.SetNextItemWidth(100f * GlobalUIScale);
            ImGui.InputInt(Loc.InputNumber, ref config.FixedNumber);

            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                config.FixedNumber = Math.Clamp(config.FixedNumber, 0, 9999);
                config.Save(this);
            }
        }
        else if (config.NumberMode == Mode.RandomOnce)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(Loc.SyncHint);
        }
    }

    private unsafe void OnAddon
    (
        AddonEvent type,
        AddonArgs  args
    )
    {
        TaskHelper?.Abort();

        TaskHelper?.Enqueue
        (() =>
            {
                if (!ICondition.Instance().IsOccupiedInEvent)
                {
                    TaskHelper?.Abort();
                    return true;
                }

                if (!LotteryWeeklyInput->IsAddonAndNodesReady()) return false;

                var number = config.NumberMode switch
                {
                    Mode.Random     => Random.Shared.Next(0, 10000),
                    Mode.Fixed      => Math.Clamp(config.FixedNumber, 0, 9999),
                    Mode.RandomOnce => GetOrGenerateSessionNumber(Environment.TickCount64),
                    _               => 0
                };

                LotteryWeeklyInput->Callback(number);
                return true;
            }
        );

        TaskHelper?.Enqueue
        (() =>
            {
                if (!ICondition.Instance().IsOccupiedInEvent) return true;

                AddonSelectYesnoEvent.ClickYes();
                return false;
            }
        );
    }

    private int GetOrGenerateSessionNumber(long currentTime)
    {
        if (currentTime - lastExecuteTime > 15000 || sessionRandomNumber == -1)
            sessionRandomNumber = Random.Shared.Next(0, 10000);

        lastExecuteTime = currentTime;
        return sessionRandomNumber;
    }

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
}
