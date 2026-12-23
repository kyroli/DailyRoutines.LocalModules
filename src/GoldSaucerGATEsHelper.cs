#nullable enable

using System.Numerics;
using System.Runtime.InteropServices;
using DailyRoutines.Module.Enums;
using DailyRoutines.Module.Models;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game.GoldSaucer;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using OmenTools.Dalamud;
using OmenTools.Interop.Game.Helpers;
using OmenTools.Interop.Game.Models;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace DailyRoutines.ModulesPublic;

internal unsafe class GoldSaucerGATEsHelper : ModuleBase
{
    public override ModuleInfo Info { get; } = new()
    {
        Title = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                    "金碟机遇临门辅助" :
                    "Gold Saucer GATEs Helper",
        Description = IClientState.Instance().ClientLanguage == ClientLanguage.ChineseSimplified ?
                          "1. 喷风中的幸存者：提示被吹飞概率最小的站位。\n2. 必中一闪快刀斩魔：显示竹子的倒向范围。\n3. 空军装甲驾驶员：自动瞄准并射击目标。\n※ 部分功能移植自 Saucy 插件。" :
                          "1. Any Way the Wind Blows: Shows safest spot.\n2. The Slice Is Right: Shows bamboo fall area.\n3. Air Force One: Automatically shoots targets.\n※ Partially based on Saucy.",
        Category  = ModuleCategory.System,
        Author    = ["Puni.sh", "nypasu"],
        ReportURL = "https://github.com/nypasu/DailyRoutines.LocalModules/issues"
    };

    public override string ModuleName => nameof(GoldSaucerGATEsHelper);

    private readonly Dictionary<uint, long> objectSpawnTimes   = [];
    private readonly List<SliceTelegraph> activeSliceObjects = [];
    private readonly List<uint>           toRemoveList       = [];

    private bool                                    wasInDuty;
    private AtkUnitBase*                            rideShootingAddon;
    private delegate* unmanaged[Cdecl]<nint, nint>  fireCachedTarget;
    private long                                    lastShotAt;
    private long                                    nextSliceScanTick;

    static GoldSaucerGATEsHelper()
    {
        for (var i = 0; i < CIRCLE_SEGMENTS; i++)
        {
            var angle = MathF.PI * 2f / CIRCLE_SEGMENTS * i;
            CircleSins[i]  = MathF.Sin(angle);
            CircleCoses[i] = MathF.Cos(angle);
        }
    }

    #region Lifecycle

    protected override void Init()
    {
        IClientState.Instance().TerritoryChanged += OnTerritoryChanged;
        OnTerritoryChanged(GameState.TerritoryType);

        var address = FireCachedTargetSig.ScanText();
        if (address != 0)
            fireCachedTarget = (delegate* unmanaged[Cdecl]<nint, nint>)address;

        var lifecycle = IAddonLifecycle.Instance();
        lifecycle.RegisterListener(AddonEvent.PostSetup,   "RideShooting", OnAddonSetup);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "RideShooting", OnAddonFinalize);

