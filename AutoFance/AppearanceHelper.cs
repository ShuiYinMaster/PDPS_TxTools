using System;
using System.Drawing;
using System.Reflection;
using Tecnomatix.Engineering;

namespace TxTools.FenceBuilder
{
    /// <summary>
    /// 给 TxSolid 设置外观:颜色和透明度。
    /// 所有 API 走反射 + try/catch,以适配 PS 2402 不同小版本。
    /// </summary>
    public static class AppearanceHelper
    {
        /// <summary>
        /// 设置纯色外观。返回是否成功。
        /// </summary>
        public static bool TrySetColor(TxSolid solid, Color color, Action<string> log)
        {
            if (solid == null) return false;

            // 路径 1: solid.Color = TxColor
            try
            {
                PropertyInfo p = solid.GetType().GetProperty("Color");
                if (p != null && p.CanWrite)
                {
                    object txColor = TryMakeTxColor(color);
                    if (txColor != null)
                    {
                        p.SetValue(solid, txColor, null);
                        return true;
                    }
                }
            }
            catch (Exception ex) { log?.Invoke("[Appearance] Color 属性设置失败: " + ex.Message); }

            // 路径 2: solid.Appearance.Color = TxColor
            try
            {
                PropertyInfo pa = solid.GetType().GetProperty("Appearance");
                if (pa != null)
                {
                    object app = pa.GetValue(solid, null);
                    if (app != null)
                    {
                        PropertyInfo pc = app.GetType().GetProperty("Color");
                        if (pc != null && pc.CanWrite)
                        {
                            object txColor = TryMakeTxColor(color);
                            if (txColor != null)
                            {
                                pc.SetValue(app, txColor, null);
                                return true;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { log?.Invoke("[Appearance] Appearance.Color 设置失败: " + ex.Message); }

            return false;
        }

        /// <summary>
        /// 设置半透明度(0..1, 1=完全透明)。返回是否成功。
        /// PS 不同版本对透明度的暴露不一致,做多路径尝试。
        /// </summary>
        public static bool TrySetTransparency(TxSolid solid, double t, Action<string> log)
        {
            if (solid == null) return false;
            string[] candidates = { "Transparency", "Opacity" };
            foreach (string name in candidates)
            {
                try
                {
                    PropertyInfo p = solid.GetType().GetProperty(name);
                    if (p != null && p.CanWrite)
                    {
                        // Opacity 是 1-t
                        double val = (name == "Opacity") ? (1.0 - t) : t;
                        p.SetValue(solid, val, null);
                        return true;
                    }
                }
                catch (Exception ex) { log?.Invoke("[Appearance] " + name + " 失败: " + ex.Message); }

                try
                {
                    PropertyInfo pa = solid.GetType().GetProperty("Appearance");
                    if (pa != null)
                    {
                        object app = pa.GetValue(solid, null);
                        if (app != null)
                        {
                            PropertyInfo pt = app.GetType().GetProperty(name);
                            if (pt != null && pt.CanWrite)
                            {
                                double val = (name == "Opacity") ? (1.0 - t) : t;
                                pt.SetValue(app, val, null);
                                return true;
                            }
                        }
                    }
                }
                catch { }
            }
            return false;
        }

        private static object TryMakeTxColor(Color c)
        {
            // 1) TxColor(byte r, byte g, byte b)
            try
            {
                Type tcType = Type.GetType("Tecnomatix.Engineering.TxColor, Tecnomatix.Engineering");
                if (tcType != null)
                {
                    ConstructorInfo ctor = tcType.GetConstructor(new[] { typeof(byte), typeof(byte), typeof(byte) });
                    if (ctor != null)
                    {
                        return ctor.Invoke(new object[] { c.R, c.G, c.B });
                    }
                    ctor = tcType.GetConstructor(new[] { typeof(int), typeof(int), typeof(int) });
                    if (ctor != null)
                    {
                        return ctor.Invoke(new object[] { (int)c.R, (int)c.G, (int)c.B });
                    }
                }
            }
            catch { }

            // 2) System.Drawing.Color 直接传(某些版本接受)
            return c;
        }
    }
}