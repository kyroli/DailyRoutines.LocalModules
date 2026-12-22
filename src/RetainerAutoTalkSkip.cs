#nullable enable

using System.Diagnostics.CodeAnalysis;
using DailyRoutines.Manager;
using DailyRoutines.Module;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Game.ClientState.Conditions;
using OmenTools.Dalamud;

namespace DailyRoutines.ModulesPublic;

internal class RetainerAutoTalkSkip : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "雇员自动跳过对话" :
                    "Retainer Auto Talk Skip",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "与雇员交互期间临时启用“自动跳过对话”。" :
                          "Temporarily enables AutoTalkSkip while interacting with retainers.",
        Category  = ModuleCategory.System,
        Author    = ["nynpsu"],
        ReportURL = "https://github.com/kyroli/DailyRoutines.LocalModules/issues"
    };

    public override string ModuleName => nameof(RetainerAutoTalkSkip);

    private readonly Lock talkSkipLock = new();
    private          bool desiredAutoEnable;
    private          bool ownedByModule;
    private          bool isTransitioning;

    #region Lifecycle

    protected override void Init()
    {
        ICondition.Instance().ConditionChange    += OnConditionChanged;
        GameState.Instance().Logout              += OnLogout;
        IClientState.Instance().TerritoryChanged += OnTerritoryChanged;

        if (ICondition.Instance()[ConditionFlag.OccupiedSummoningBell])
            SetDesiredAutoEnable(true);
    }

    protected override void Uninit()
    {
        ICondition.Instance().ConditionChange    -= OnConditionChanged;
        GameState.Instance().Logout              -= OnLogout;
        IClientState.Instance().TerritoryChanged -= OnTerritoryChanged;

        SetDesiredAutoEnable(false);
    }

    #endregion

    #region Event Handlers

    private void OnConditionChanged
    (
        ConditionFlag flag,
        bool          value
    )
    {
        if (flag == ConditionFlag.OccupiedSummoningBell)
        {
            SetDesiredAutoEnable(value);
            return;
        }

        if (value && flag is ConditionFlag.BoundByDuty
                          or ConditionFlag.BoundByDuty56
                          or ConditionFlag.BoundByDuty95
                          or ConditionFlag.BetweenAreas
                          or ConditionFlag.BetweenAreas51)
        {
            SetDesiredAutoEnable(false);
        }
    }

    private void OnLogout() =>
        SetDesiredAutoEnable(false);

    private void OnTerritoryChanged(uint territoryType) =>
        SetDesiredAutoEnable(false);

    #endregion

    #region State Sync

    private void SetDesiredAutoEnable(bool desired)
    {
        ModuleBase? module;
        bool        shouldLoad;

        lock (talkSkipLock)
        {
            if (desiredAutoEnable == desired)
                return;

            desiredAutoEnable = desired;

            if (isTransitioning || !TryPrepareNextTransitionLocked(out module, out shouldLoad))
                return;

            isTransitioning = true;
        }

        _ = RunTransitionLoopAsync(module, shouldLoad);
    }

    private async Task RunTransitionLoopAsync
    (
        ModuleBase module,
        bool       shouldLoad
    )
    {
        while (true)
        {
            var failed = false;
            try
            {
                var transitionTask = shouldLoad ?
                                         module.LoadAsync(false) :
                                         module.UnloadAsync(false);
                await transitionTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failed = true;
                DLog.Warning($"[RetainerAutoTalkSkip] 切换 AutoTalkSkip 状态失败 (shouldLoad={shouldLoad})。", ex);
            }

            lock (talkSkipLock)
            {
                if (shouldLoad && failed)
                {
                    ownedByModule     = false;
                    desiredAutoEnable = false;
                }

                if (!TryPrepareNextTransitionLocked(out var nextModule, out var nextShouldLoad))
                {
                    isTransitioning = false;
                    return;
                }

                module     = nextModule;
                shouldLoad = nextShouldLoad;
            }
        }
    }

    private bool TryPrepareNextTransitionLocked
    (
        [NotNullWhen(true)] out ModuleBase? module,
        out bool                            shouldLoad
    )
    {
        module     = null;
        shouldLoad = false;

        if (desiredAutoEnable && !ownedByModule)
        {
            var manager = ModuleManager.Instance();
            if (!manager.TryGetModuleByName(ModuleIDs.AutoTalkSkip, out var target) ||
                target == null                                                      ||
                target.IsEnabled                                                    ||
                manager.IsModuleConfiguredEnabled(target))
            {
                desiredAutoEnable = false;
                return false;
            }

            module        = target;
            ownedByModule = true;
            shouldLoad    = true;
            return true;
        }

        if (!desiredAutoEnable && ownedByModule)
        {
            ownedByModule = false;

            var manager = ModuleManager.Instance();
            if (!manager.TryGetModuleByName(ModuleIDs.AutoTalkSkip, out var target) ||
                target == null                                                      ||
                !target.IsEnabled                                                   ||
                manager.IsModuleConfiguredEnabled(target))
            {
                return false;
            }

            module     = target;
            shouldLoad = false;
            return true;
        }

        return false;
    }

    #endregion
}
