using System;
using System.Collections.Generic;
using Tecnomatix.Engineering;

namespace TxTools.FenceBuilder
{
    internal static class FenceViewport
    {
        internal static void Draw(TxManipulator preview, IReadOnlyList<BaseSegmentChain> chains, FenceLayout layout,
            FenceParameters parameters, IEnumerable<TxVector> firstNodes, BaseSegment invalidSegment)
        {
            preview.RemoveAllElements();
            var identity = new TxTransformation();
            var pathColor = new TxColor(42, 172, 232);
            var postColor = new TxColor(246, 171, 46);
            var panelColor = new TxColor(76, 183, 231);
            var invalidColor = new TxColor(230, 94, 62);
            foreach (BaseSegmentChain chain in chains)
            foreach (BaseSegment segment in chain.Segments)
            {
                var line = new TxManipulatorLineElementData(identity, segment.Start, segment.End)
                {
                    Color = ReferenceEquals(segment, invalidSegment) ? invalidColor : pathColor,
                    Pickable = false
                };
                preview.AddElement(line);
            }
            foreach (TxVector firstNode in firstNodes)
            {
                var marker = new TxManipulatorSphereElementData(At(firstNode, 1, 0), 15)
                {
                    Color = pathColor,
                    Pickable = false
                };
                preview.AddElement(marker);
            }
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
