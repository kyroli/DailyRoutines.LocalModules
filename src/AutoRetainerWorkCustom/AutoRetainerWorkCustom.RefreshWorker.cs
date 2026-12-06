#nullable enable

using AddonToolkit.Nodes;
using DailyRoutines.Extensions;
using OmenTools.Threading.TaskHelper;

namespace DailyRoutines.ModulesPublic;

public partial class AutoRetainerWorkCustom
{
    private class RefreshWorker
    (
        AutoRetainerWorkCustom module
    ) : RetainerWorkerBase(module)
    {
        private TaskHelper? taskHelper;

        public override bool DrawConfigCondition() => false;

        public override bool IsWorkerBusy() => taskHelper?.IsBusy ?? false;

        public override void Init() => taskHelper ??= new() { TimeoutMS = 15_000 };

        public override void Uninit()
        {
            taskHelper?.Abort();
            taskHelper?.Dispose();
            taskHelper = null;
        }

        public override CollapsingHeaderNode CreateOverlayCategory
        (
            float width
        ) =>
            CreateOverlayCategory
            (
                GetLoc("AutoRetainerWork-Refresh-Title"),
                width,
                CreateOverlayActionButton(EnqueueRetainersRefresh, () => taskHelper?.Abort(), width)
            );

        private void EnqueueRetainersRefresh()
        {
            if (taskHelper == null || taskHelper.AbortByConflictKey(Module)) return;
            if (Module.IsAnyOtherWorkerBusy(typeof(RefreshWorker))) return;

            var count = GetValidRetainerCount(_ => true, out var validRetainers);
            if (count == 0) return;

            validRetainers.ForEach
            (index =>
                {
                    taskHelper.Enqueue
                    (
                        () => taskHelper.AbortByConflictKey(Module) || Module.EnterRetainer(index),
                        $"选择进入 {index} 号雇员"
                    );
                    taskHelper.Enqueue
                    (
                        () => taskHelper.AbortByConflictKey(Module) || LeaveRetainer(),
                        "回到雇员列表"
                    );
                }
            );
        }
    }
}
