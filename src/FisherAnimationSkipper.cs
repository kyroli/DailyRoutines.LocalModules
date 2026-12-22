#nullable enable

using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text;
using DailyRoutines.Manager;
using DailyRoutines.Module;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using InteropGenerator.Runtime;
using Lumina.Excel.Sheets;
using OmenTools.Interop.Game.Lumina;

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
        Author    = ["nynpsu"],
        ReportURL = "https://github.com/kyroli/DailyRoutines.LocalModules/issues"
    };

    public override string ModuleName => nameof(FisherAnimationSkipper);

    #region State

    private bool                                            isChinese;
    private bool                                            isSkipperEnabled;
    private FrozenSet<string>?                              animationBlacklist;
    private Hook<ResourceManager.Delegates.GetResourceSync>?  getResourceSyncHook;
    private Hook<ResourceManager.Delegates.GetResourceAsync>? getResourceAsyncHook;

    #endregion

    #region Lifecycle

    protected override void Init()
    {
        isChinese = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified;

        getResourceSyncHook = IGameInteropProvider.Instance().HookFromMemberFunction(
            typeof(ResourceManager.MemberFunctionPointers),
            nameof(ResourceManager.MemberFunctionPointers.GetResourceSync),
            (ResourceManager.Delegates.GetResourceSync)GetResourceSyncDetour
        );

        getResourceAsyncHook = IGameInteropProvider.Instance().HookFromMemberFunction(
            typeof(ResourceManager.MemberFunctionPointers),
            nameof(ResourceManager.MemberFunctionPointers.GetResourceAsync),
            (ResourceManager.Delegates.GetResourceAsync)GetResourceAsyncDetour
        );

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

        Volatile.Write(ref animationBlacklist, null);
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
            ToggleOverlayConfig(true);
        else
            ResetState();
    }

    private void ResetState()
    {
        ToggleOverlayConfig(false);

        if (!isSkipperEnabled)
            return;

        ApplyFilterState(false);
        isSkipperEnabled = false;
    }

    private void ApplyFilterState(bool enable)
    {
        if (enable)
        {
            if (GetOrResolveAnimations().Count == 0)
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

    private bool ShouldRedirectResource
    (
        ResourceCategory* category,
        CStringPointer    path
    )
    {
        if (category == null || *category != ResourceCategory.Chara || !path.HasValue)
            return false;

        var rawSpan = TrimASCIIWhitespace(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(path.Value));
        if (!StartsWithASCIIIgnoreCase(rawSpan, "chara/action/"u8))
            return false;

        var subPath = rawSpan["chara/action/"u8.Length..];
        if (!StartsWithASCIIIgnoreCase(subPath, "fishing/"u8)       &&
            !StartsWithASCIIIgnoreCase(subPath, "fishing_chair/"u8) &&
            !StartsWithASCIIIgnoreCase(subPath, "event_base/event_base_fishing"u8))
        {
            return false;
        }

        var blacklist = Volatile.Read(ref animationBlacklist);
        if (blacklist is not { Count: > 0 } || rawSpan.Length > MAX_STACK_PATH_LENGTH)
            return false;

        Span<char> charBuffer = stackalloc char[MAX_STACK_PATH_LENGTH];
        var        charCount  = Encoding.UTF8.GetChars(rawSpan, charBuffer);
        return blacklist.GetAlternateLookup<ReadOnlySpan<char>>().Contains(charBuffer[..charCount]);
    }

    private static ReadOnlySpan<byte> TrimASCIIWhitespace(ReadOnlySpan<byte> span)
    {
        while (span.Length > 0 && span[0] <= (byte)' ')
            span = span[1..];

        while (span.Length > 0 && span[^1] <= (byte)' ')
            span = span[..^1];

        return span;
    }

    private static bool StartsWithASCIIIgnoreCase
    (
        ReadOnlySpan<byte> utf8,
        ReadOnlySpan<byte> lowerASCIIPrefix
    )
    {
        if (utf8.Length < lowerASCIIPrefix.Length)
            return false;

        for (var i = 0; i < lowerASCIIPrefix.Length; i++)
        {
            var b = utf8[i];
            if (b is >= (byte)'A' and <= (byte)'Z')
                b = (byte)(b + 32);

            if (b != lowerASCIIPrefix[i])
                return false;
        }

        return true;
    }

    private FrozenSet<string> GetOrResolveAnimations()
    {
        var cached = Volatile.Read(ref animationBlacklist);
        if (cached != null)
            return cached;

        var sheet = LuminaGetter.Get<ActionTimeline>();
        if (sheet == null)
            return FrozenSet<string>.Empty;

        var set = new HashSet<string>(128, StringComparer.OrdinalIgnoreCase);
        foreach (var row in sheet)
        {
            var key = row.Key.ToString();
            if (key.Length == 0 || key[0] is not ('f' or 'e' or 'F' or 'E'))
                continue;

            if (IsFishingAction(key) && !IsExcludedAction(key))
                set.Add($"chara/action/{key}.tmb");
        }

        var frozen = set.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        if (frozen.Count > 0)
            Volatile.Write(ref animationBlacklist, frozen);

        return frozen;
    }

    private static bool IsFishingAction(string key) =>
        key.StartsWith("fishing/", StringComparison.OrdinalIgnoreCase)       ||
        key.StartsWith("fishing_chair/", StringComparison.OrdinalIgnoreCase) ||
        key.StartsWith("event_base/event_base_fishing", StringComparison.OrdinalIgnoreCase);

    private static bool IsExcludedAction(string key) =>
        key.Contains("hit_bite", StringComparison.OrdinalIgnoreCase)    ||
        key.Contains("hit_strike", StringComparison.OrdinalIgnoreCase)  ||
        key.Contains("hit_excite", StringComparison.OrdinalIgnoreCase)  ||
        key.EndsWith("/idle", StringComparison.OrdinalIgnoreCase)       ||
        key.EndsWith("retrieve_idle", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("reeling_idle", StringComparison.OrdinalIgnoreCase);

    #endregion

    #region Constants

    private const uint FISHER_JOB_ID         = 18;
    private const uint NOTHING_HASH          = 0x61565D6Cu;
    private const int  MAX_STACK_PATH_LENGTH = 256;

    #endregion
}
