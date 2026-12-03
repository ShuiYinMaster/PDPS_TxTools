using System;
using System.Drawing;
using Tecnomatix.Engineering;
using Tecnomatix.Engineering.DataTypes.Graphics;

namespace TxTools.Common
{
    internal static class ViewportDrawing
    {
        private static object _owner;

        internal static bool TryBegin(object owner)
        {
            if (_owner != null) return false;
            _owner = owner;
            return true;
        }

        internal static void End(object owner)
        {
            if (ReferenceEquals(_owner, owner)) _owner = null;
        }

        internal static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private static readonly TxGraphicsSingleObjectPickParameters VertexPick = PickParameters(
            TxGraphicsSnapParameters.TxSnapTarget.Vertex);
        private static readonly TxGraphicsSingleObjectPickParameters EdgePick = PickParameters(
            TxGraphicsSnapParameters.TxSnapTarget.Edge);

        internal static TxVector PointOnGround(TxGraphicViewer viewer, Point pixel, double groundZ, bool snap, bool keepSnapElevation = false)
        {
            if (snap)
            {
                try
                {
                    TxVector snapped = SnapPoint(viewer, pixel, VertexPick) ?? SnapPoint(viewer, pixel, EdgePick);
                    if (snapped != null) return keepSnapElevation ? snapped : new TxVector(snapped.X, snapped.Y, groundZ);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine("[ViewportDrawing] Model snap unavailable: " + ex.Message);
                }
            }
            return ProjectToGround(viewer, pixel, groundZ);
        }

        private static TxVector ProjectToGround(TxGraphicViewer viewer, Point pixel, double groundZ)
        {
            var view = viewer.ViewPointData;
            TxVector reference = view?.ReferencePoint ?? new TxVector(0, 0, groundZ);
            TxVector eye = view?.Position;
            if (eye != null)
            {
                // 用两个不同的相机空间参考深度，避免 SDK 从原始点沿用同一个深度。
                var nearReference = new TxVector((eye.X + reference.X) / 2, (eye.Y + reference.Y) / 2,
                    (eye.Z + reference.Z) / 2);
                TxVector near = AtScreenDepth(viewer, pixel, nearReference);
                TxVector far = AtScreenDepth(viewer, pixel, reference);
                TxVector ground = IntersectGround(near, far, groundZ);
                if (AtCursor(viewer, pixel, ground)) return ground;
            }

            // 由同一标高上的四个投影点反解坐标。整个过程只使用相机，无需命中场景几何。
            RectangleF rectangle = viewer.ViewRectangle;
            double step = Math.Max(1, Math.Min(rectangle.Width, rectangle.Height) / 8);
            double x = reference.X - step / 2, y = reference.Y - step / 2;
            TxVector result = InvertGroundProjection(pixel, x, y, step, groundZ,
                viewer.PointScreenCoordinates(new TxVector(x, y, groundZ)),
                viewer.PointScreenCoordinates(new TxVector(x + step, y, groundZ)),
                viewer.PointScreenCoordinates(new TxVector(x + step, y + step, groundZ)),
                viewer.PointScreenCoordinates(new TxVector(x, y + step, groundZ)));
            return AtCursor(viewer, pixel, result) ? result : null;
        }

        private static TxVector AtScreenDepth(TxGraphicViewer viewer, Point pixel, TxVector reference)
        {
            TxVector screen = viewer.PointScreenCoordinates(reference);
            return screen == null ? null : viewer.PointWorldCoordinates(reference, new TxVector(pixel.X, pixel.Y, screen.Z));
        }

        private static bool AtCursor(TxGraphicViewer viewer, Point pixel, TxVector world)
        {
            if (world == null) return false;
            TxVector screen = viewer.PointScreenCoordinates(world);
            return screen != null && Math.Abs(screen.X - pixel.X) <= 2 && Math.Abs(screen.Y - pixel.Y) <= 2;
        }

        internal static TxVector IntersectGround(TxVector near, TxVector far, double groundZ)
        {
            if (near == null || far == null) return null;
            double dz = far.Z - near.Z;
            if (Math.Abs(dz) < 1e-8) return null;
            double t = (groundZ - near.Z) / dz;
            double x = near.X + t * (far.X - near.X);
            double y = near.Y + t * (far.Y - near.Y);
            return IsFinite(x) && IsFinite(y) ? new TxVector(x, y, groundZ) : null;
        }

        internal static TxVector InvertGroundProjection(Point pixel, double x, double y, double step, double z,
            TxVector p00, TxVector p10, TxVector p11, TxVector p01)
        {
            if (p00 == null || p10 == null || p11 == null || p01 == null) return null;
            // 四点定义平面到屏幕的单应变换，既适用于正交视图，也适用于透视视图。
            double dx1 = p10.X - p11.X, dx2 = p01.X - p11.X, dx3 = p00.X - p10.X + p11.X - p01.X;
            double dy1 = p10.Y - p11.Y, dy2 = p01.Y - p11.Y, dy3 = p00.Y - p10.Y + p11.Y - p01.Y;
            double scale = dx1 * dy2 - dx2 * dy1;
            if (!IsFinite(scale) || Math.Abs(scale) < 1e-6) return null;
            double g = (dx3 * dy2 - dx2 * dy3) / scale, h = (dx1 * dy3 - dx3 * dy1) / scale;
            double a = p10.X - p00.X + g * (p10.X - pixel.X);
            double b = p01.X - p00.X + h * (p01.X - pixel.X);
            double c = p10.Y - p00.Y + g * (p10.Y - pixel.Y);
            double d = p01.Y - p00.Y + h * (p01.Y - pixel.Y);
            double det = a * d - b * c;
            if (!IsFinite(det) || Math.Abs(det) < 1e-6) return null;
            double px = pixel.X - p00.X, py = pixel.Y - p00.Y;
            double u = (px * d - b * py) / det, v = (a * py - px * c) / det;
            double worldX = x + u * step, worldY = y + v * step;
            return 1 + g * u + h * v > 1e-8 && IsFinite(worldX) && IsFinite(worldY)
                ? new TxVector(worldX, worldY, z) : null;
        }

        private static TxGraphicsSingleObjectPickParameters PickParameters(TxGraphicsSnapParameters.TxSnapTarget target)
        {
            return new TxGraphicsSingleObjectPickParameters(new TxGraphicsSnapParameters(target,
                TxGraphicsSnapParameters.TxPlaneCalculation.None));
        }

        private static TxVector SnapPoint(TxGraphicViewer viewer, Point pixel, TxGraphicsSingleObjectPickParameters parameters)
        {
            TxGraphicsPickData hit = viewer.PickSingleObject(pixel.X, pixel.Y, parameters);
            if (hit == null || !hit.IsValid || !(hit.Object is ITxLocatableObject obj) || hit.SnappedLocation == null)
                return null;
            if (obj is TxManipulator) return null;
            TxVector world = obj.AbsoluteLocation.Transform(hit.SnappedLocation.Translation);
            TxVector screen = viewer.PointScreenCoordinates(world);
            if (screen == null) return null;
            double dx = screen.X - pixel.X;
            double dy = screen.Y - pixel.Y;
            return dx * dx + dy * dy <= 12 * 12 ? world : null;
        }

    }
}
