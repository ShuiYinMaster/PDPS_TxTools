using System;
using System.Collections.Generic;
using Tecnomatix.Engineering;

namespace TxTools.FenceBuilder
{
    internal static class FenceViewport
    {
        internal static void Draw(TxManipulator preview, IReadOnlyList<BaseSegmentChain> chains, FenceLayout layout,
            FenceParameters parameters, IEnumerable<TxVector> firstNodes, BaseSegment invalidSegment,
            FenceSceneBaseline existing = null, IReadOnlyList<TxSolid> removed = null, bool showAddedLinks = false,
            double ground = 0)
        {
            preview.RemoveAllElements();
            var identity = new TxTransformation();
            var pathColor = new TxColor(42, 172, 232);
            var postColor = new TxColor(246, 171, 46);
            var panelColor = new TxColor(76, 183, 231);
            var invalidColor = new TxColor(230, 94, 62);
            void DrawLine(TxVector a, TxVector b, TxColor color, bool alwaysOnTop = false) => preview.AddElement(
                new TxManipulatorLineElementData(identity, a, b) { Color = color, Pickable = false, AlwaysOnTop = alwaysOnTop });
            void DrawNode(TxVector point, TxColor color, double radius) => preview.AddElement(
                new TxManipulatorSphereElementData(At(point, 1, 0), radius) { Color = color, Pickable = false });
            if (existing != null)
            {
                var existingColor = new TxColor(110, 169, 150);
                var excluded = new HashSet<string>();
                if (removed != null)
                    foreach (var solid in removed) excluded.Add(solid.Id);
                var posts = new Dictionary<string, TxVector>();
                foreach (var item in existing.Posts)
                {
                    if (excluded.Contains(item.Key.Id)) continue;
                    posts[item.Key.Id] = item.Value;
                    DrawNode(item.Value, existingColor, 10);
                }
                TxVector EndPoint(TxSolid post, TxVector edge) => post != null && posts.TryGetValue(post.Id, out var point)
                    ? point : new TxVector(edge.X, edge.Y, ground);
                foreach (var panel in existing.Topology)
                {
                    if (panel.Edit.Solids.Exists(part => excluded.Contains(part.Id))) continue;
                    DrawLine(EndPoint(panel.StartPost, panel.Edit.Hinge), EndPoint(panel.EndPost, panel.Edit.Latch),
                        existingColor, panel.Edit.IsDoubleGate);
                }
            }
            foreach (BaseSegmentChain chain in chains)
            foreach (BaseSegment segment in chain.Segments)
                if (!ReferenceEquals(segment, invalidSegment)) DrawLine(segment.Start, segment.End, pathColor);
            if (invalidSegment != null) DrawLine(invalidSegment.Start, invalidSegment.End, invalidColor);
            foreach (TxVector firstNode in firstNodes)
                DrawNode(firstNode, pathColor, 15);
            if (layout != null)
            {
                double postTop = layout.GroundZ + parameters.GroundClearance + parameters.MeshHeight + parameters.PostTopMargin;
                double postBottom = layout.GroundZ + (parameters.BaseplateMode == BaseplateMode.WithBaseplate
                    ? parameters.BaseplateThickness : 0);
                double panelMidZ = layout.GroundZ + parameters.GroundClearance + parameters.MeshHeight / 2;
                foreach (PostPlacement post in layout.Posts)
                {
                    var center = new TxVector(post.CenterXY.X, post.CenterXY.Y, (postTop + postBottom) / 2);
                    AddBox(preview, center, post.DirAlong, parameters.PostWidth, parameters.PostThickness,
                        postTop - postBottom, postColor);
                    if (parameters.BaseplateMode == BaseplateMode.WithBaseplate)
                    {
                        var baseplateCenter = new TxVector(post.CenterXY.X, post.CenterXY.Y,
                            layout.GroundZ + parameters.BaseplateThickness / 2);
                        AddBox(preview, baseplateCenter, post.DirAlong, parameters.BaseplateLength,
                            parameters.BaseplateWidth, parameters.BaseplateThickness, postColor);
                    }
                }
                foreach (MeshPanelPlacement panel in layout.Panels)
                {
                    if (showAddedLinks) DrawLine(panel.LeftPostCenter, panel.RightPostCenter, pathColor);
                    var center = new TxVector((panel.LeftPostCenter.X + panel.RightPostCenter.X) / 2,
                        (panel.LeftPostCenter.Y + panel.RightPostCenter.Y) / 2, panelMidZ);
                    AddBox(preview, center, panel.DirAlong, panel.ActualWidth,
                        Math.Max(parameters.MeshFrameWidth, parameters.MeshFrameThickness), parameters.MeshHeight, panelColor);
                }
            }
            preview.Display();
        }

        private static void AddBox(TxManipulator preview, TxVector center, TxVector direction,
            double width, double depth, double height, TxColor color)
        {
            var box = new TxManipulatorBoxElementData(At(center, direction.X, direction.Y), new TxVector(width, depth, height))
            {
                Color = color,
                Pickable = false
            };
            preview.AddElement(box);
        }

        private static TxTransformation At(TxVector point, double x, double y) =>
            FenceGeometryBuilder.BoxTransform(point, new TxVector(x, y, 0), new TxVector(0, 0, 1));
    }
}
