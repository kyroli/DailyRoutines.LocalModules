#nullable enable

using AddonToolkit.BaseTypes;
using AddonToolkit.Enums;
using AddonToolkit.Nodes;
using DailyRoutines.Common.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DailyRoutines.ModulesPublic;

public unsafe partial class AutoRetainerWorkCustom
{
    private class DRAutoRetainerWork
    (
        AutoRetainerWorkCustom module
    ) : AttachedAddon("RetainerList")
    {
        private readonly List<CollapsingHeaderNode> categoryNodes = [];

        private FlexLayoutNode? treeListNode;

        protected override void OnSetup
        (
            AtkUnitBase*   addon,
            Span<AtkValue> atkValues
        )
        {
            categoryNodes.Clear();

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

            foreach (var worker in module.workers)
            {
                var categoryNode = worker.CreateOverlayCategory(width);
                if (categoryNode == null) continue;

                categoryNodes.Add(categoryNode);
                treeListNode.AddNode(categoryNode);

                var updateLayout = () =>
                {
                    treeListNode.RecalculateLayout();
                    ApplyControllerNavigation(addon);
                };
                categoryNode.OnCollapse   = updateLayout;
                categoryNode.OnUncollapse = updateLayout;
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

            ApplyControllerNavigation(addon);

            if (categoryNodes.Count > 0)
                addon->FocusNode = categoryNodes[0].HeaderNode.FocusNode.ResNode;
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

        private void ApplyControllerNavigation
        (
            AtkUnitBase* addon
        )
        {
            if (treeListNode == null) return;

            List<ComponentNode> navigationNodes = [];

            foreach (var categoryNode in categoryNodes)
            {
                var headerNode = categoryNode.HeaderNode;
                navigationNodes.Add(headerNode);

                foreach (var contentNode in categoryNode.GetNodes<ComponentNode>())
                {
                    if (categoryNode.IsCollapsed)
                    {
                        contentNode.NavIndex = 0;
                        contentNode.NavUp    = 0;
                        contentNode.NavDown  = 0;

                        if (addon->FocusNode == contentNode.ResNode || addon->FocusNode == contentNode.FocusNode.ResNode)
                            addon->FocusNode = headerNode.FocusNode.ResNode;
                    }
                    else
                        navigationNodes.Add(contentNode);
                }
            }

            if (navigationNodes.Count == 0) return;

            for (var index = 0; index < navigationNodes.Count; index++)
            {
                navigationNodes[index].NavIndex = index + 1;
                navigationNodes[index].NavUp = index == 0 ?
                                                   navigationNodes.Count :
                                                   index;
                navigationNodes[index].NavDown = index == navigationNodes.Count - 1 ?
                                                     1 :
                                                     index + 2;
            }
        }
    }
}
