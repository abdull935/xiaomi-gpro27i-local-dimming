using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace XiaomiDimming
{
    public enum ThemeMode
    {
        Dark,
        Light
    }

    public sealed class ThemePalette
    {
        public bool IsDark;
        public Color TextPrimary;
        public Color TextSecondary;
        public Color Accent;
        public Color MenuBg;
        public Color MenuBorder;
        public Color MenuHoverBg;
        public Color MenuSeparator;

        public static readonly ThemePalette Dark = new ThemePalette
        {
            IsDark = true,
            TextPrimary = Color.FromArgb(242, 245, 250),
            TextSecondary = Color.FromArgb(156, 166, 184),
            Accent = Color.FromArgb(245, 166, 35),
            MenuBg = Color.FromArgb(26, 29, 37),
            MenuBorder = Color.FromArgb(52, 59, 74),
            MenuHoverBg = Color.FromArgb(44, 50, 65),
            MenuSeparator = Color.FromArgb(46, 52, 66)
        };

        public static readonly ThemePalette Light = new ThemePalette
        {
            IsDark = false,
            TextPrimary = Color.FromArgb(22, 27, 37),
            TextSecondary = Color.FromArgb(95, 106, 125),
            Accent = Color.FromArgb(224, 134, 0),
            MenuBg = Color.FromArgb(252, 253, 255),
            MenuBorder = Color.FromArgb(212, 220, 232),
            MenuHoverBg = Color.FromArgb(234, 240, 248),
            MenuSeparator = Color.FromArgb(226, 232, 240)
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

        public static Icon CreateStatusIcon(Color primary, Color accent, bool isOn, bool isHalf)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (var bg = new SolidBrush(Color.FromArgb(245, 22, 25, 33)))
                    g.FillEllipse(bg, 1f, 1f, 30f, 30f);

                using (var border = new Pen(primary, 2.0f))
                    g.DrawEllipse(border, 2.2f, 2.2f, 27.6f, 27.6f);

                GdiHelpers.DrawSunburstEmblem(g, new RectangleF(4f, 4f, 24f, 24f), primary, accent, isOn, isHalf);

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
    }

    internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly ThemePalette palette;

        public ThemedMenuRenderer(ThemePalette palette)
            : base(new ThemedColorTable(palette))
        {
            this.palette = palette;
            RoundedEdges = true;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var b = new SolidBrush(palette.MenuBg))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using (var p = new Pen(palette.MenuBorder, 1f))
                e.Graphics.DrawRectangle(p, r);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var rect = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Selected && e.Item.Enabled)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = GdiHelpers.CreateRoundedRect(rect, 5f))
                using (var b = new SolidBrush(palette.MenuHoverBg))
                    e.Graphics.FillPath(b, path);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? palette.TextPrimary : palette.TextSecondary;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = e.ImageRectangle.X + e.ImageRectangle.Width / 2f;
            float cy = e.ImageRectangle.Y + e.ImageRectangle.Height / 2f;
            using (var b = new SolidBrush(palette.Accent))
                g.FillEllipse(b, cx - 3.5f, cy - 3.5f, 7f, 7f);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var p = new Pen(palette.MenuSeparator, 1f))
                e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = palette.TextSecondary;
            base.OnRenderArrow(e);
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
}
