#nullable enable

using System.Runtime.InteropServices;
using DailyRoutines.Manager;
using DailyRoutines.Module;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using InteropGenerator.Runtime;
using OmenTools.Dalamud;

namespace DailyRoutines.ModulesPublic;

internal unsafe class FisherAnimationSkipper : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "捕鱼人动画跳过" :
                    "Fisher Animation Skipper",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "跳过大部分钓鱼动画演出。" :
                          "Skips most fishing animations.",
        Category  = ModuleCategory.CraftGather,
        Author    = ["nypasu"],
        ReportURL = "https://github.com/nypasu/DailyRoutines.LocalModules/issues"
    };

    public override string ModuleName => nameof(FisherAnimationSkipper);

    #region State

    private bool                                            isChinese;
    private bool                                            isOverlayVisible;
    private bool                                            isSkipperEnabled;
    private Hook<ResourceManager.Delegates.GetResourceSync>?  getResourceSyncHook;
    private Hook<ResourceManager.Delegates.GetResourceAsync>? getResourceAsyncHook;

    #endregion

    #region Lifecycle

    protected override void Init()
    {
        isChinese = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;

        IClientState.Instance().ClassJobChanged += OnJobChanged;
        GameState.Instance().Logout             += ResetState;
        GameState.Instance().Login              += OnLogin;

        if (GameState.IsLoggedIn)
            OnLogin();
    }

    protected override void Uninit()
    {
        IClientState.Instance().ClassJobChanged -= OnJobChanged;
        GameState.Instance().Logout             -= ResetState;
        GameState.Instance().Login              -= OnLogin;
        ResetState();

        Interlocked.Exchange(ref getResourceSyncHook, null)?.Dispose();
        Interlocked.Exchange(ref getResourceAsyncHook, null)?.Dispose();
    }

    #endregion

    #region UI

    protected override void ConfigUI()
    {
        if (ImGui.Checkbox(isChinese ? "跳过钓鱼动画" : "Skip Fishing Animations", ref isSkipperEnabled))
            ApplyFilterState(isSkipperEnabled);

        DrawCountPlayersCheckbox();
    }

    private void DrawCountPlayersCheckbox()
    {
        var manager = ModuleManager.Instance();
        if (!manager.TryGetModuleByName(ModuleIDs.AutoCountPlayers, out var module) || module == null)
            return;

        var isEnabled = module.IsEnabled;
        if (!ImGui.Checkbox(isChinese ? "自动显示周边玩家数量" : "Show Nearby Players Count", ref isEnabled))
            return;

        if (isEnabled)
            _ = manager.LoadAsync(module);
        else
            _ = manager.UnloadAsync(module);
    }

    #endregion

    #region Core Logic

    private void OnLogin() =>
        OnJobChanged(LocalPlayerState.ClassJob);

    private void OnJobChanged(uint jobID)
    {
        if (jobID == FISHER_JOB_ID)
        {
            ToggleOverlayConfig(true);
            isOverlayVisible = true;
        }
        else
        {
            ResetState();
        }
    }

    private void ResetState()
    {
        if (isOverlayVisible)
        {
            ToggleOverlayConfig(false);
            isOverlayVisible = false;
        }

        if (!isSkipperEnabled)
            return;

        ApplyFilterState(false);
        isSkipperEnabled = false;
    }

    private void ApplyFilterState(bool enable)
    {
        if (enable)
        {
            if (!EnsureHooksCreated())
            {
                isSkipperEnabled = false;
                return;
            }

            getResourceSyncHook?.Enable();
            getResourceAsyncHook?.Enable();
        }
        else
        {
            getResourceSyncHook?.Disable();
            getResourceAsyncHook?.Disable();
        }
    }

    private bool EnsureHooksCreated()
    {
        if (getResourceSyncHook != null && getResourceAsyncHook != null)
            return true;

        try
        {
            if (getResourceSyncHook == null)
            {
                var hook = IGameInteropProvider.Instance().HookFromMemberFunction(
                    typeof(ResourceManager.MemberFunctionPointers),
                    nameof(ResourceManager.MemberFunctionPointers.GetResourceSync),
                    (ResourceManager.Delegates.GetResourceSync)GetResourceSyncDetour
                );
                Volatile.Write(ref getResourceSyncHook, hook);
            }

            if (getResourceAsyncHook == null)
            {
                var hook = IGameInteropProvider.Instance().HookFromMemberFunction(
                    typeof(ResourceManager.MemberFunctionPointers),
                    nameof(ResourceManager.MemberFunctionPointers.GetResourceAsync),
                    (ResourceManager.Delegates.GetResourceAsync)GetResourceAsyncDetour
                );
                Volatile.Write(ref getResourceAsyncHook, hook);
            }

            return true;
        }
        catch (Exception ex)
        {
            DLog.Error("[FisherAnimationSkipper] 初始化资源 Hook 失败", ex);
            return false;
        }
    }

    private ResourceHandle* GetResourceSyncDetour
    (
        ResourceManager*  manager,
        ResourceCategory* category,
        uint*             type,
        uint*             hash,
        CStringPointer    path,
        void*             unknown,
        void*             unkDebugPtr,
        uint              unkDebugInt
    )
    {
        var hook = Volatile.Read(ref getResourceSyncHook);
        if (hook == null)
            return null;

        if (!ShouldRedirectResource(category, path))
            return hook.Original(manager, category, type, hash, path, unknown, unkDebugPtr, unkDebugInt);

        var redirectedHash = NOTHING_HASH;
        fixed (byte* redirectedPath = "vfx/path/nothing.avfx"u8)
            return hook.Original(manager, category, type, &redirectedHash, redirectedPath, unknown, unkDebugPtr, unkDebugInt);
    }

    private ResourceHandle* GetResourceAsyncDetour
    (
        ResourceManager*  manager,
        ResourceCategory* category,
        uint*             type,
        uint*             hash,
        CStringPointer    path,
        void*             unknown,
        bool              isUnknown,
        void*             unkDebugPtr,
        uint              unkDebugInt
    )
    {
        var hook = Volatile.Read(ref getResourceAsyncHook);
        if (hook == null)
            return null;

        if (isUnknown || !ShouldRedirectResource(category, path))
            return hook.Original(manager, category, type, hash, path, unknown, isUnknown, unkDebugPtr, unkDebugInt);

        var redirectedHash = NOTHING_HASH;
        fixed (byte* redirectedPath = "vfx/path/nothing.avfx"u8)
            return hook.Original(manager, category, type, &redirectedHash, redirectedPath, unknown, isUnknown, unkDebugPtr, unkDebugInt);
    }

    private static bool ShouldRedirectResource
    (
        ResourceCategory* category,
        CStringPointer    path
    )
    {
        if (category == null || *category != ResourceCategory.Chara || !path.HasValue)
            return false;

        var rawSpan = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(path.Value);
        if (!rawSpan.StartsWith("chara/action/"u8) || !rawSpan.EndsWith(".tmb"u8))
            return false;

        var key = rawSpan["chara/action/"u8.Length..^".tmb"u8.Length];
        return IsFishingAction(key) && !IsExcludedAction(key);
    }

    private static bool IsFishingAction(ReadOnlySpan<byte> key) =>
        key.StartsWith("fishing/"u8)       ||
        key.StartsWith("fishing_chair/"u8) ||
        key.StartsWith("event_base/event_base_fishing"u8);

    private static bool IsExcludedAction(ReadOnlySpan<byte> key) =>
        key.IndexOf("hit_bite"u8) >= 0   ||
        key.IndexOf("hit_strike"u8) >= 0 ||
        key.IndexOf("hit_excite"u8) >= 0 ||
        key.EndsWith("/idle"u8)          ||
        key.EndsWith("retrieve_idle"u8)  ||
        key.EndsWith("reeling_idle"u8);

    #endregion

    #region Constants

    private const uint FISHER_JOB_ID = 18;
    private const uint NOTHING_HASH  = 0x61565D6Cu;

    #endregion
}
