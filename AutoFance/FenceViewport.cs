using System;
using System.Collections.Generic;
using Tecnomatix.Engineering;

namespace TxTools.FenceBuilder
{
    internal static class FenceViewport
    {
        internal sealed class EditPreview
        {
            private readonly TxManipulator _preview;
            private static readonly TxColor Target = new TxColor(220, 88, 240);
            internal bool HasElements { get; private set; }

            internal EditPreview(TxManipulator preview) { _preview = preview; }

            internal void Part(TxSolid part, TxTransformation before, TxTransformation after, TxVector scale)
            {
                var objects = new TxObjectList();
                objects.Add(part);
                var axes = new TxTransformation(before) { Translation = new TxVector() };
                var bounds = new TxBoundingBoxCalculator(objects) { Orientation = axes }.CalculateBoundingBox();
                if (bounds == null || bounds.IsEmpty)
                    throw new InvalidOperationException("无法读取预览部件尺寸：" + part.Name);
                var pivot = axes.Inverse.Transform(before.Translation);
                TxVector Local(TxVector point) => new TxVector((point.X - pivot.X) * (scale?.X ?? 1),
                    (point.Y - pivot.Y) * (scale?.Y ?? 1), (point.Z - pivot.Z) * (scale?.Z ?? 1));
                Outline(after, Local(bounds.Lower), Local(bounds.Higher), Target);
            }

            private void Outline(TxTransformation pose, TxVector low, TxVector high, TxColor color)
            {
                HasElements = true;
                var corners = new TxVector[8];
                for (int i = 0; i < corners.Length; i++)
                    corners[i] = pose.Transform(new TxVector((i & 1) == 0 ? low.X : high.X,
                        (i & 2) == 0 ? low.Y : high.Y, (i & 4) == 0 ? low.Z : high.Z));
                var identity = new TxTransformation();
                for (int i = 0; i < corners.Length; i++)
                    for (int bit = 1; bit <= 4; bit *= 2)
                        if ((i & bit) == 0)
                            _preview.AddElement(new TxManipulatorLineElementData(identity, corners[i], corners[i | bit])
                            { Color = color, Pickable = false, AlwaysOnTop = true });
            }

            internal void Box(TxVector start, TxVector axis, double width, double depth, double height, TxColor color = null)
            {
                if (width <= 0 || depth <= 0 || height <= 0) return;
                Outline(At(start, axis.X, axis.Y), new TxVector(0, -depth / 2, 0), new TxVector(width, depth / 2, height), color ?? Target);
            }

            internal void Panel(TxVector start, TxVector end, FenceParameters style, TxColor color = null)
            {
                double width = FencePanelEdit.Length(start, end);
                if (width <= 0) return;
                var axis = new TxVector((end.X - start.X) / width, (end.Y - start.Y) / width, 0);
                double frame = Math.Max(style.MeshFrameWidth, style.MeshFrameThickness);
                Box(start, axis, width, frame, style.MeshHeight, color);
                var inside = FenceDoubleGate.Along(start, axis, frame);
                Box(new TxVector(inside.X, inside.Y, inside.Z + frame), axis, width - 2 * frame,
                    style.MeshThickness, style.MeshHeight - 2 * frame, color);
            }

            internal void Post(TxVector ground, TxVector axis, FenceParameters style)
            {
                double plate = style.BaseplateMode == BaseplateMode.WithBaseplate ? style.BaseplateThickness : 0;
                double height = style.MeshHeight + style.GroundClearance + style.PostTopMargin;
                var edge = FenceDoubleGate.Along(new TxVector(ground.X, ground.Y, ground.Z + plate), axis, -style.PostWidth / 2);
                Box(edge, axis, style.PostWidth, style.PostThickness, height - plate);
                if (plate > 0)
                    Box(FenceDoubleGate.Along(ground, axis, -style.BaseplateLength / 2), axis, style.BaseplateLength, style.BaseplateWidth, plate);
            }
        }

        internal static void Draw(TxManipulator preview, IReadOnlyList<BaseSegmentChain> chains, FenceLayout layout,
            FenceParameters parameters, IEnumerable<TxVector> firstNodes, BaseSegment invalidSegment,
            FenceSceneBaseline existing = null, IReadOnlyList<TxSolid> removed = null, bool showAddedLinks = false,
            double ground = 0)
        {
            preview.RemoveAllElements();
            var identity = new TxTransformation();
            var pathColor = new TxColor(42, 172, 232);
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
            if (layout != null) DrawLayout(preview, layout, parameters, showAddedLinks);
            preview.Display();
        }

        internal static void DrawLayouts(TxManipulator preview, IEnumerable<FenceLayout> layouts, FenceParameters parameters)
        {
            preview.RemoveAllElements();
            foreach (var layout in layouts) DrawLayout(preview, layout, parameters, false);
            preview.Display();
        }

        private static void DrawLayout(TxManipulator preview, FenceLayout layout, FenceParameters parameters, bool showAddedLinks)
        {
            var postColor = new TxColor(246, 171, 46);
            var frameColor = new TxColor(76, 183, 231);
            var meshColor = new TxColor(135, 210, 237);
            double ground = layout.GroundZ;
            double plate = parameters.BaseplateMode == BaseplateMode.WithBaseplate ? parameters.BaseplateThickness : 0;
            double postHeight = parameters.GroundClearance + parameters.MeshHeight + parameters.PostTopMargin - plate;
            foreach (PostPlacement post in layout.Posts)
            {
                var center = new TxVector(post.CenterXY.X, post.CenterXY.Y, ground + plate + postHeight / 2);
                if (postHeight >= 1) AddBox(preview, center, post.DirAlong, parameters.PostWidth, parameters.PostThickness, postHeight, postColor);
                if (plate > 0)
                    AddBox(preview, new TxVector(center.X, center.Y, ground + plate / 2), post.DirAlong,
                        parameters.BaseplateLength, parameters.BaseplateWidth, plate, postColor);
            }
            double frame = Math.Max(parameters.MeshFrameWidth, parameters.MeshFrameThickness);
            double height = parameters.MeshHeight, bottom = ground + parameters.GroundClearance;
            foreach (MeshPanelPlacement panel in layout.Panels)
            {
                if (showAddedLinks)
                    preview.AddElement(new TxManipulatorLineElementData(new TxTransformation(), panel.LeftPostCenter, panel.RightPostCenter)
                    { Color = new TxColor(42, 172, 232), Pickable = false });
                var axis = panel.DirAlong;
                double width = panel.ActualWidth, inset = parameters.PostWidth / 2 + parameters.PostGap;
                TxVector AtSpan(double span, double z) =>
                    FenceDoubleGate.Along(new TxVector(panel.LeftPostCenter.X, panel.LeftPostCenter.Y, z), axis, inset + span);
                AddBox(preview, AtSpan(width / 2, bottom + frame / 2), axis, width, frame, frame, frameColor);
                AddBox(preview, AtSpan(width / 2, bottom + height - frame / 2), axis, width, frame, frame, frameColor);
                if (height - 2 * frame <= 1) continue;
                double middle = bottom + height / 2;
                AddBox(preview, AtSpan(frame / 2, middle), axis, frame, frame, height - 2 * frame, frameColor);
                AddBox(preview, AtSpan(width - frame / 2, middle), axis, frame, frame, height - 2 * frame, frameColor);
                if (width - 2 * frame > 1)
                    AddBox(preview, AtSpan(width / 2, middle), axis, width - 2 * frame, parameters.MeshThickness, height - 2 * frame, meshColor);
            }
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