        if (RideShooting->IsAddonAndNodesReady())
            EnterAirForceOne(RideShooting);
    }

    protected override void Uninit()
    {
        IClientState.Instance().TerritoryChanged -= OnTerritoryChanged;
        WindowManager.Instance().PostDraw        -= OnDraw;
        ClearSliceState();

        IAddonLifecycle.Instance().UnregisterListener(OnAddonSetup, OnAddonFinalize);

        if (wasInDuty)
            FrameworkManager.Instance().Unreg(OnFrameworkUpdate);

        wasInDuty         = false;
        rideShootingAddon = null;
        fireCachedTarget  = null;
        lastShotAt        = 0;
        nextSliceScanTick = 0;
    }

    private void OnTerritoryChanged(uint territory)
    {
        WindowManager.Instance().PostDraw -= OnDraw;
        ClearSliceState();

        if (territory == GOLD_SAUCER_TERRITORY_ID)
            WindowManager.Instance().PostDraw += OnDraw;
    }

    private void ClearSliceState()
    {
        objectSpawnTimes.Clear();
        activeSliceObjects.Clear();
        toRemoveList.Clear();
        nextSliceScanTick = 0;
    }

    #endregion

    #region Wind Blows & Slice Is Right

    private static bool IsTelegraphVisible(long firstSeen) =>
        Environment.TickCount64 - firstSeen is >= SLICE_TELEGRAPH_START_MS and < SLICE_TELEGRAPH_END_MS;

    private static bool TryGetSliceHelperType
    (
        IGameObject gameObject,
        out uint    helperType
    )
    {
        helperType = 0;
        if (!gameObject.IsValid())
            return false;

        if (gameObject.DataID is >= GIMMICK_SINGLE_RECT and <= GIMMICK_CIRCLE)
        {
            helperType = gameObject.DataID;
            return true;
        }

        if (gameObject.ObjectKind == ObjectKind.EventObj &&
            gameObject.GimmickID is >= GIMMICK_SINGLE_RECT and <= GIMMICK_CIRCLE)
        {
            helperType = gameObject.GimmickID;
            return true;
        }

        return false;
    }

    private void OnDraw()
    {
        var mgr = GoldSaucerManager.Instance();
        if (mgr == null)
            return;

        var dir = mgr->CurrentGFateDirector;
        if (dir == null)
        {
            if (objectSpawnTimes.Count > 0 || activeSliceObjects.Count > 0)
                ClearSliceState();

            return;
        }

        var gateType = (byte)dir->GateType;
        if (gateType != GATE_SLICE_IS_RIGHT && (objectSpawnTimes.Count > 0 || activeSliceObjects.Count > 0))
            ClearSliceState();

        if (gateType == GATE_ANY_WAY_THE_WIND_BLOWS)
        {
            DrawAnyWayTheWindBlows(dir);
        }
        else if (gateType == GATE_SLICE_IS_RIGHT)
        {
            var now = Environment.TickCount64;
            if (now >= nextSliceScanTick)
            {
                nextSliceScanTick = now + SLICE_SCAN_INTERVAL_MS;
                ScanSliceObjects(now);
            }

            DrawSliceIsRight();
        }
    }

    private static void DrawAnyWayTheWindBlows(GFateDirector* dir)
    {
        var player = LocalPlayerState.Object;
        if (player == null)
            return;

        if (!dir->Flags.HasFlag(GFateDirectorFlag.IsJoined) || dir->Flags.HasFlag(GFateDirectorFlag.IsFinished))
            return;

        var distSq = Vector3.DistanceSquared(player.Position, SafeSpot);
        var onSpot = distSq < SAFE_SPOT_RADIUS_SQ;
        var colour = onSpot ? COLOUR_WIND_GREEN : COLOUR_WIND_RED;

        if (!GameViewHelper.WorldToScreen(SafeSpot, out var screenPos))
            return;

        var drawList = ImGui.GetBackgroundDrawList();
        drawList.AddCircleFilled(screenPos, DOT_RADIUS, colour);
        drawList.AddCircle(screenPos, DOT_RADIUS + 1.5f, COLOUR_WIND_OUTLINE, 16, 1.5f);
    }

    private void ScanSliceObjects(long now)
    {
        activeSliceObjects.Clear();
        foreach (var obj in IObjectTable.Instance())
        {
            if (TryGetSliceHelperType(obj, out var helperType))
            {
                activeSliceObjects.Add(new(obj.EntityID, obj.Position, obj.Rotation, helperType));
                objectSpawnTimes.TryAdd(obj.EntityID, now);
            }
        }

        PruneDespawnedObjects();
    }

    private void PruneDespawnedObjects()
    {
        if (objectSpawnTimes.Count == 0)
            return;

        toRemoveList.Clear();
        foreach (var (id, _) in objectSpawnTimes)
        {
            var found = false;
            for (var i = 0; i < activeSliceObjects.Count; i++)
            {
                if (activeSliceObjects[i].EntityID == id)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
                toRemoveList.Add(id);
        }

        for (var i = 0; i < toRemoveList.Count; i++)
            objectSpawnTimes.Remove(toRemoveList[i]);
    }

    private void DrawSliceIsRight()
    {
        if (activeSliceObjects.Count == 0)
            return;

        var localPlayer = LocalPlayerState.Object;
        if (localPlayer == null || !GameViewHelper.TryGetProjection(out var projection))
            return;

        var playerPos = localPlayer.Position;
        for (var i = 0; i < activeSliceObjects.Count; i++)
        {
            var obj = activeSliceObjects[i];
            if (Vector3.DistanceSquared(playerPos, obj.Position) > MAX_DISTANCE_SQUARED)
                continue;

            if (!objectSpawnTimes.TryGetValue(obj.EntityID, out var spawnTime) || !IsTelegraphVisible(spawnTime))
                continue;

            switch (obj.HelperType)
            {
                case GIMMICK_SINGLE_RECT:
                    DrawRectWorld(in projection, obj.Position, obj.Rotation + HALF_PI, SLICE_RECT_LENGTH, SLICE_RECT_WIDTH, COLOUR_SLICE_BLUE);
                    break;
                case GIMMICK_DOUBLE_RECT:
                    DrawRectWorld(in projection, obj.Position, obj.Rotation + HALF_PI, SLICE_RECT_LENGTH, SLICE_RECT_WIDTH, COLOUR_SLICE_GREEN);
                    DrawRectWorld(in projection, obj.Position, obj.Rotation - HALF_PI, SLICE_RECT_LENGTH, SLICE_RECT_WIDTH, COLOUR_SLICE_GREEN);
                    break;
                case GIMMICK_CIRCLE:
                    DrawFilledCircleWorld(in projection, obj.Position, SLICE_CIRCLE_RADIUS, COLOUR_SLICE_RED, COLOUR_SLICE_RED_OUTLINE);
                    break;
            }
        }
    }

    private static void DrawRectWorld
    (
        in GameViewProjection projection,
        Vector3               origin,
        float                 rotation,
        float                 length,
        float                 width,
        uint                  colour
    )
    {
        var drawList  = ImGui.GetBackgroundDrawList();
        var halfWidth = width * 0.5f;

        var sinRot     = MathF.Sin(rotation);
        var cosRot     = MathF.Cos(rotation);
        var sinRotPerp = MathF.Sin(rotation + HALF_PI);
        var cosRotPerp = MathF.Cos(rotation + HALF_PI);

        var curRight = new Vector3(
            origin.X + (halfWidth * sinRotPerp),
            origin.Y,
            origin.Z + (halfWidth * cosRotPerp)
        );
        var curLeft = new Vector3(
            origin.X - (halfWidth * sinRotPerp),
            origin.Y,
            origin.Z - (halfWidth * cosRotPerp)
        );

        var stepLen    = length / RECT_SEGMENTS;
        var stepOffset = new Vector3(stepLen * sinRot, 0f, stepLen * cosRot);

        for (var i = 0; i < RECT_SEGMENTS; i++)
        {
            var nextRight = curRight + stepOffset;
            var nextLeft  = curLeft  + stepOffset;

            // 避开近平面背面投影撕裂及视口外冗余提交
            if (projection.WorldToScreen(nextLeft,  out var sp0, out var inView0) &&
                projection.WorldToScreen(nextRight, out var sp1, out var inView1) &&
                projection.WorldToScreen(curRight,  out var sp2, out var inView2) &&
                projection.WorldToScreen(curLeft,   out var sp3, out var inView3) &&
                (inView0 || inView1 || inView2 || inView3))
            {
                drawList.AddQuadFilled(sp0, sp1, sp2, sp3, colour);
            }

            curRight = nextRight;
            curLeft  = nextLeft;
        }
    }

    private static void DrawFilledCircleWorld
    (
        in GameViewProjection projection,
        Vector3               center,
        float                 radius,
        uint                  fillColour,
        uint                  outlineColour
    )
    {
        var drawList = ImGui.GetBackgroundDrawList();

        Span<Vector2> screenPoints    = stackalloc Vector2[CIRCLE_SEGMENTS];
        var           validPointCount = 0;
        var           anyVisible      = false;

        for (var i = 0; i < CIRCLE_SEGMENTS; i++)
        {
            var wp = new Vector3(
                center.X + (radius * CircleSins[i]),
                center.Y,
                center.Z + (radius * CircleCoses[i])
            );

            if (!projection.WorldToScreen(wp, out var sp, out var inView))
                continue;

            anyVisible |= inView;
            screenPoints[validPointCount++] = sp;
        }

        if (!anyVisible || validPointCount < 3)
            return;

        drawList.PathClear();
        for (var i = 0; i < validPointCount; i++)
            drawList.PathLineTo(screenPoints[i]);
        drawList.PathFillConvex(fillColour);

        // 仅圆周完整位于相机前方时描边，避免背面裁切产生横贯屏幕的弦线
        if (validPointCount == CIRCLE_SEGMENTS)
        {
            drawList.PathClear();
            for (var i = 0; i < validPointCount; i++)
                drawList.PathLineTo(screenPoints[i]);
            drawList.PathStroke(outlineColour, ImDrawFlags.Closed, 1.5f);
        }
    }

    #endregion

    #region Air Force One

    private void OnAddonSetup
    (
        AddonEvent type,
        AddonArgs  args
    ) => EnterAirForceOne((AtkUnitBase*)args.Addon.Address);

    private void EnterAirForceOne(AtkUnitBase* addon)
    {
        rideShootingAddon = addon;
        if (rideShootingAddon == null || wasInDuty)
            return;

        FrameworkManager.Instance().Reg(OnFrameworkUpdate, AIR_FORCE_UPDATE_THROTTLE_MS);
        DLog.Debug("[GoldSaucerGATEsHelper] Entered Air Force One GATE Duty! Registered framework update.");
        wasInDuty = true;
    }

    private void OnAddonFinalize
    (
        AddonEvent type,
        AddonArgs  args
    )
    {
        FrameworkManager.Instance().Unreg(OnFrameworkUpdate);
        rideShootingAddon = null;
        wasInDuty         = false;
        lastShotAt        = 0;
        DLog.Debug("[GoldSaucerGATEsHelper] Exited Air Force One Duty. Unregistered framework update and cleaned states.");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!rideShootingAddon->IsAddonAndNodesReady() || fireCachedTarget == null)
            return;

        var now = Environment.TickCount64;
        if (now - lastShotAt < SHOT_INTERVAL_MS)
            return;

        var agent = AgentRideShooting.TryGet();
        if (agent == null)
            return;

        var context = agent->GetContext();
        if (context == 0)
            return;

        var target = FindBestTarget(context);
        if (target == 0)
            return;

        *(Vector3*)(context + 0xCA0) = *(Vector3*)(target + 0x00);
        *(int*)(context + 0xCB0)     = 1;
        *(ushort*)(context + 0xCB4)  = *(ushort*)(target + 0x30);

        fireCachedTarget(context);
        lastShotAt = now;
    }

    private static nint FindBestTarget(nint context)
    {
        var sentinel = *(nint*)(context + 0xC58);
        if (sentinel == 0)
            return 0;

        nint  best      = 0;
        short bestScore = 0;
        var   node      = *(nint*)(sentinel + 0x00);

        for (var i = 0; i < MAX_TARGET_WALK && node != 0 && node != sentinel; i++, node = *(nint*)(node + 0x00))
        {
            var target = *(nint*)(node + 0x10);
            if (target == 0)
                continue;

            var kind       = *(int*)(target + 0x4C);
            var subState   = *(int*)(target + 0x50);
            var targetType = *(nint*)(target + 0x40);

            if (kind != 2 || subState != 0 || targetType == 0)
                continue;

            var score = *(short*)(targetType + 0x04);
            if (score < bestScore)
                continue;

            best      = target;
            bestScore = score;
        }

        return best;
    }

    #endregion

    #region Interop & Types

    private readonly record struct SliceTelegraph(uint EntityID, Vector3 Position, float Rotation, uint HelperType);

    [StructLayout(LayoutKind.Explicit, Size = 0x38)]
    private struct AgentRideShooting
    {
        [FieldOffset(0x00)] public AgentInterface AgentInterface;
        [FieldOffset(0x30)] public nint           AddonEventInterface;

        public nint GetContext() =>
            AddonEventInterface != 0 ? AddonEventInterface - 0x20 : 0;

        public static AgentRideShooting* TryGet()
        {
            var module = AgentModule.Instance();
            return module == null ? null : (AgentRideShooting*)module->GetAgentByInternalId(AgentId.RideShooting);
        }
    }

    #endregion

    #region Constants

    private const uint  GOLD_SAUCER_TERRITORY_ID     = 144;
    private const byte  GATE_ANY_WAY_THE_WIND_BLOWS  = 5;
    private const byte  GATE_SLICE_IS_RIGHT          = 8;
    private const int   CIRCLE_SEGMENTS              = 40;
    private const int   RECT_SEGMENTS                = 20;
    private const float DOT_RADIUS                   = 6f;
    private const float SAFE_SPOT_RADIUS_SQ          = 0.25f * 0.25f;
    private const float HALF_PI                      = MathF.PI * 0.5f;
    private const float MAX_DISTANCE_SQUARED         = 30f * 30f;
    private const float SLICE_RECT_LENGTH            = 25f;
    private const float SLICE_RECT_WIDTH             = 5f;
    private const float SLICE_CIRCLE_RADIUS          = 11f;
    private const long  SLICE_SCAN_INTERVAL_MS       = 50;
    private const long  SLICE_TELEGRAPH_START_MS     = 5_000;
    private const long  SLICE_TELEGRAPH_END_MS       = 12_000;
    private const uint  GIMMICK_SINGLE_RECT          = 2_010_777;
    private const uint  GIMMICK_DOUBLE_RECT          = 2_010_778;
    private const uint  GIMMICK_CIRCLE               = 2_010_779;
    private const uint  COLOUR_WIND_GREEN            = 0xFF00FF00;
    private const uint  COLOUR_WIND_RED              = 0xFF0000FF;
    private const uint  COLOUR_WIND_OUTLINE          = 0xCC000000;
    private const uint  COLOUR_SLICE_BLUE            = 0x26FF0000;
    private const uint  COLOUR_SLICE_GREEN           = 0x2600FF00;
    private const uint  COLOUR_SLICE_RED             = 0x660000FF;
    private const uint  COLOUR_SLICE_RED_OUTLINE     = 0xAA0000FF;
    private const uint  AIR_FORCE_UPDATE_THROTTLE_MS = 30;
    private const long  SHOT_INTERVAL_MS             = 250;
    private const int   MAX_TARGET_WALK              = 128;

    private static readonly Vector3 SafeSpot            = new(66.96f, -4.48f, -24.69f);
    private static readonly float[] CircleSins          = new float[CIRCLE_SEGMENTS];
    private static readonly float[] CircleCoses         = new float[CIRCLE_SEGMENTS];
    private static readonly CompSig FireCachedTargetSig = new("48 8B C4 53 48 81 EC ?? ?? ?? ?? 0F 29 70 ?? 0F 57 C9 0F 29 78 ?? 48 8B D9 F3 0F 10 B9 ?? ?? ?? ?? BA FF FF 00 00");

    #endregion
}
