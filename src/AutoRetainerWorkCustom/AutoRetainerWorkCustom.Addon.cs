#nullable enable

using AddonToolkit.BaseTypes;
using AddonToolkit.Enums;
using AddonToolkit.Nodes;
using DailyRoutines.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DailyRoutines.ModulesPublic;

public unsafe partial class AutoRetainerWorkCustom
{
    private class DRAutoRetainerWork
    (
        AutoRetainerWorkCustom module
    ) : AttachedAddon("RetainerList")
    {
        private FlexLayoutNode? treeListNode;

        protected override void OnSetup
        (
            AtkUnitBase*   addon,
            Span<AtkValue> atkValues
        )
        {
            var width = ContentSize.X;
            treeListNode = new()
            {
                Orientation = LayoutOrientation.Vertical,
                CrossAlign  = LayoutAlignment.Stretch,
                AutoSize    = LayoutAutoSize.Height,
                Position    = ContentStartPosition,
                Size        = new(width, 0f),
                ItemSpacing = 4f,
                OnSizeUpdated = () =>
                {
                    if (treeListNode == null) return;

                    SetWindowSize
                    (
                        Size.X,
                        ContentStartPosition.Y + treeListNode.Height + 16f
                    );
                }
            };

            var isFirstCategory = true;
            foreach (var worker in module.workers)
            {
                var categoryNode = worker.CreateOverlayCategory(width);
                if (categoryNode == null) continue;

                if (isFirstCategory)
                {
                    categoryNode.HeaderNode.IsInitialFocus = true;
                    isFirstCategory                        = false;
                }

                treeListNode.AddNode(categoryNode);

                categoryNode.OnCollapse   = treeListNode.RecalculateLayout;
                categoryNode.OnUncollapse = treeListNode.RecalculateLayout;
            }

            var hintTextNode = new TextNode
            {
                Width     = ContentSize.X,
                TextFlags = TextFlags.WordWrap | TextFlags.MultiLine,
                String    = GetConflictKeyHintText(),
                FontSize  = 12
            };
            AtkColors.Hint.ApplyTo(hintTextNode);
            hintTextNode.Height = hintTextNode.GetTextDrawSize(false).Y;

            treeListNode.AddNode(hintTextNode);

            treeListNode.AttachNode(this);

            treeListNode.RecalculateLayout();
        }

        protected override void OnUpdate
        (
            AtkUnitBase* addon
        )
        {
            foreach (var worker in module.workers)
                worker.UpdateOverlayActionButton();

            base.OnUpdate(addon);
        }
    }
}
