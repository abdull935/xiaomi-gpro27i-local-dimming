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

    internal static class NativeDwm
    {
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static void ApplyRoundedCorners(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int val = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref val, sizeof(int));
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

    internal sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        private readonly ThemePalette palette;

        public ThemedMenuRenderer(ThemePalette palette)
            : base(new ThemedColorTable(palette))
        {
            this.palette = palette;
            RoundedEdges = false;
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
            var rect = new RectangleF(4, 1, Math.Max(4, e.Item.Width - 8), Math.Max(4, e.Item.Height - 2));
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
            // SmallDot indicator (6px * 0.42 radius ~= 2.52px)
            float r = 2.52f;
            using (var b = new SolidBrush(palette.Accent))
                g.FillEllipse(b, cx - r, cy - r, r * 2f, r * 2f);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var p = new Pen(palette.MenuSeparator, 1f))
                e.Graphics.DrawLine(p, 8, y, e.Item.Width - 8, y);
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

    internal sealed class CustomHotkeyDialog : Form
    {
        private const int TEST_HOTKEY_ID = 0x7777;
        private readonly Label previewBox;
        private readonly Label statusLabel;
        private readonly Button saveBtn;
        private readonly Button clearBtn;
        private readonly Button cancelBtn;
        private readonly ThemePalette palette;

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
            Font = new Font("Segoe UI", 8.8f);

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
                Font = new Font("Segoe UI Semibold", 12f),
                BackColor = palette.MenuHoverBg,
                ForeColor = palette.Accent,
                BorderStyle = BorderStyle.FixedSingle
            };

            statusLabel = new Label
            {
                Text = "Tip: Use Ctrl/Alt/Shift + key, or a function key (F1-F24).",
                Left = 16, Top = 92, Width = 308, Height = 36,
                ForeColor = palette.TextSecondary,
                Font = new Font("Segoe UI", 8.2f)
            };

            saveBtn = new Button
            {
                Text = "Save",
                Left = 16, Top = 138, Width = 96, Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = palette.Accent,
                ForeColor = Color.FromArgb(18, 20, 26),
                Font = new Font("Segoe UI Semibold", 8.8f),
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
