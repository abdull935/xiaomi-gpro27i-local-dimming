using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace XiaomiDimming
{
    public sealed class ThemePalette
    {
        public bool IsDark;
        public Color TextPrimary;
        public Color TextSecondary;
        public Color Accent;
        public Color MenuBg;
        public Color MenuBorder;
        public Color MenuHoverBg;
        public Color MenuHoverBorder;
        public Color MenuPressedBg;
        public Color MenuSeparator;
        public Color IndicatorFill;
        public Color IndicatorBorder;
        public Color IndicatorCheckedFill;
        public Color IndicatorGlyph;
        public Color DangerText;

        // Official Windows 11 Fluent 2 dark/light tokens: neutral hover surfaces + WinUI 3 accent reserved for active states
        public static readonly ThemePalette Dark = new ThemePalette
        {
            IsDark = true,
            TextPrimary = Color.FromArgb(243, 245, 248),
            TextSecondary = Color.FromArgb(148, 156, 168),
            Accent = Color.FromArgb(76, 194, 255),
            MenuBg = Color.FromArgb(31, 33, 38),
            MenuBorder = Color.FromArgb(58, 63, 72),
            MenuHoverBg = Color.FromArgb(46, 50, 58),
            MenuHoverBorder = Color.FromArgb(68, 74, 86),
            MenuPressedBg = Color.FromArgb(39, 43, 50),
            MenuSeparator = Color.FromArgb(49, 53, 62),
            IndicatorFill = Color.FromArgb(39, 42, 49),
            IndicatorBorder = Color.FromArgb(94, 102, 116),
            IndicatorCheckedFill = Color.FromArgb(32, 68, 92),
            IndicatorGlyph = Color.FromArgb(248, 251, 255),
            DangerText = Color.FromArgb(245, 118, 118)
        };

        public static readonly ThemePalette Light = new ThemePalette
        {
            IsDark = false,
            TextPrimary = Color.FromArgb(26, 30, 38),
            TextSecondary = Color.FromArgb(104, 114, 130),
            Accent = Color.FromArgb(0, 103, 192),
            MenuBg = Color.FromArgb(249, 250, 252),
            MenuBorder = Color.FromArgb(210, 216, 226),
            MenuHoverBg = Color.FromArgb(236, 240, 246),
            MenuHoverBorder = Color.FromArgb(212, 220, 232),
            MenuPressedBg = Color.FromArgb(226, 232, 240),
            MenuSeparator = Color.FromArgb(226, 231, 239),
            IndicatorFill = Color.FromArgb(242, 244, 248),
            IndicatorBorder = Color.FromArgb(146, 158, 174),
            IndicatorCheckedFill = Color.FromArgb(0, 103, 192),
            IndicatorGlyph = Color.White,
            DangerText = Color.FromArgb(196, 43, 43)
        };

        public static ThemePalette Resolve(ThemeMode mode)
        {
            return mode == ThemeMode.Light ? Light : Dark;
        }
    }

    internal static class GdiHelpers
    {
        public static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Max(1f, radius * 2f);
            if (d > rect.Width) d = rect.Width;
            if (d > rect.Height) d = rect.Height;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void DrawSunburstEmblem(Graphics g, RectangleF bounds, Color primary, Color coreCenter, bool isOn, bool isHalf)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = bounds.X + bounds.Width / 2f;
            float cy = bounds.Y + bounds.Height / 2f;
            float r = Math.Min(bounds.Width, bounds.Height) / 2f;

            if (isOn)
            {
                float rayInner = r * 0.50f;
                float rayOuter = r * (isHalf ? 0.78f : 0.90f);
                float penW = Math.Max(1.6f, r * 0.14f);
                using (var rayPen = new Pen(primary, penW))
                {
                    rayPen.StartCap = LineCap.Round;
                    rayPen.EndCap = LineCap.Round;
                    int rays = isHalf ? 6 : 8;
                    for (int i = 0; i < rays; i++)
                    {
                        double ang = i * (2.0 * Math.PI / rays);
                        g.DrawLine(rayPen,
                            cx + (float)(Math.Cos(ang) * rayInner),
                            cy + (float)(Math.Sin(ang) * rayInner),
                            cx + (float)(Math.Cos(ang) * rayOuter),
                            cy + (float)(Math.Sin(ang) * rayOuter));
                    }
                }
                float coreR = r * 0.38f;
                using (var coreBrush = new SolidBrush(primary))
                    g.FillEllipse(coreBrush, cx - coreR, cy - coreR, coreR * 2f, coreR * 2f);
                float innerR = r * 0.19f;
                using (var innerBrush = new SolidBrush(coreCenter))
                    g.FillEllipse(innerBrush, cx - innerR, cy - innerR, innerR * 2f, innerR * 2f);
            }
            else
            {
                float ringR = r * 0.44f;
                float penW = Math.Max(1.6f, r * 0.14f);
                using (var ringPen = new Pen(primary, penW))
                    g.DrawEllipse(ringPen, cx - ringR, cy - ringR, ringR * 2f, ringR * 2f);
                using (var slashPen = new Pen(coreCenter, penW))
                {
                    slashPen.StartCap = LineCap.Round;
                    slashPen.EndCap = LineCap.Round;
                    float s = r * 0.56f;
                    g.DrawLine(slashPen, cx - s, cy + s, cx + s, cy - s);
                }
            }
        }
    }

    internal static class IconFactory
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public static Icon CreateStatusIcon(Color bgFill, Color ringColor, Color fgColor, bool isOn, bool isHalf)
        {
            using (var bmp = new Bitmap(64, 64))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                using (var bg = new SolidBrush(bgFill))
                    g.FillEllipse(bg, 2f, 2f, 60f, 60f);

                using (var border = new Pen(ringColor, 3.6f))
                    g.DrawEllipse(border, 4.2f, 4.2f, 55.6f, 55.6f);

                GdiHelpers.DrawSunburstEmblem(g, new RectangleF(10f, 10f, 44f, 44f), fgColor, bgFill, isOn, isHalf);

                return BitmapToIcon(bmp);
            }
        }

        public static Icon CreateOffIcon()
        {
            using (var bmp = new Bitmap(64, 64))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                using (var bg = new SolidBrush(Color.FromArgb(44, 48, 56)))
                    g.FillEllipse(bg, 2f, 2f, 60f, 60f);

                using (var border = new Pen(Color.FromArgb(130, 138, 150), 3.0f))
                    g.DrawEllipse(border, 4.2f, 4.2f, 55.6f, 55.6f);

                Color fg = Color.FromArgb(195, 202, 212);
                using (var pen = new Pen(fg, 4.2f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    g.DrawEllipse(pen, 15f, 15f, 34f, 34f);
                    g.DrawLine(pen, 20f, 20f, 44f, 44f);
                }

                return BitmapToIcon(bmp);
            }
        }

        public static Icon CreateErrorIcon()
        {
            using (var bmp = new Bitmap(64, 64))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                using (var bg = new SolidBrush(Color.FromArgb(196, 38, 48)))
                    g.FillEllipse(bg, 2f, 2f, 60f, 60f);

                using (var border = new Pen(Color.FromArgb(242, 92, 102), 3.2f))
                    g.DrawEllipse(border, 4.2f, 4.2f, 55.6f, 55.6f);

                using (var barPen = new Pen(Color.White, 6.2f))
                {
                    barPen.StartCap = LineCap.Round;
                    barPen.EndCap = LineCap.Round;
                    g.DrawLine(barPen, 32f, 17f, 32f, 35f);
                }
                using (var dotBrush = new SolidBrush(Color.White))
                    g.FillEllipse(dotBrush, 28.4f, 42.4f, 7.2f, 7.2f);

                return BitmapToIcon(bmp);
            }
        }

        private static Icon BitmapToIcon(Bitmap bmp)
        {
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using (Icon tmp = Icon.FromHandle(hIcon))
                    return (Icon)tmp.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
    }

    internal static class NativeDwm
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static bool IsWindows11OrGreater()
        {
            try { return Environment.OSVersion.Version.Build >= 22000; }
            catch { return false; }
        }

        public static void ApplyRoundedCorners(IntPtr hwnd)
        {
            ApplyRoundedCorners(hwnd, Color.Empty);
        }

        public static void ApplyRoundedCorners(IntPtr hwnd, Color borderColor)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int val = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref val, sizeof(int));
                if (!borderColor.IsEmpty)
                {
                    // COLORREF is 0x00BBGGRR
                    int colorRef = borderColor.R | (borderColor.G << 8) | (borderColor.B << 16);
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
                }
            }
            catch { }
        }

        public static void ApplyDarkTitleBar(IntPtr hwnd, bool dark)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int val = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
            }
            catch { }
        }
    }

    internal static class DisplayDpiHelper
    {
        private const uint MONITOR_DEFAULTTONEAREST = 2u;
        private const int MDT_EFFECTIVE_DPI = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        /// <summary>
        /// Computes an exact pixel font size and layout scale factor for the monitor under the cursor.
        /// Using GraphicsUnit.Pixel makes the menu 100% immune to WinForms' stale startup-DPI bug when
        /// unplugging a high-DPI 4K primary display and falling back to a 100% 1080p/1440p monitor.
        /// </summary>
        public static void GetMenuMetricsForPoint(Point screenPt, IntPtr menuHwnd, out float fontPx, out float uiScale)
        {
            float monitorDpi = 96.0f;
            try
            {
                var pt = new POINT { X = screenPt.X, Y = screenPt.Y };
                IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out dx, out dy) == 0 && dx >= 96)
                        monitorDpi = dx;
                }
            }
            catch { }

            float monitorScale = monitorDpi / 96.0f;

            Screen scr = Screen.FromPoint(screenPt);
            int screenW = scr != null ? scr.Bounds.Width : 1920;
            // Under PerMonitorV2, Screen.Bounds.Width is already physical pixels on 4K (3840),
            // whereas under System-DPI fallback it is logical pixels; check both safely.
            int physicalW = (screenW >= 3200) ? screenW : (int)Math.Round(screenW * monitorScale);

            // Match native Windows DPI scaling 1:1 (100%=12px, 150%=18px, 200%=24px, 250%=30px, 300%=36px).
            // Only apply a mild readability boost if someone runs 4K at unscaled 100%-125%.
            float uhdBoost = (physicalW >= 3200 && monitorScale <= 1.25f) ? 1.15f : 1.0f;

            uiScale = monitorScale * uhdBoost;
            if (uiScale < 1.0f) uiScale = 1.0f;
            if (uiScale > 3.5f) uiScale = 3.5f;
            fontPx = 12.0f * uiScale;
        }
    }

    internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly ThemePalette palette;
        private readonly float uiScale;

        public ThemedMenuRenderer(ThemePalette palette)
            : this(palette, 1.0f)
        {
        }

        public ThemedMenuRenderer(ThemePalette palette, float uiScale)
            : base(new ThemedColorTable(palette))
        {
            this.palette = palette;
            this.uiScale = uiScale < 1.0f ? 1.0f : uiScale;
            RoundedEdges = false;
        }

        private float EffectiveScale()
        {
            // Strictly use the active monitor's uiScale computed via GetDpiForMonitor.
            // NEVER use Graphics.DpiX here: in .NET 4.8 WinForms, g.DpiX stays permanently
            // stuck at the boot primary display's DPI (e.g. 250%-300% from a 4K TV) even
            // after unplugging it and moving to a 100% 1080p/1440p monitor.
            return uiScale;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(palette.MenuBg))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            // On Windows 11+, DWM draws a native anti-aliased 8px rounded border via DWMWA_BORDER_COLOR
            // so the main menu and every submenu have identical smooth corners without 90-degree clipping.
            if (NativeDwm.IsWindows11OrGreater())
                return;

            var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using (var p = new Pen(palette.MenuBorder, 1f))
                e.Graphics.DrawRectangle(p, r);
        }

        private static float GetVisualCenterY(int itemHeight)
        {
            // Exact center of the hover pill drawn at y=vPad, height=itemHeight-(2*vPad+1)
            return (itemHeight - 1f) / 2f;
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float scale = EffectiveScale();
            int inset = (int)Math.Round(5.0f * scale);
            int localLeft = (e.ToolStrip != null)
                ? Math.Max(1, inset - e.Item.Bounds.Left)
                : inset;
            var owner = e.Item != null ? e.Item.Owner : null;
            int localRight = (owner != null)
                ? Math.Min(e.Item.Width - 1, (owner.Width - 1 - inset) - e.Item.Bounds.Left)
                : (e.Item.Width - inset);

            int vPad = Math.Max(1, (int)Math.Round(1.0f * scale));
            var rect = new RectangleF(localLeft, vPad, Math.Max(4, localRight - localLeft), Math.Max(4, e.Item.Height - (vPad * 2 + 1)));
            if (e.Item.Selected && e.Item.Enabled)
            {
                Color bgCol = e.Item.Pressed ? palette.MenuPressedBg : palette.MenuHoverBg;
                using (var path = GdiHelpers.CreateRoundedRect(rect, 4.5f * scale))
                using (var b = new SolidBrush(bgCol))
                using (var border = new Pen(palette.MenuHoverBorder, Math.Max(1f, scale * 0.75f)))
                {
                    g.FillPath(b, path);
                    g.DrawPath(border, path);
                }
            }

            var mi = e.Item as ToolStripMenuItem;
            if (mi != null)
            {
                float glyphCx = localLeft + 11.5f * scale;
                string kind = mi.Tag as string;
                if (kind == "radio")
                {
                    DrawRadioIndicator(g, e.Item.Height, glyphCx, mi.Checked, mi.Enabled);
                }
                else if (kind == "check")
                {
                    DrawCheckIndicator(g, e.Item.Height, glyphCx, mi.Checked, mi.Enabled);
                }
                else if (!string.IsNullOrEmpty(kind))
                {
                    DrawLeadingGlyph(g, e.Item.Height, glyphCx, kind, mi.Selected && mi.Enabled, mi.Enabled);
                }
            }
        }

        private void DrawLeadingGlyph(Graphics g, int itemHeight, float cx, string kind, bool isHovered, bool isEnabled)
        {
            float scale = EffectiveScale();
            float cy = GetVisualCenterY(itemHeight);

            // Status header live dot: "dot:on" | "dot:off" | "dot:busy" | "dot:error"
            if (kind.StartsWith("dot:", StringComparison.Ordinal))
            {
                Color dotCol = palette.TextSecondary;
                if (kind == "dot:on") dotCol = Color.FromArgb(245, 176, 48);
                else if (kind == "dot:busy") dotCol = palette.Accent;
                else if (kind == "dot:error") dotCol = palette.DangerText;

                float r = 3.5f * scale;
                using (var b = new SolidBrush(dotCol))
                    g.FillEllipse(b, cx - r, cy - r, r * 2f, r * 2f);
                return;
            }

            Color col = !isEnabled
                ? palette.MenuSeparator
                : (kind == "exit" && isHovered ? palette.DangerText
                : (isHovered ? palette.TextPrimary : palette.TextSecondary));

            using (var pen = new Pen(col, 1.3f * scale))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                if (kind == "toggle")
                {
                    // Clean two-way swap arrows
                    float dx = 4.6f * scale;
                    float dy = 2.6f * scale;
                    float ah = 2.0f * scale;
                    g.DrawLine(pen, cx - dx, cy - dy, cx + dx, cy - dy);
                    g.DrawLines(pen, new PointF[] {
                        new PointF(cx + dx - ah, cy - dy - ah),
                        new PointF(cx + dx, cy - dy),
                        new PointF(cx + dx - ah, cy - dy + ah)
                    });
                    g.DrawLine(pen, cx + dx, cy + dy, cx - dx, cy + dy);
                    g.DrawLines(pen, new PointF[] {
                        new PointF(cx - dx + ah, cy + dy - ah),
                        new PointF(cx - dx, cy + dy),
                        new PointF(cx - dx + ah, cy + dy + ah)
                    });
                }
                else if (kind == "settings")
                {
                    // Minimal horizontal sliders icon (clean Fluent style)
                    float w = 5.0f * scale;
                    float dy = 2.8f * scale;
                    float kr = 1.6f * scale;
                    g.DrawLine(pen, cx - w, cy - dy, cx + w, cy - dy);
                    g.DrawLine(pen, cx - w, cy + dy, cx + w, cy + dy);
                    using (var fill = new SolidBrush(palette.MenuBg))
                    {
                        g.FillEllipse(fill, cx + 1.2f * scale - kr, cy - dy - kr, kr * 2f, kr * 2f);
                        g.DrawEllipse(pen, cx + 1.2f * scale - kr, cy - dy - kr, kr * 2f, kr * 2f);
                        g.FillEllipse(fill, cx - 2.0f * scale - kr, cy + dy - kr, kr * 2f, kr * 2f);
                        g.DrawEllipse(pen, cx - 2.0f * scale - kr, cy + dy - kr, kr * 2f, kr * 2f);
                    }
                }
                else if (kind == "theme-light")
                {
                    // Minimal sun
                    float r = 2.6f * scale;
                    g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);
                    float r1 = 4.2f * scale, r2 = 5.6f * scale;
                    for (int i = 0; i < 8; i++)
                    {
                        double a = i * Math.PI / 4.0;
                        g.DrawLine(pen, cx + (float)Math.Cos(a) * r1, cy + (float)Math.Sin(a) * r1,
                            cx + (float)Math.Cos(a) * r2, cy + (float)Math.Sin(a) * r2);
                    }
                }
                else if (kind == "theme-dark")
                {
                    // Minimal crescent moon
                    float r = 4.6f * scale;
                    g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f, 35, 250);
                    g.DrawArc(pen, cx - r * 0.45f, cy - r * 0.85f, r * 1.55f, r * 1.55f, 80, 175);
                }
                else if (kind == "refresh")
                {
                    float r = 4.4f * scale;
                    g.DrawArc(pen, cx - r, cy - r, r * 2f, r * 2f, -50, 290);
                    float ax = cx + r * 0.64f, ay = cy - r * 0.77f;
                    g.DrawLines(pen, new PointF[] {
                        new PointF(ax - 2.6f * scale, ay + 0.3f * scale),
                        new PointF(ax + 0.4f * scale, ay + 0.7f * scale),
                        new PointF(ax + 0.6f * scale, ay - 2.3f * scale)
                    });
                }
                else if (kind == "copy")
                {
                    float s = 3.8f * scale;
                    g.DrawRectangle(pen, cx - s + 1.4f * scale, cy - s + 1.4f * scale, s * 1.65f, s * 1.85f);
                    g.DrawLines(pen, new PointF[] {
                        new PointF(cx - s + 1.4f * scale, cy + s - 1.2f * scale),
                        new PointF(cx - s - 0.8f * scale, cy + s - 1.2f * scale),
                        new PointF(cx - s - 0.8f * scale, cy - s - 0.8f * scale),
                        new PointF(cx + s - 1.2f * scale, cy - s - 0.8f * scale),
                        new PointF(cx + s - 1.2f * scale, cy - s + 1.4f * scale)
                    });
                }
                else if (kind == "exit")
                {
                    // Minimal door + exit arrow
                    float dx = 4.4f * scale, dy = 4.6f * scale;
                    g.DrawLines(pen, new PointF[] {
                        new PointF(cx + 0.5f * scale, cy - dy),
                        new PointF(cx - dx, cy - dy),
                        new PointF(cx - dx, cy + dy),
                        new PointF(cx + 0.5f * scale, cy + dy)
                    });
                    g.DrawLine(pen, cx - 1.0f * scale, cy, cx + dx + 0.6f * scale, cy);
                    g.DrawLines(pen, new PointF[] {
                        new PointF(cx + dx - 1.8f * scale, cy - 2.2f * scale),
                        new PointF(cx + dx + 0.6f * scale, cy),
                        new PointF(cx + dx - 1.8f * scale, cy + 2.2f * scale)
                    });
                }
                else if (kind == "shield")
                {
                    // Minimal admin shield outline
                    float w = 4.4f * scale, h = 5.0f * scale;
                    g.DrawPolygon(pen, new PointF[] {
                        new PointF(cx, cy - h),
                        new PointF(cx + w, cy - h * 0.45f),
                        new PointF(cx + w * 0.78f, cy + h * 0.45f),
                        new PointF(cx, cy + h),
                        new PointF(cx - w * 0.78f, cy + h * 0.45f),
                        new PointF(cx - w, cy - h * 0.45f)
                    });
                }
            }
        }

        private void DrawRadioIndicator(Graphics g, int itemHeight, float cx, bool isChecked, bool isEnabled)
        {
            float scale = EffectiveScale();
            float size = 13f * scale;
            float cy = GetVisualCenterY(itemHeight);
            float x = cx - size / 2f;
            float y = cy - size / 2f;

            Color fillCol = isChecked
                ? (isEnabled ? palette.IndicatorCheckedFill : palette.IndicatorFill)
                : palette.IndicatorFill;
            Color ringCol = isChecked
                ? (isEnabled ? palette.Accent : palette.TextSecondary)
                : (isEnabled ? palette.IndicatorBorder : palette.MenuSeparator);

            using (var fill = new SolidBrush(fillCol))
                g.FillEllipse(fill, x, y, size, size);
            using (var pen = new Pen(ringCol, 1.25f * scale))
                g.DrawEllipse(pen, x, y, size, size);

            if (isChecked)
            {
                float dot = 5.0f * scale;
                using (var b = new SolidBrush(isEnabled ? palette.IndicatorGlyph : palette.TextSecondary))
                    g.FillEllipse(b, cx - dot / 2f, cy - dot / 2f, dot, dot);
            }
        }

        private void DrawCheckIndicator(Graphics g, int itemHeight, float cx, bool isChecked, bool isEnabled)
        {
            float scale = EffectiveScale();
            float size = 13f * scale;
            float cy = GetVisualCenterY(itemHeight);
            var box = new RectangleF(cx - size / 2f, cy - size / 2f, size, size);

            using (var path = GdiHelpers.CreateRoundedRect(box, 3.0f * scale))
            {
                Color fillCol = isChecked
                    ? (isEnabled ? palette.IndicatorCheckedFill : palette.IndicatorFill)
                    : palette.IndicatorFill;
                Color borderCol = isChecked
                    ? (isEnabled ? palette.Accent : palette.TextSecondary)
                    : (isEnabled ? palette.IndicatorBorder : palette.MenuSeparator);

                using (var b = new SolidBrush(fillCol))
                    g.FillPath(b, path);
                using (var pen = new Pen(borderCol, 1.25f * scale))
                    g.DrawPath(pen, path);

                if (isChecked)
                {
                    Color markCol = isEnabled ? palette.IndicatorGlyph : palette.TextSecondary;
                    using (var markPen = new Pen(markCol, 1.7f * scale))
                    {
                        markPen.StartCap = LineCap.Round;
                        markPen.EndCap = LineCap.Round;
                        markPen.LineJoin = LineJoin.Round;
                        g.DrawLines(markPen, new PointF[]
                        {
                            new PointF(box.X + 3.0f * scale, box.Y + 6.7f * scale),
                            new PointF(box.X + 5.4f * scale, box.Y + 9.2f * scale),
                            new PointF(box.X + 10.1f * scale, box.Y + 3.8f * scale)
                        });
                    }
                }
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var mi = e.Item as ToolStripMenuItem;
            bool isShortcutText = (mi != null && !string.IsNullOrEmpty(mi.ShortcutKeyDisplayString) &&
                                   string.Equals(e.Text, mi.ShortcutKeyDisplayString, StringComparison.Ordinal));
            string kind = mi != null ? (mi.Tag as string) : null;

            float scale = EffectiveScale();
            int inset = (int)Math.Round(5.0f * scale);
            int localLeft = (e.ToolStrip != null)
                ? Math.Max(1, inset - e.Item.Bounds.Left)
                : inset;
            var owner = e.Item != null ? e.Item.Owner : null;
            int localRight = (owner != null)
                ? Math.Min(e.Item.Width - 1, (owner.Width - 1 - inset) - e.Item.Bounds.Left)
                : (e.Item.Width - inset);
            int textHeight = Math.Max(1, e.Item.Height - Math.Max(1, (int)Math.Round(1.0f * scale)));

            if (isShortcutText)
            {
                int rightEdge = localRight - (int)Math.Round(10.0f * scale);
                int w = Math.Max(1, rightEdge - localLeft);
                e.TextColor = palette.TextSecondary;
                e.TextRectangle = new Rectangle(localLeft, 0, w, textHeight);
                e.TextFormat = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.HidePrefix;
            }
            else
            {
                int textLeft = localLeft + (int)Math.Round(25.0f * scale);
                int textWidth = Math.Max(1, localRight - textLeft - (int)Math.Round(8.0f * scale));
                e.TextColor = !e.Item.Enabled
                    ? palette.TextSecondary
                    : (kind == "exit" && e.Item.Selected ? palette.DangerText : palette.TextPrimary);
                e.TextRectangle = new Rectangle(textLeft, 0, textWidth, textHeight);
                e.TextFormat = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.HidePrefix;
            }
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var mi = e.Item as ToolStripMenuItem;
            string kind = mi != null ? (mi.Tag as string) : null;
            if (kind == "radio" || kind == "check")
                return;

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = EffectiveScale();
            float cx = e.ImageRectangle.X + e.ImageRectangle.Width / 2f;
            float cy = e.ImageRectangle.Y + e.ImageRectangle.Height / 2f;
            float r = 2.6f * scale;
            using (var b = new SolidBrush(palette.Accent))
                g.FillEllipse(b, cx - r, cy - r, r * 2f, r * 2f);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            float scale = EffectiveScale();
            int inset = (int)Math.Round(5.0f * scale);
            int y = e.Item.Height / 2;
            int left = (e.ToolStrip != null) ? Math.Max(1, inset - e.Item.Bounds.Left) : inset;
            int right = (e.ToolStrip != null) ? Math.Min(e.Item.Width - 1, (e.ToolStrip.Width - 1 - inset) - e.Item.Bounds.Left) : (e.Item.Width - inset);
            using (var p = new Pen(palette.MenuSeparator, Math.Max(1f, (float)Math.Floor(scale))))
                e.Graphics.DrawLine(p, left, y, right, y);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = EffectiveScale();
            int inset = (int)Math.Round(5.0f * scale);
            var owner = e.Item != null ? e.Item.Owner : null;
            int localRight = (owner != null)
                ? Math.Min(e.Item.Width - 1, (owner.Width - 1 - inset) - e.Item.Bounds.Left)
                : (e.Item.Width - inset);
            float cx = localRight - 10.0f * scale;
            float cy = GetVisualCenterY(e.Item.Height);
            float hw = 2.3f * scale;
            float hh = 4.2f * scale;
            Color col = (e.Item.Selected && e.Item.Enabled) ? palette.TextPrimary : palette.TextSecondary;
            using (var pen = new Pen(col, 1.3f * scale))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(cx - hw, cy - hh),
                    new PointF(cx + hw, cy),
                    new PointF(cx - hw, cy + hh)
                });
            }
        }

        private sealed class ThemedColorTable : ProfessionalColorTable
        {
            private readonly ThemePalette p;
            public ThemedColorTable(ThemePalette palette) { p = palette; }
            public override Color ToolStripDropDownBackground { get { return p.MenuBg; } }
            public override Color ImageMarginGradientBegin { get { return p.MenuBg; } }
            public override Color ImageMarginGradientMiddle { get { return p.MenuBg; } }
            public override Color ImageMarginGradientEnd { get { return p.MenuBg; } }
            public override Color MenuBorder { get { return p.MenuBorder; } }
            public override Color MenuItemBorder { get { return Color.Transparent; } }
            public override Color MenuItemSelected { get { return p.MenuHoverBg; } }
            public override Color MenuItemSelectedGradientBegin { get { return p.MenuHoverBg; } }
            public override Color MenuItemSelectedGradientEnd { get { return p.MenuHoverBg; } }
            public override Color SeparatorDark { get { return p.MenuSeparator; } }
            public override Color SeparatorLight { get { return p.MenuSeparator; } }
        }
    }

    internal sealed class CustomHotkeyDialog : Form
    {
        private const int TEST_HOTKEY_ID = 0x7777;
        private readonly Label previewBox;
        private readonly Label statusLabel;
        private readonly Button saveBtn;
        private readonly Button clearBtn;
        private readonly Button cancelBtn;
        private readonly ThemePalette palette;
        private readonly Font dlgFont;
        private readonly Font previewFont;
        private readonly Font statusFont;
        private readonly Font saveFont;

        public uint SelectedModifiers { get; private set; }
        public Keys SelectedKey { get; private set; }
        public string SelectedLabel { get; private set; }
        public bool Cleared { get; private set; }

        public CustomHotkeyDialog(ThemePalette palette, uint currentMods, Keys currentKey, string currentLabel)
        {
            this.palette = palette;
            SelectedModifiers = currentMods;
            SelectedKey = currentKey;
            SelectedLabel = string.IsNullOrEmpty(currentLabel) ? "Listening..." : currentLabel;

            Text = "Custom Global Hotkey";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ClientSize = new Size(340, 185);
            KeyPreview = true;
            BackColor = palette.MenuBg;
            ForeColor = palette.TextPrimary;
            dlgFont = new Font("Segoe UI", 9.5f);
            previewFont = new Font("Segoe UI Semibold", 12f);
            statusFont = new Font("Segoe UI", 8.2f);
            saveFont = new Font("Segoe UI Semibold", 8.8f);
            Font = dlgFont;

            var titleLbl = new Label
            {
                Text = "Press any key combination on your keyboard:",
                Left = 16, Top = 14, Width = 308, Height = 20,
                ForeColor = palette.TextSecondary
            };

            previewBox = new Label
            {
                Text = SelectedLabel,
                Left = 16, Top = 40, Width = 308, Height = 44,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = previewFont,
                BackColor = palette.MenuHoverBg,
                ForeColor = palette.Accent,
                BorderStyle = BorderStyle.FixedSingle
            };

            statusLabel = new Label
            {
                Text = "Tip: Use Ctrl/Alt/Shift + key, or a function key (F1-F24).",
                Left = 16, Top = 92, Width = 308, Height = 36,
                ForeColor = palette.TextSecondary,
                Font = statusFont
            };

            saveBtn = new Button
            {
                Text = "Save",
                Left = 16, Top = 138, Width = 96, Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = palette.Accent,
                ForeColor = Color.FromArgb(18, 20, 26),
                Font = saveFont,
                Enabled = (currentKey != Keys.None)
            };
            saveBtn.FlatAppearance.BorderSize = 0;
            saveBtn.Click += delegate
            {
                Cleared = false;
                DialogResult = DialogResult.OK;
                Close();
            };

            clearBtn = new Button
            {
                Text = "Disable",
                Left = 122, Top = 138, Width = 96, Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = palette.MenuHoverBg,
                ForeColor = palette.TextPrimary
            };
            clearBtn.FlatAppearance.BorderColor = palette.MenuBorder;
            clearBtn.Click += delegate
            {
                SelectedModifiers = 0;
                SelectedKey = Keys.None;
                SelectedLabel = "Disabled";
                Cleared = true;
                DialogResult = DialogResult.OK;
                Close();
            };

            cancelBtn = new Button
            {
                Text = "Cancel",
                Left = 228, Top = 138, Width = 96, Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = palette.MenuHoverBg,
                ForeColor = palette.TextPrimary
            };
            cancelBtn.FlatAppearance.BorderColor = palette.MenuBorder;
            cancelBtn.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            Controls.AddRange(new Control[] { titleLbl, previewBox, statusLabel, saveBtn, clearBtn, cancelBtn });
            HandleCreated += delegate
            {
                NativeDwm.ApplyDarkTitleBar(Handle, palette.IsDark);
                NativeDwm.ApplyRoundedCorners(Handle);
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (dlgFont != null) dlgFont.Dispose();
                if (previewFont != null) previewFont.Dispose();
                if (statusFont != null) statusFont.Dispose();
                if (saveFont != null) saveFont.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys keyCode = keyData & Keys.KeyCode;
            if (keyCode == Keys.Escape)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return true;
            }
            if (IsModifierOnlyKey(keyCode))
            {
                uint held = ExtractModifiers(keyData);
                previewBox.Text = FormatHotkeyCombo(held, Keys.None) + " ...";
                return true;
            }

            uint mods = ExtractModifiers(keyData);
            if (!IsAllowedHotkey(mods, keyCode))
            {
                previewBox.Text = FormatKeyName(keyCode);
                statusLabel.ForeColor = Color.FromArgb(235, 105, 95);
                statusLabel.Text = "Blocked: plain typing key needs Ctrl, Alt, or Shift (or use F1-F24).";
                saveBtn.Enabled = false;
                return true;
            }

            string formatted = FormatHotkeyCombo(mods, keyCode);
            previewBox.Text = formatted;

            bool available = MessageWindow.RegisterHotKey(
                Handle, TEST_HOTKEY_ID, mods | MessageWindow.MOD_NOREPEAT, (uint)keyCode);
            if (available)
                MessageWindow.UnregisterHotKey(Handle, TEST_HOTKEY_ID);

            SelectedModifiers = mods;
            SelectedKey = keyCode;
            SelectedLabel = formatted;
            saveBtn.Enabled = true;

            bool altGrRisk = (mods == (MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT)) &&
                             ((keyCode >= Keys.A && keyCode <= Keys.Z) || (keyCode >= Keys.D0 && keyCode <= Keys.D9));
            if (!available)
            {
                statusLabel.ForeColor = Color.FromArgb(245, 180, 70);
                statusLabel.Text = "Warning: Windows reports this combo is already in use by another app.";
            }
            else if (altGrRisk)
            {
                statusLabel.ForeColor = Color.FromArgb(245, 180, 70);
                statusLabel.Text = "Available! (Note: Ctrl+Alt+Letter can clash with AltGr on EU layouts.)";
            }
            else
            {
                statusLabel.ForeColor = palette.IsDark ? Color.FromArgb(110, 215, 140) : Color.FromArgb(30, 140, 65);
                statusLabel.Text = "Available and ready to save.";
            }
            return true;
        }

        public static bool IsModifierOnlyKey(Keys keyCode)
        {
            return keyCode == Keys.ControlKey || keyCode == Keys.ShiftKey || keyCode == Keys.Menu ||
                   keyCode == Keys.LControlKey || keyCode == Keys.RControlKey ||
                   keyCode == Keys.LShiftKey || keyCode == Keys.RShiftKey ||
                   keyCode == Keys.LMenu || keyCode == Keys.RMenu ||
                   keyCode == Keys.LWin || keyCode == Keys.RWin;
        }

        public static bool IsAllowedHotkey(uint mods, Keys keyCode)
        {
            if (keyCode == Keys.None || IsModifierOnlyKey(keyCode)) return false;
            if ((mods & ~0x0007u) != 0) return false;
            if (mods != 0) return true;
            return (keyCode >= Keys.F1 && keyCode <= Keys.F24) ||
                   keyCode == Keys.Pause || keyCode == Keys.Scroll || keyCode == Keys.PrintScreen ||
                   keyCode == Keys.Insert || keyCode == Keys.Home || keyCode == Keys.End ||
                   keyCode == Keys.PageUp || keyCode == Keys.PageDown;
        }

        private static uint ExtractModifiers(Keys keyData)
        {
            uint m = 0;
            if ((keyData & Keys.Control) == Keys.Control) m |= MessageWindow.MOD_CONTROL;
            if ((keyData & Keys.Alt) == Keys.Alt) m |= MessageWindow.MOD_ALT;
            if ((keyData & Keys.Shift) == Keys.Shift) m |= MessageWindow.MOD_SHIFT;
            return m;
        }

        public static string FormatHotkeyCombo(uint mods, Keys key)
        {
            var parts = new List<string>();
            if ((mods & MessageWindow.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((mods & MessageWindow.MOD_ALT) != 0) parts.Add("Alt");
            if ((mods & MessageWindow.MOD_SHIFT) != 0) parts.Add("Shift");
            if (key != Keys.None) parts.Add(FormatKeyName(key));
            return parts.Count == 0 ? "Disabled" : string.Join(" + ", parts.ToArray());
        }

        private static string FormatKeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((char)('0' + (k - Keys.D0))).ToString();
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "Num" + (k - Keys.NumPad0);
            if (k == Keys.Oemtilde) return "`";
            if (k == Keys.OemMinus) return "-";
            if (k == Keys.Oemplus) return "=";
            if (k == Keys.OemOpenBrackets) return "[";
            if (k == Keys.OemCloseBrackets) return "]";
            if (k == Keys.OemPipe) return "\\";
            if (k == Keys.OemSemicolon) return ";";
            if (k == Keys.OemQuotes) return "'";
            if (k == Keys.Oemcomma) return ",";
            if (k == Keys.OemPeriod) return ".";
            if (k == Keys.OemQuestion) return "/";
            return k.ToString();
        }
    }
}
