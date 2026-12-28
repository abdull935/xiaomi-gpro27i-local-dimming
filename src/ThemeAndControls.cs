using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace XiaomiDimming
{
    // =========================================================================
    // Sequoia Grouped Inset Popover Sheet (250 x 316 logical px)
    // Pure WinForms + GDI/TextRenderer, PerMonitorV2 DPI-safe, zero external deps.
    // =========================================================================

    internal sealed class HotkeyPresetInfo
    {
        public readonly string Id;
        public readonly string Label;
        public readonly string ShortLabel;
        public HotkeyPresetInfo(string id, string label, string shortLabel) { Id = id; Label = label; ShortLabel = shortLabel; }
    }

    internal sealed class UiSnapshot
    {
        public DimmingState CurrentState;
        public bool IsBusy;
        public string Vendor;
        public string Connector;
        public string FirmwareProfile;
        public string PanelId;
        public bool UnverifiedOverride;
        public string LastErrorShort;
        public bool IntelNeedsAdmin;
        public string ColorModeLabel;
        public bool IsHdrActive;
        public bool EnforceMode;
        public DimmingState DesiredModeSdr;
        public DimmingState DesiredModeHdr;
        public DimmingState ToggleTarget;
        public LeftClickAction LeftClick;
        public string HotkeyId;
        public string HotkeyShortLabel;
        public bool HotkeyDisabled;
        public bool HotkeyConflict;
        public bool IsCustomHotkey;
        public ThemeMode Theme;
        public bool ShowNotifications;
        public bool StartupEnabled;
        public bool IsElevated;
        public string AppVersionText;
        public string RegisterSummary;
    }

    internal sealed class UiActions
    {
        public HotkeyPresetInfo[] HotkeyPresets;
        public Action<DimmingState> SetMode;
        public Action Toggle;
        public Action<DimmingState> SetToggleTarget;
        public Action<LeftClickAction> SetLeftClick;
        public Action<string> SelectHotkey;
        public Action OpenCustomHotkey;
        public Action ToggleEnforce;
        public Action<bool, DimmingState> SetEnforceTarget;
        public Action ToggleTheme;
        public Action ToggleNotifications;
        public Action ToggleStartup;
        public Action RefreshStatus;
        public Action CopyDiagnostics;
        public Action CheckForUpdates;
        public Action RestartAsAdmin;
        public Action ExitApp;
        public Action OnPopupClosed;
    }

    internal interface ITrayPopupUi : IDisposable
    {
        bool IsPopupVisible { get; }
        void ShowAt(Point anchorPt, UiSnapshot state);
        void HidePopup();
        void UpdateState(UiSnapshot state);
        void InvalidateDpiMetrics();
    }

    internal static class TrayUiFactory
    {
        public static ITrayPopupUi Create(UiActions actions) { return new SequoiaPopoverSheet(actions); }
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
        public Color DangerText;

        public static readonly ThemePalette Dark = new ThemePalette
        {
            IsDark = true,
            TextPrimary = Color.FromArgb(244, 245, 248),
            TextSecondary = Color.FromArgb(152, 156, 168),
            Accent = Color.FromArgb(10, 132, 255),
            MenuBg = Color.FromArgb(26, 27, 32),
            MenuBorder = Color.FromArgb(56, 59, 68),
            MenuHoverBg = Color.FromArgb(46, 48, 56),
            DangerText = Color.FromArgb(255, 69, 58)
        };

        public static readonly ThemePalette Light = new ThemePalette
        {
            IsDark = false,
            TextPrimary = Color.FromArgb(28, 28, 32),
            TextSecondary = Color.FromArgb(106, 110, 120),
            Accent = Color.FromArgb(0, 122, 255),
            MenuBg = Color.FromArgb(238, 240, 244),
            MenuBorder = Color.FromArgb(204, 208, 218),
            MenuHoverBg = Color.FromArgb(226, 230, 238),
            DangerText = Color.FromArgb(215, 0, 21)
        };

        public static ThemePalette Resolve(ThemeMode mode) { return mode == ThemeMode.Light ? Light : Dark; }
    }

    internal static class NativeCursor
    {
        private const int IDC_ARROW = 32512;
        private const int IDC_HAND = 32649;

        [DllImport("user32.dll")]
        private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr hCursor);

        /// <summary>
        /// Always applies OS-shared system cursors (IDC_HAND / IDC_ARROW) instead of .NET 4.8's
        /// private Cursors.Hand resource, which shrinks to micro-size under Windows 11 PerMonitorV2
        /// after disconnecting a 300% DPI 4K primary monitor.
        /// </summary>
        public static void Apply(bool hand)
        {
            try
            {
                IntPtr h = LoadCursor(IntPtr.Zero, new IntPtr(hand ? IDC_HAND : IDC_ARROW));
                if (h != IntPtr.Zero) SetCursor(h);
            }
            catch { }
        }
    }

    internal static class GdiHelpers
    {
        public const TextFormatFlags FlagsLeft =
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;

        public const TextFormatFlags FlagsCenter =
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

        public const TextFormatFlags FlagsRight =
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

        public static Font CreateCrispFont(string[] candidates, float sizePx, FontStyle style)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                try
                {
                    var f = new Font(candidates[i], sizePx, style, GraphicsUnit.Pixel);
                    if (string.Equals(f.Name, candidates[i], StringComparison.OrdinalIgnoreCase))
                        return f;
                    f.Dispose();
                }
                catch { }
            }
            return new Font("Segoe UI", sizePx, style, GraphicsUnit.Pixel);
        }

        public static int MeasureTextWidth(Graphics g, string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            return TextRenderer.MeasureText(g, text, font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width;
        }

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
            float cx = bounds.X + bounds.Width / 2f, cy = bounds.Y + bounds.Height / 2f, r = Math.Min(bounds.Width, bounds.Height) / 2f;
            if (isOn)
            {
                float rayInner = r * 0.50f, rayOuter = r * (isHalf ? 0.78f : 0.90f), penW = Math.Max(1.4f, r * 0.14f);
                using (var rayPen = new Pen(primary, penW))
                {
                    rayPen.StartCap = LineCap.Round; rayPen.EndCap = LineCap.Round;
                    int rays = isHalf ? 6 : 8;
                    for (int i = 0; i < rays; i++)
                    {
                        double ang = i * (2.0 * Math.PI / rays);
                        g.DrawLine(rayPen, cx + (float)(Math.Cos(ang) * rayInner), cy + (float)(Math.Sin(ang) * rayInner),
                            cx + (float)(Math.Cos(ang) * rayOuter), cy + (float)(Math.Sin(ang) * rayOuter));
                    }
                }
                float coreR = r * 0.38f; using (var b = new SolidBrush(primary)) g.FillEllipse(b, cx - coreR, cy - coreR, coreR * 2f, coreR * 2f);
                float innerR = r * 0.19f; using (var b = new SolidBrush(coreCenter)) g.FillEllipse(b, cx - innerR, cy - innerR, innerR * 2f, innerR * 2f);
            }
            else
            {
                float ringR = r * 0.44f, penW = Math.Max(1.4f, r * 0.14f);
                using (var p = new Pen(primary, penW)) g.DrawEllipse(p, cx - ringR, cy - ringR, ringR * 2f, ringR * 2f);
                using (var p = new Pen(primary, penW)) { p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; float s = r * 0.52f; g.DrawLine(p, cx - s, cy + s, cx + s, cy - s); }
            }
        }

        public static DimmingState CycleDimmingLevel(DimmingState cur)
        {
            if (cur == DimmingState.Off) return DimmingState.Low;
            if (cur == DimmingState.Low) return DimmingState.Medium;
            if (cur == DimmingState.Medium) return DimmingState.High;
            return DimmingState.Off;
        }

        public static string ShortModeLabel(DimmingState st)
        {
            if (st == DimmingState.High) return "High";
            if (st == DimmingState.Medium) return "Med";
            if (st == DimmingState.Low) return "Low";
            if (st == DimmingState.Off) return "Off";
            return "Auto";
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
                g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(bgFill)) g.FillEllipse(bg, 2f, 2f, 60f, 60f);
                using (var border = new Pen(ringColor, 3.6f)) g.DrawEllipse(border, 4.2f, 4.2f, 55.6f, 55.6f);
                GdiHelpers.DrawSunburstEmblem(g, new RectangleF(10f, 10f, 44f, 44f), fgColor, bgFill, isOn, isHalf);
                return BitmapToIcon(bmp);
            }
        }

        public static Icon CreateOffIcon()
        {
            using (var bmp = new Bitmap(64, 64))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(44, 48, 56))) g.FillEllipse(bg, 2f, 2f, 60f, 60f);
                using (var border = new Pen(Color.FromArgb(130, 138, 150), 3.0f)) g.DrawEllipse(border, 4.2f, 4.2f, 55.6f, 55.6f);
                using (var pen = new Pen(Color.FromArgb(195, 202, 212), 4.2f))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                    g.DrawEllipse(pen, 15f, 15f, 34f, 34f); g.DrawLine(pen, 20f, 20f, 44f, 44f);
                }
                return BitmapToIcon(bmp);
            }
        }

        public static Icon CreateErrorIcon()
        {
            using (var bmp = new Bitmap(64, 64))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.Clear(Color.Transparent);
                using (var bg = new SolidBrush(Color.FromArgb(196, 38, 48))) g.FillEllipse(bg, 2f, 2f, 60f, 60f);
                using (var border = new Pen(Color.FromArgb(242, 92, 102), 3.2f)) g.DrawEllipse(border, 4.2f, 4.2f, 55.6f, 55.6f);
                using (var barPen = new Pen(Color.White, 6.2f)) { barPen.StartCap = LineCap.Round; barPen.EndCap = LineCap.Round; g.DrawLine(barPen, 32f, 17f, 32f, 35f); }
                using (var dotBrush = new SolidBrush(Color.White)) g.FillEllipse(dotBrush, 28.4f, 42.4f, 7.2f, 7.2f);
                return BitmapToIcon(bmp);
            }
        }

        private static Icon BitmapToIcon(Bitmap bmp)
        {
            IntPtr hIcon = bmp.GetHicon();
            try { using (Icon tmp = Icon.FromHandle(hIcon)) return (Icon)tmp.Clone(); }
            finally { DestroyIcon(hIcon); }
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

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        public static bool IsWindows11OrGreater()
        {
            try { return Environment.OSVersion.Version.Build >= 22000; }
            catch { return false; }
        }

        public static void ApplySheetFrame(IntPtr hwnd, bool dark, Color borderColor)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                int darkVal = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));
                int corner = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
                if (!borderColor.IsEmpty)
                {
                    int colorRef = borderColor.R | (borderColor.G << 8) | (borderColor.B << 16);
                    DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
                }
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

        public static void GetMenuMetricsForPoint(Point screenPt, IntPtr hwnd, out float fontPx, out float uiScale)
        {
            float monitorDpi = 96.0f;
            try
            {
                var pt = new POINT { X = screenPt.X, Y = screenPt.Y };
                IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero)
                {
                    uint dx, dy;
                    if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out dx, out dy) == 0 && dx >= 96) monitorDpi = dx;
                }
            }
            catch { }
            float monitorScale = monitorDpi / 96.0f;
            Screen scr = Screen.FromPoint(screenPt);
            int screenW = scr != null ? scr.Bounds.Width : 1920;
            int physicalW = (screenW >= 3200) ? screenW : (int)Math.Round(screenW * monitorScale);
            float uhdBoost = (physicalW >= 3200 && monitorScale <= 1.25f) ? 1.10f : 1.0f;
            uiScale = Math.Max(1.0f, Math.Min(3.5f, monitorScale * uhdBoost));
            fontPx = 12.0f * uiScale;
        }

        public static Point ComputeAnchoredPosition(Point anchorPt, Size popupSize, float uiScale)
        {
            Screen scr = Screen.FromPoint(anchorPt);
            Rectangle wa = scr != null ? scr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            Rectangle sb = scr != null ? scr.Bounds : Screen.PrimaryScreen.Bounds;
            int margin = Math.Max(6, (int)Math.Round(10.0f * uiScale));

            int x, y;
            if (wa.Top > sb.Top) { x = anchorPt.X - popupSize.Width / 2; y = wa.Top + margin; }
            else if (wa.Left > sb.Left) { x = wa.Left + margin; y = anchorPt.Y - popupSize.Height / 2; }
            else if (wa.Right < sb.Right) { x = wa.Right - margin - popupSize.Width; y = anchorPt.Y - popupSize.Height / 2; }
            else
            {
                x = anchorPt.X - popupSize.Width / 2;
                if (wa.Right - anchorPt.X < popupSize.Width) x = wa.Right - margin - popupSize.Width;
                y = wa.Bottom - margin - popupSize.Height;
            }
            if (x + popupSize.Width > wa.Right - margin) x = wa.Right - margin - popupSize.Width;
            if (x < wa.Left + margin) x = wa.Left + margin;
            if (y + popupSize.Height > wa.Bottom - margin) y = wa.Bottom - margin - popupSize.Height;
            if (y < wa.Top + margin) y = wa.Top + margin;
            return new Point(x, y);
        }
    }

    // =========================================================================
    // Sequoia Grouped Inset Sheet (250 x 316)
    // =========================================================================
    internal sealed class SequoiaPopoverSheet : Form, ITrayPopupUi
    {
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int CS_DROPSHADOW = 0x00020000;
        private const int WM_SETCURSOR = 0x0020;
        private const int WM_DPICHANGED = 0x02E0;
        private const int HTCLIENT = 1;

        private sealed class HitBox
        {
            public string Id;
            public Rectangle Bounds;
            public Action OnClick;
        }

        private readonly UiActions actions;
        private readonly List<HitBox> hits = new List<HitBox>();
        private UiSnapshot snap;
        private Point lastAnchorPt;
        private float uiScale = 1.0f;
        private float cachedFontScale = -1.0f;
        private bool inPrefs = false;
        private bool diagCopied = false;
        private string hoveredId = null;
        private string pressedId = null;
        private int focusedIdx = -1;
        private bool suppressDeactivate = false;

        private Font fontTitle;
        private Font fontBody;
        private Font fontSub;
        private Font fontMono;

        // Shared single-source-of-truth card & static badge rects computed during RebuildLayout
        private Rectangle card1Rect, card2Rect, card3Rect;
        private Rectangle versionBadgeRect;
        private Rectangle pCard1Rect, pCard2Rect, pCard3Rect;

        public SequoiaPopoverSheet(UiActions actions)
        {
            this.actions = actions;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW;
                if (!NativeDwm.IsWindows11OrGreater()) cp.ClassStyle |= CS_DROPSHADOW;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_SETCURSOR && ((m.LParam.ToInt64() & 0xFFFF) == HTCLIENT))
            {
                NativeCursor.Apply(hoveredId != null);
                m.Result = new IntPtr(1);
                return;
            }
            if (m.Msg == WM_DPICHANGED)
            {
                // Bounds and fonts are computed directly from DisplayDpiHelper per monitor;
                // block WinForms default auto-scaling from distorting the popup size.
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        public bool IsPopupVisible { get { return Visible; } }
        public void InvalidateDpiMetrics() { cachedFontScale = -1.0f; }
        private int P(float v) { return (int)Math.Round(v * uiScale); }
        private float S(float v) { return v * uiScale; }

        public void ShowAt(Point anchorPt, UiSnapshot state)
        {
            snap = state; lastAnchorPt = anchorPt; inPrefs = false; diagCopied = false;
            hoveredId = null; pressedId = null; focusedIdx = -1;
            float fontPx, scale;
            DisplayDpiHelper.GetMenuMetricsForPoint(anchorPt, IsHandleCreated ? Handle : IntPtr.Zero, out fontPx, out scale);
            uiScale = scale; EnsureFonts(scale);
            Size sz = ComputeSize();
            Point loc = DisplayDpiHelper.ComputeAnchoredPosition(anchorPt, sz, uiScale);
            Rectangle targetBounds = new Rectangle(loc, sz);
            suppressDeactivate = true;
            try
            {
                Bounds = targetBounds;
                RebuildLayout();
                ApplyFrame();
                if (!Visible) Show();
                if (Bounds != targetBounds)
                {
                    Bounds = targetBounds;
                    RebuildLayout();
                }
                Activate();
                NativeDwm.SetForegroundWindow(Handle);
                NativeCursor.Apply(false);
                Invalidate();
            }
            finally { suppressDeactivate = false; }
        }

        public void HidePopup()
        {
            if (!Visible) return;
            diagCopied = false; hoveredId = null; pressedId = null; Hide();
            if (actions.OnPopupClosed != null) actions.OnPopupClosed();
        }

        public void UpdateState(UiSnapshot state)
        {
            bool hadAdmin = snap != null && snap.IntelNeedsAdmin;
            ThemeMode prevTheme = snap != null ? snap.Theme : ThemeMode.Dark;
            snap = state;
            if (Visible)
            {
                if (hadAdmin != state.IntelNeedsAdmin) SwitchView(inPrefs);
                else RebuildLayout();
                if (prevTheme != state.Theme) ApplyFrame();
                Invalidate();
            }
        }

        private void SwitchView(bool prefs)
        {
            inPrefs = prefs; diagCopied = false; hoveredId = null; pressedId = null; focusedIdx = -1;
            Size sz = ComputeSize();
            Point loc = DisplayDpiHelper.ComputeAnchoredPosition(lastAnchorPt, sz, uiScale);
            Rectangle targetBounds = new Rectangle(loc, sz);
            suppressDeactivate = true;
            try
            {
                Bounds = targetBounds;
                RebuildLayout();
                ApplyFrame();
                if (IsHandleCreated)
                {
                    Point pt = PointToClient(Cursor.Position);
                    if (ClientRectangle.Contains(pt))
                    {
                        HitBox h = HitTest(pt);
                        hoveredId = h != null ? h.Id : null;
                    }
                }
                NativeCursor.Apply(hoveredId != null);
                Invalidate();
            }
            finally { suppressDeactivate = false; }
        }

        private void ApplyFrame()
        {
            bool dark = snap == null || snap.Theme != ThemeMode.Light;
            Color border = dark ? Color.FromArgb(62, 65, 76) : Color.FromArgb(196, 202, 214);
            BackColor = dark ? Color.FromArgb(24, 25, 30) : Color.FromArgb(236, 238, 243);
            if (IsHandleCreated) NativeDwm.ApplySheetFrame(Handle, dark, border);
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ApplyFrame(); }
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); if (!suppressDeactivate && Visible) HidePopup(); }

        private void EnsureFonts(float scale)
        {
            if (Math.Abs(scale - cachedFontScale) < 0.02f && fontTitle != null) return;
            DisposeFonts();
            cachedFontScale = scale;
            fontTitle = GdiHelpers.CreateCrispFont(new string[] { "Calibri", "Segoe UI Semibold" }, 14.5f * scale, FontStyle.Bold);
            fontBody  = GdiHelpers.CreateCrispFont(new string[] { "Segoe UI Semibold", "Segoe UI" }, 11.8f * scale, FontStyle.Regular);
            fontSub   = GdiHelpers.CreateCrispFont(new string[] { "Segoe UI Semibold", "Segoe UI" }, 10.4f * scale, FontStyle.Regular);
            fontMono  = GdiHelpers.CreateCrispFont(new string[] { "Cascadia Mono SemiBold", "Consolas" }, 9.8f * scale, FontStyle.Regular);
        }

        private void DisposeFonts()
        {
            if (fontTitle != null) { fontTitle.Dispose(); fontTitle = null; }
            if (fontBody != null)  { fontBody.Dispose();  fontBody = null; }
            if (fontSub != null)   { fontSub.Dispose();   fontSub = null; }
            if (fontMono != null)  { fontMono.Dispose();  fontMono = null; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) DisposeFonts();
            base.Dispose(disposing);
        }

        private Size ComputeSize()
        {
            int w = P(250);
            int h = inPrefs ? P(320) : P(314 + (snap != null && snap.IntelNeedsAdmin ? 30 : 0));
            return new Size(w, h);
        }

        private void AddHit(string id, Rectangle r, Action a) { hits.Add(new HitBox { Id = id, Bounds = r, OnClick = a }); }

        private void RebuildLayout()
        {
            hits.Clear();
            versionBadgeRect = Rectangle.Empty;
            if (snap == null) return;
            int w = ClientSize.Width, pad = P(8), innerW = w - pad * 2;

            if (!inPrefs)
            {
                int y = P(8);
                if (snap.IntelNeedsAdmin)
                {
                    AddHit("admin", new Rectangle(pad, y, innerW, P(24)), delegate { actions.RestartAsAdmin(); });
                    y += P(30);
                }

                // Group 1: Header + 4-Stop Pill Mode Bar + Toggle Row (h = 114)
                card1Rect = new Rectangle(pad, y, innerW, P(114));
                int inPad = P(8);
                int segTrackW = innerW - inPad * 2;
                int segH = P(28);
                int segY = y + P(46);
                int sw = (segTrackW - P(4)) / 4;
                int sx = pad + inPad + P(2);
                AddHit("mode:off",  new Rectangle(sx, segY + P(2), sw, segH - P(4)), delegate { actions.SetMode(DimmingState.Off); });
                AddHit("mode:low",  new Rectangle(sx + sw, segY + P(2), sw, segH - P(4)), delegate { actions.SetMode(DimmingState.Low); });
                AddHit("mode:med",  new Rectangle(sx + sw * 2, segY + P(2), sw, segH - P(4)), delegate { actions.SetMode(DimmingState.Medium); });
                AddHit("mode:high", new Rectangle(sx + sw * 3, segY + P(2), segTrackW - P(4) - sw * 3, segH - P(4)), delegate { actions.SetMode(DimmingState.High); });

                AddHit("toggle", new Rectangle(pad + P(4), y + P(80), innerW - P(8), P(28)), delegate { actions.Toggle(); });
                y += card1Rect.Height + P(8);

                // Group 2: Enforce Card (h = 64)
                card2Rect = new Rectangle(pad, y, innerW, P(64));
                AddHit("enforce:toggle", new Rectangle(pad + P(4), y + P(3), innerW - P(8), P(28)), delegate { actions.ToggleEnforce(); });
                int cGap = P(6), cW = (innerW - inPad * 2 - cGap) / 2;
                AddHit("enforce:sdr", new Rectangle(pad + inPad, y + P(34), cW, P(23)), delegate { actions.SetEnforceTarget(false, GdiHelpers.CycleDimmingLevel(snap.DesiredModeSdr)); });
                AddHit("enforce:hdr", new Rectangle(pad + inPad + cW + cGap, y + P(34), innerW - inPad * 2 - cGap - cW, P(23)), delegate { actions.SetEnforceTarget(true, GdiHelpers.CycleDimmingLevel(snap.DesiredModeHdr)); });
                y += card2Rect.Height + P(8);

                // Group 3: Preferences + Utilities + Non-clickable Version badge
                card3Rect = new Rectangle(pad, y, innerW, ClientSize.Height - y - P(8));
                AddHit("prefs", new Rectangle(pad + P(4), y + P(4), innerW - P(8), P(28)), delegate { SwitchView(true); });

                int uRow1Y = y + P(38);
                int uH = P(26);
                int uW = (innerW - inPad * 2 - cGap) / 2;
                AddHit("refresh", new Rectangle(pad + inPad, uRow1Y, uW, uH), delegate { diagCopied = false; actions.RefreshStatus(); });
                AddHit("diag",    new Rectangle(pad + inPad + uW + cGap, uRow1Y, innerW - inPad * 2 - cGap - uW, uH), delegate { actions.CopyDiagnostics(); diagCopied = true; Invalidate(); });

                int uRow2Y = uRow1Y + uH + P(6);
                versionBadgeRect = new Rectangle(pad + inPad, uRow2Y, uW, uH);
                AddHit("exit", new Rectangle(pad + inPad + uW + cGap, uRow2Y, innerW - inPad * 2 - cGap - uW, uH), delegate { actions.ExitApp(); });
            }
            else
            {
                // Sequoia Recessed Sheet Title Bar (y = 0..38)
                AddHit("back", new Rectangle(pad, P(7), P(58), P(24)), delegate { SwitchView(false); });
                int y = P(46);

                // Pref Card 1: Toggle Target + Left-Click (h = 66)
                pCard1Rect = new Rectangle(pad, y, innerW, P(66));
                int ctrlW = P(118), ctrlX = pad + innerW - P(8) - ctrlW;
                int w3 = ctrlW / 3;
                AddHit("target:low",  new Rectangle(ctrlX, y + P(6), w3, P(21)), delegate { actions.SetToggleTarget(DimmingState.Low); });
                AddHit("target:med",  new Rectangle(ctrlX + w3, y + P(6), w3, P(21)), delegate { actions.SetToggleTarget(DimmingState.Medium); });
                AddHit("target:high", new Rectangle(ctrlX + w3 * 2, y + P(6), ctrlW - w3 * 2, P(21)), delegate { actions.SetToggleTarget(DimmingState.High); });
                int w2 = ctrlW / 2;
                AddHit("lc:toggle", new Rectangle(ctrlX, y + P(39), w2, P(21)), delegate { actions.SetLeftClick(LeftClickAction.Toggle); });
                AddHit("lc:menu",   new Rectangle(ctrlX + w2, y + P(39), ctrlW - w2, P(21)), delegate { actions.SetLeftClick(LeftClickAction.Menu); });
                y += pCard1Rect.Height + P(8);

                // Pref Card 2: Global Hotkey (h = 52)
                pCard2Rect = new Rectangle(pad, y, innerW, P(52));
                int cw = P(54), bw = P(22), rEdge = pad + innerW - P(8);
                AddHit("hk:custom", new Rectangle(rEdge - cw, y + P(15), cw, P(22)), delegate { actions.OpenCustomHotkey(); });
                AddHit("hk:next",   new Rectangle(rEdge - cw - P(4) - bw, y + P(15), bw, P(22)), delegate { CycleHotkey(1); });
                AddHit("hk:prev",   new Rectangle(rEdge - cw - P(8) - bw * 2, y + P(15), bw, P(22)), delegate { CycleHotkey(-1); });
                y += pCard2Rect.Height + P(8);

                // Pref Card 3: Theme, Popups, Startup (h = 96)
                pCard3Rect = new Rectangle(pad, y, innerW, P(96));
                AddHit("set:theme",   new Rectangle(pad, y, innerW, P(32)), delegate { actions.ToggleTheme(); });
                AddHit("set:popups",  new Rectangle(pad, y + P(32), innerW, P(32)), delegate { actions.ToggleNotifications(); });
                AddHit("set:startup", new Rectangle(pad, y + P(64), innerW, P(32)), delegate { actions.ToggleStartup(); });
                y += pCard3Rect.Height + P(8);

                // Bottom Footer inside Preferences
                int fH = ClientSize.Height - y - P(8);
                int exW = P(64);
                AddHit("p:updates", new Rectangle(pad, y, innerW - exW - P(6), fH), delegate { actions.CheckForUpdates(); });
                AddHit("p:exit",    new Rectangle(w - pad - exW, y, exW, fH), delegate { actions.ExitApp(); });
            }

            if (focusedIdx >= hits.Count) focusedIdx = -1;
        }

        private void CycleHotkey(int delta)
        {
            if (actions.HotkeyPresets == null || actions.HotkeyPresets.Length == 0 || snap == null) return;
            int idx = -1;
            for (int i = 0; i < actions.HotkeyPresets.Length; i++)
                if (string.Equals(actions.HotkeyPresets[i].Id, snap.HotkeyId, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
            int next = idx < 0 ? 0 : (idx + delta + actions.HotkeyPresets.Length) % actions.HotkeyPresets.Length;
            actions.SelectHotkey(actions.HotkeyPresets[next].Id);
        }

        private HitBox HitTest(Point pt) { for (int i = 0; i < hits.Count; i++) if (hits[i].Bounds.Contains(pt)) return hits[i]; return null; }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            HitBox h = HitTest(e.Location);
            string nh = h != null ? h.Id : null;
            if (nh != hoveredId)
            {
                hoveredId = nh;
                NativeCursor.Apply(nh != null);
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoveredId != null || pressedId != null)
            {
                hoveredId = null;
                pressedId = null;
                NativeCursor.Apply(false);
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { HitBox h = HitTest(e.Location); pressedId = h != null ? h.Id : null; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (e.Button != MouseButtons.Left) return; HitBox h = HitTest(e.Location); string was = pressedId; pressedId = null; Invalidate(); if (h != null && h.Id == was && h.OnClick != null) h.OnClick(); }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if (code == Keys.Escape || (code == Keys.Back && inPrefs)) { if (inPrefs) SwitchView(false); else HidePopup(); return true; }
            if (!inPrefs)
            {
                if (code == Keys.D0 || code == Keys.NumPad0) { actions.SetMode(DimmingState.Off); return true; }
                if (code == Keys.D1 || code == Keys.NumPad1) { actions.SetMode(DimmingState.Low); return true; }
                if (code == Keys.D2 || code == Keys.NumPad2) { actions.SetMode(DimmingState.Medium); return true; }
                if (code == Keys.D3 || code == Keys.NumPad3) { actions.SetMode(DimmingState.High); return true; }
                if (code == Keys.T) { actions.Toggle(); return true; }
                if (code == Keys.E) { actions.ToggleEnforce(); return true; }
                if (code == Keys.R || code == Keys.F5) { actions.RefreshStatus(); return true; }
                if (code == Keys.S) { SwitchView(true); return true; }
            }
            if (code == Keys.Tab || code == Keys.Down || code == Keys.Right) { MoveFocus((code == Keys.Tab && (keyData & Keys.Shift) == Keys.Shift) ? -1 : 1); return true; }
            if (code == Keys.Up || code == Keys.Left) { MoveFocus(-1); return true; }
            if (code == Keys.Enter || code == Keys.Space)
            {
                if (focusedIdx >= 0 && focusedIdx < hits.Count && hits[focusedIdx].OnClick != null) { hits[focusedIdx].OnClick(); return true; }
                if (code == Keys.Space && !inPrefs) { actions.Toggle(); return true; }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void MoveFocus(int delta) { if (hits.Count == 0) return; focusedIdx = focusedIdx < 0 ? (delta > 0 ? 0 : hits.Count - 1) : (focusedIdx + delta + hits.Count) % hits.Count; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            bool dark = snap == null || snap.Theme != ThemeMode.Light;
            Color bgOuter   = dark ? Color.FromArgb(24, 25, 30)   : Color.FromArgb(236, 238, 243);
            Color bgCard    = dark ? Color.FromArgb(36, 38, 46)   : Color.FromArgb(255, 255, 255);
            Color bgWell    = dark ? Color.FromArgb(20, 21, 26)   : Color.FromArgb(230, 233, 240);
            Color bgHover   = dark ? Color.FromArgb(50, 53, 64)   : Color.FromArgb(236, 240, 248);
            Color bgTitleBar= dark ? Color.FromArgb(31, 33, 40)   : Color.FromArgb(247, 248, 251);
            Color border    = dark ? Color.FromArgb(58, 61, 74)   : Color.FromArgb(208, 212, 224);
            Color divider   = dark ? Color.FromArgb(48, 51, 62)   : Color.FromArgb(224, 228, 238);
            Color ink       = dark ? Color.FromArgb(246, 247, 250) : Color.FromArgb(24, 26, 32);
            Color inkMut    = dark ? Color.FromArgb(152, 158, 172) : Color.FromArgb(100, 106, 118);
            Color accent    = dark ? Color.FromArgb(10, 132, 255)  : Color.FromArgb(0, 122, 255);
            Color green     = dark ? Color.FromArgb(48, 209, 88)   : Color.FromArgb(40, 168, 72);
            Color amber     = dark ? Color.FromArgb(255, 159, 10)  : Color.FromArgb(204, 114, 0);
            Color danger    = dark ? Color.FromArgb(255, 69, 58)   : Color.FromArgb(215, 0, 21);

            using (var b = new SolidBrush(bgOuter)) g.FillRectangle(b, ClientRectangle);
            if (snap == null) return;

            int w = ClientSize.Width;

            if (!inPrefs)
            {
                HitBox adm = FindHit("admin");
                if (adm != null) DrawChip(g, adm, "Restart as Administrator", true, dark, bgCard, bgHover, amber, amber, Color.White, ink);

                // Card 1: Header + 4-Stop Pill + Toggle
                DrawInsetCard(g, card1Rect, bgCard, border, dark);
                string cm = snap.ColorModeLabel;
                int cmW = GdiHelpers.MeasureTextWidth(g, cm, fontMono) + P(12);
                Rectangle cmR = new Rectangle(card1Rect.Right - P(8) - cmW, card1Rect.Top + P(10), cmW, P(19));
                Color cmCol = snap.IsHdrActive ? amber : accent;
                using (var p = GdiHelpers.CreateRoundedRect(cmR, S(9.5f)))
                using (var b = new SolidBrush(Color.FromArgb(dark ? 44 : 24, cmCol))) g.FillPath(b, p);
                TextRenderer.DrawText(g, cm, fontMono, cmR, cmCol, GdiHelpers.FlagsCenter);

                int hdrW = cmR.Left - (card1Rect.Left + P(10)) - P(4);
                TextRenderer.DrawText(g, "Xiaomi G Pro 27i", fontTitle, new Rectangle(card1Rect.Left + P(10), card1Rect.Top + P(6), hdrW, P(18)), ink, GdiHelpers.FlagsLeft);
                string sub = !string.IsNullOrEmpty(snap.LastErrorShort) ? ("Err: " + snap.LastErrorShort)
                    : ((snap.UnverifiedOverride ? "Unverified \u00B7 " : "") +
                       (snap.IsBusy ? "Syncing..." : snap.CurrentState.ToString()) +
                       (string.IsNullOrEmpty(snap.Connector) ? "" : (" \u00B7 " + ShortConn(snap.Connector))) +
                       (string.IsNullOrEmpty(snap.Vendor) ? "" : (" \u00B7 " + snap.Vendor)));
                TextRenderer.DrawText(g, sub, fontSub, new Rectangle(card1Rect.Left + P(10), card1Rect.Top + P(24), hdrW, P(14)), !string.IsNullOrEmpty(snap.LastErrorShort) ? danger : inkMut, GdiHelpers.FlagsLeft);

                Rectangle segTrack = new Rectangle(card1Rect.Left + P(8), card1Rect.Top + P(46), card1Rect.Width - P(16), P(28));
                using (var tp = GdiHelpers.CreateRoundedRect(segTrack, S(6f)))
                using (var tb = new SolidBrush(bgWell)) g.FillPath(tb, tp);
                DrawPillSeg(g, FindHit("mode:off"),  "Off",  snap.CurrentState == DimmingState.Off,    bgCard, bgHover, accent, ink, inkMut);
                DrawPillSeg(g, FindHit("mode:low"),  "Low",  snap.CurrentState == DimmingState.Low,    bgCard, bgHover, accent, ink, inkMut);
                DrawPillSeg(g, FindHit("mode:med"),  "Med",  snap.CurrentState == DimmingState.Medium, bgCard, bgHover, accent, ink, inkMut);
                DrawPillSeg(g, FindHit("mode:high"), "High", snap.CurrentState == DimmingState.High,   bgCard, bgHover, accent, ink, inkMut);

                HitBox tog = FindHit("toggle");
                if (tog != null)
                {
                    if (hoveredId == "toggle")
                    {
                        using (var hp = GdiHelpers.CreateRoundedRect(tog.Bounds, S(5f)))
                        using (var hb = new SolidBrush(bgHover)) g.FillPath(hb, hp);
                    }
                    string hk = snap.HotkeyDisabled ? "Off" : (snap.HotkeyConflict ? "In Use" : snap.HotkeyShortLabel.Replace(" + ", "+"));
                    int hkW = GdiHelpers.MeasureTextWidth(g, hk, fontMono) + P(10);
                    Rectangle hkR = new Rectangle(tog.Bounds.Right - P(4) - hkW, tog.Bounds.Top + (tog.Bounds.Height - P(18)) / 2, hkW, P(18));
                    using (var p = GdiHelpers.CreateRoundedRect(hkR, S(4.5f)))
                    using (var b = new SolidBrush(bgWell)) g.FillPath(b, p);
                    TextRenderer.DrawText(g, hk, fontMono, hkR, snap.HotkeyConflict ? danger : inkMut, GdiHelpers.FlagsCenter);
                    TextRenderer.DrawText(g, "Toggle (Off \u2194 " + GdiHelpers.ShortModeLabel(snap.ToggleTarget) + ")", fontBody,
                        new Rectangle(tog.Bounds.Left + P(6), tog.Bounds.Top, hkR.Left - tog.Bounds.Left - P(10), tog.Bounds.Height), ink, GdiHelpers.FlagsLeft);
                }

                // Card 2: Enforce
                DrawInsetCard(g, card2Rect, bgCard, border, dark);
                HitBox enfT = FindHit("enforce:toggle");
                if (enfT != null)
                {
                    if (hoveredId == "enforce:toggle")
                    {
                        using (var hp = GdiHelpers.CreateRoundedRect(enfT.Bounds, S(5f)))
                        using (var hb = new SolidBrush(bgHover)) g.FillPath(hb, hp);
                    }
                    TextRenderer.DrawText(g, "Enforce Mode", fontBody, new Rectangle(enfT.Bounds.Left + P(6), enfT.Bounds.Top, P(140), enfT.Bounds.Height), ink, GdiHelpers.FlagsLeft);
                    DrawIosSwitch(g, enfT.Bounds.Right - P(4) - P(32), enfT.Bounds.Top + (enfT.Bounds.Height - P(17)) / 2, P(32), P(17), snap.EnforceMode, bgWell, border, green);
                }
                DrawChip(g, FindHit("enforce:sdr"), "SDR: " + GdiHelpers.ShortModeLabel(snap.DesiredModeSdr), !snap.IsHdrActive && snap.EnforceMode, dark, bgWell, bgHover, divider, accent, accent, ink);
                DrawChip(g, FindHit("enforce:hdr"), "HDR: " + GdiHelpers.ShortModeLabel(snap.DesiredModeHdr), snap.IsHdrActive && snap.EnforceMode, dark, bgWell, bgHover, divider, amber, amber, ink);

                // Card 3: Preferences & Utilities
                DrawInsetCard(g, card3Rect, bgCard, border, dark);
                HitBox pref = FindHit("prefs");
                if (pref != null)
                {
                    if (hoveredId == "prefs")
                    {
                        using (var hp = GdiHelpers.CreateRoundedRect(pref.Bounds, S(5f)))
                        using (var hb = new SolidBrush(bgHover)) g.FillPath(hb, hp);
                    }
                    TextRenderer.DrawText(g, "Preferences & Hotkey", fontBody, new Rectangle(pref.Bounds.Left + P(6), pref.Bounds.Top, pref.Bounds.Width - P(26), pref.Bounds.Height), ink, GdiHelpers.FlagsLeft);
                    DrawChevronRight(g, pref.Bounds.Right - P(10), pref.Bounds.Top + pref.Bounds.Height / 2f, hoveredId == "prefs" ? accent : inkMut);
                    using (var dp = new Pen(divider, 1f)) g.DrawLine(dp, card3Rect.Left + P(8), pref.Bounds.Bottom + P(3), card3Rect.Right - P(8), pref.Bounds.Bottom + P(3));
                }
                DrawChip(g, FindHit("refresh"), "Refresh", false, dark, bgWell, bgHover, divider, accent, accent, ink);
                DrawChip(g, FindHit("diag"), diagCopied ? "Copied \u2713" : "Copy Diag", diagCopied, dark, bgWell, bgHover, divider, green, green, ink);
                if (!versionBadgeRect.IsEmpty)
                {
                    var vrf = new RectangleF(versionBadgeRect.X + 0.5f, versionBadgeRect.Y + 0.5f, versionBadgeRect.Width - 1f, versionBadgeRect.Height - 1f);
                    using (var vp = GdiHelpers.CreateRoundedRect(vrf, S(5f)))
                    using (var vb = new SolidBrush(Color.FromArgb(dark ? 115 : 130, bgWell)))
                        g.FillPath(vb, vp);
                    TextRenderer.DrawText(g, "Version " + snap.AppVersionText, fontSub, versionBadgeRect, inkMut, GdiHelpers.FlagsCenter);
                }
                DrawChip(g, FindHit("exit"), "Exit", false, dark, bgWell, bgHover, divider, danger, danger, danger);
            }
            else
            {
                // =============================================================
                // SEQUOIA RECESSED SHEET HEADER BAR (< Back + Centered Title)
                // =============================================================
                int hdrH = P(38);
                using (var hb = new SolidBrush(bgTitleBar)) g.FillRectangle(hb, 0, 0, w, hdrH);
                using (var dp = new Pen(border, 1f)) g.DrawLine(dp, 0, hdrH - 1, w, hdrH - 1);

                HitBox bk = FindHit("back");
                if (bk != null)
                {
                    bool hov = hoveredId == "back";
                    using (var p = GdiHelpers.CreateRoundedRect(bk.Bounds, S(5f)))
                    using (var b = new SolidBrush(hov ? accent : bgWell)) g.FillPath(b, p);
                    TextRenderer.DrawText(g, "\u2039 Back", fontSub, bk.Bounds, hov ? Color.White : accent, GdiHelpers.FlagsCenter);
                }
                TextRenderer.DrawText(g, "Preferences", fontTitle, new Rectangle(0, 0, w, hdrH), ink, GdiHelpers.FlagsCenter);

                // Pref Card 1
                DrawInsetCard(g, pCard1Rect, bgCard, border, dark);
                using (var dp = new Pen(divider, 1f)) g.DrawLine(dp, pCard1Rect.Left + P(10), pCard1Rect.Top + P(33), pCard1Rect.Right - P(10), pCard1Rect.Top + P(33));
                TextRenderer.DrawText(g, "Toggle Target", fontBody, new Rectangle(pCard1Rect.Left + P(10), pCard1Rect.Top, P(96), P(33)), ink, GdiHelpers.FlagsLeft);
                TextRenderer.DrawText(g, "Left-Click",    fontBody, new Rectangle(pCard1Rect.Left + P(10), pCard1Rect.Top + P(33), P(96), P(33)), ink, GdiHelpers.FlagsLeft);
                DrawSeg(g, FindHit("target:low"),  "Low",    snap.ToggleTarget == DimmingState.Low, bgWell, bgHover, accent, inkMut);
                DrawSeg(g, FindHit("target:med"),  "Med",    snap.ToggleTarget == DimmingState.Medium, bgWell, bgHover, accent, inkMut);
                DrawSeg(g, FindHit("target:high"), "High",   snap.ToggleTarget != DimmingState.Low && snap.ToggleTarget != DimmingState.Medium, bgWell, bgHover, accent, inkMut);
                DrawSeg(g, FindHit("lc:toggle"),   "Toggle", snap.LeftClick != LeftClickAction.Menu, bgWell, bgHover, accent, inkMut);
                DrawSeg(g, FindHit("lc:menu"),     "Sheet",  snap.LeftClick == LeftClickAction.Menu, bgWell, bgHover, accent, inkMut);

                // Pref Card 2: Hotkey
                DrawInsetCard(g, pCard2Rect, bgCard, border, dark);
                HitBox hkPrevHit = FindHit("hk:prev");
                int hkLeftMaxW = hkPrevHit != null
                    ? Math.Max(P(60), hkPrevHit.Bounds.Left - P(6) - (pCard2Rect.Left + P(10)))
                    : P(104);
                TextRenderer.DrawText(g, "Global Hotkey", fontBody, new Rectangle(pCard2Rect.Left + P(10), pCard2Rect.Top + P(6), hkLeftMaxW, P(18)), ink, GdiHelpers.FlagsLeft);
                string hkVal = snap.HotkeyDisabled ? "Disabled" : snap.HotkeyShortLabel.Replace(" + ", "+");
                TextRenderer.DrawText(g, hkVal, fontMono, new Rectangle(pCard2Rect.Left + P(10), pCard2Rect.Top + P(26), hkLeftMaxW, P(16)), snap.HotkeyConflict ? danger : accent, GdiHelpers.FlagsLeft);
                DrawSeg(g, hkPrevHit,            "\u2039", false, bgWell, bgHover, accent, ink);
                DrawSeg(g, FindHit("hk:next"),   "\u203A", false, bgWell, bgHover, accent, ink);
                DrawSeg(g, FindHit("hk:custom"), "Custom", false, bgWell, bgHover, accent, ink);

                // Pref Card 3: Toggles
                DrawInsetCard(g, pCard3Rect, bgCard, border, dark);
                using (var dp = new Pen(divider, 1f))
                {
                    g.DrawLine(dp, pCard3Rect.Left + P(10), pCard3Rect.Top + P(32), pCard3Rect.Right - P(10), pCard3Rect.Top + P(32));
                    g.DrawLine(dp, pCard3Rect.Left + P(10), pCard3Rect.Top + P(64), pCard3Rect.Right - P(10), pCard3Rect.Top + P(64));
                }
                DrawSwitchRow(g, FindHit("set:theme"),   "Light Appearance",   snap.Theme == ThemeMode.Light, bgWell, bgHover, border, green, ink);
                DrawSwitchRow(g, FindHit("set:popups"),  "Show Notifications", snap.ShowNotifications,        bgWell, bgHover, border, green, ink);
                DrawSwitchRow(g, FindHit("set:startup"), "Start with Windows", snap.StartupEnabled,           bgWell, bgHover, border, green, ink);

                // Bottom Footer inside Preferences
                DrawChip(g, FindHit("p:updates"), "Check for Updates", false, dark, bgCard, bgHover, border, accent, accent, ink);
                DrawChip(g, FindHit("p:exit"), "Exit", false, dark, bgCard, bgHover, border, danger, danger, danger);
            }

            if (focusedIdx >= 0 && focusedIdx < hits.Count)
            {
                Rectangle fr = hits[focusedIdx].Bounds;
                var frf = new RectangleF(fr.X + 0.5f, fr.Y + 0.5f, fr.Width - 1f, fr.Height - 1f);
                using (var fp = GdiHelpers.CreateRoundedRect(frf, S(5f)))
                using (var pen = new Pen(accent, Math.Max(1.5f, S(1.5f)))) g.DrawPath(pen, fp);
            }
            if (!NativeDwm.IsWindows11OrGreater())
            {
                using (var bp = new Pen(border, 1f)) g.DrawRectangle(bp, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            }
        }

        private void DrawInsetCard(Graphics g, Rectangle r, Color fill, Color border, bool dark)
        {
            // 6 px inner card radius nests concentrically inside Windows 11 DWM's 8 px rounded outer frame.
            var rf = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
            using (var p = GdiHelpers.CreateRoundedRect(rf, S(6f)))
            using (var b = new SolidBrush(fill))
            using (var pen = new Pen(border, 1f))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
            if (dark)
            {
                using (var spec = new Pen(Color.FromArgb(22, 255, 255, 255), 1f))
                    g.DrawLine(spec, r.Left + P(6), r.Top + 1, r.Right - P(6), r.Top + 1);
            }
        }

        private void DrawPillSeg(Graphics g, HitBox h, string label, bool sel, Color thumbFill, Color hover, Color accent, Color ink, Color inkMut)
        {
            if (h == null) return;
            if (sel)
            {
                using (var p = GdiHelpers.CreateRoundedRect(h.Bounds, S(5f)))
                using (var b = new SolidBrush(accent)) g.FillPath(b, p);
                TextRenderer.DrawText(g, label, fontBody, h.Bounds, Color.White, GdiHelpers.FlagsCenter);
            }
            else
            {
                if (hoveredId == h.Id)
                {
                    using (var p = GdiHelpers.CreateRoundedRect(h.Bounds, S(5f)))
                    using (var b = new SolidBrush(hover)) g.FillPath(b, p);
                }
                TextRenderer.DrawText(g, label, fontBody, h.Bounds, hoveredId == h.Id ? ink : inkMut, GdiHelpers.FlagsCenter);
            }
        }

        private void DrawSeg(Graphics g, HitBox h, string txt, bool sel, Color wellBg, Color hover, Color accent, Color fg)
        {
            if (h == null) return;
            Color fill = sel ? accent : (hoveredId == h.Id ? hover : wellBg);
            using (var p = GdiHelpers.CreateRoundedRect(h.Bounds, S(4.5f)))
            using (var b = new SolidBrush(fill)) g.FillPath(b, p);
            TextRenderer.DrawText(g, txt, fontSub, h.Bounds, sel ? Color.White : fg, GdiHelpers.FlagsCenter);
        }

        private void DrawChip(Graphics g, HitBox h, string txt, bool act, bool dark, Color bg, Color hover, Color border, Color accentCol, Color actFg, Color normFg)
        {
            if (h == null) return;
            bool hov = hoveredId == h.Id;
            Color fill = act ? Color.FromArgb(dark ? 44 : 24, accentCol) : (hov ? hover : bg);
            var rf = new RectangleF(h.Bounds.X + 0.5f, h.Bounds.Y + 0.5f, h.Bounds.Width - 1f, h.Bounds.Height - 1f);
            using (var p = GdiHelpers.CreateRoundedRect(rf, S(5f)))
            using (var b = new SolidBrush(fill))
            using (var pen = new Pen(act ? accentCol : border, 1f)) { g.FillPath(b, p); g.DrawPath(pen, p); }
            TextRenderer.DrawText(g, txt, fontSub, h.Bounds, act ? actFg : normFg, GdiHelpers.FlagsCenter);
        }

        private void DrawSwitchRow(Graphics g, HitBox h, string label, bool isOn, Color wellBg, Color hover, Color border, Color onCol, Color ink)
        {
            if (h == null) return;
            if (hoveredId == h.Id)
            {
                Rectangle hr = new Rectangle(h.Bounds.X + P(4), h.Bounds.Y + P(3), h.Bounds.Width - P(8), h.Bounds.Height - P(6));
                using (var hp = GdiHelpers.CreateRoundedRect(hr, S(5f)))
                using (var hb = new SolidBrush(hover)) g.FillPath(hb, hp);
            }
            TextRenderer.DrawText(g, label, fontBody, new Rectangle(h.Bounds.Left + P(10), h.Bounds.Top, h.Bounds.Width - P(54), h.Bounds.Height), ink, GdiHelpers.FlagsLeft);
            DrawIosSwitch(g, h.Bounds.Right - P(10) - P(32), h.Bounds.Top + (h.Bounds.Height - P(17)) / 2, P(32), P(17), isOn, wellBg, border, onCol);
        }

        private void DrawIosSwitch(Graphics g, int x, int y, int w, int h, bool isOn, Color offBg, Color border, Color onCol)
        {
            Rectangle tr = new Rectangle(x, y, w, h);
            var rf = new RectangleF(tr.X + 0.5f, tr.Y + 0.5f, tr.Width - 1f, tr.Height - 1f);
            using (var p = GdiHelpers.CreateRoundedRect(rf, rf.Height / 2f))
            {
                using (var b = new SolidBrush(isOn ? onCol : offBg)) g.FillPath(b, p);
                if (!isOn) using (var pen = new Pen(border, 1f)) g.DrawPath(pen, p);
            }
            int d = h - P(4);
            int kx = isOn ? (tr.Right - d - P(2)) : (tr.Left + P(2));
            using (var kb = new SolidBrush(Color.White)) g.FillEllipse(kb, kx, tr.Top + P(2), d, d);
        }

        private void DrawChevronRight(Graphics g, float cx, float cy, Color col)
        {
            using (var p = new Pen(col, Math.Max(1.4f, S(1.4f))))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[] { new PointF(cx - S(2.0f), cy - S(3.8f)), new PointF(cx + S(2.0f), cy), new PointF(cx - S(2.0f), cy + S(3.8f)) });
            }
        }

        private static string ShortConn(string c) { return string.Equals(c, "DisplayPort", StringComparison.OrdinalIgnoreCase) ? "DP" : c; }
        private HitBox FindHit(string id) { for (int i = 0; i < hits.Count; i++) if (hits[i].Id == id) return hits[i]; return null; }
    }

    internal sealed class CustomHotkeyDialog : Form
    {
        private const int TEST_HOTKEY_ID = 0x7777;
        private const int WM_DPICHANGED = 0x02E0;
        private readonly Label previewBox, statusLabel;
        private readonly Button saveBtn, clearBtn, cancelBtn;
        private readonly ThemePalette palette;
        private readonly Font dlgFont, previewFont, statusFont, saveFont;

        public uint SelectedModifiers { get; private set; }
        public Keys SelectedKey { get; private set; }
        public string SelectedLabel { get; private set; }
        public bool Cleared { get; private set; }

        public CustomHotkeyDialog(ThemePalette palette, uint currentMods, Keys currentKey, string currentLabel)
        {
            this.palette = palette;
            SelectedModifiers = currentMods; SelectedKey = currentKey;
            SelectedLabel = string.IsNullOrEmpty(currentLabel) ? "Listening..." : currentLabel;
            Point curPt = Cursor.Position;
            float fontPx, sc; DisplayDpiHelper.GetMenuMetricsForPoint(curPt, IntPtr.Zero, out fontPx, out sc);
            Func<int, int> px = delegate(int v) { return (int)Math.Round(v * sc); };
            AutoScaleMode = AutoScaleMode.None; Text = "Custom Global Hotkey"; FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.Manual; TopMost = true;
            ClientSize = new Size(px(344), px(188)); KeyPreview = true; BackColor = palette.MenuBg; ForeColor = palette.TextPrimary;
            Screen activeScr = Screen.FromPoint(curPt);
            Rectangle wa = activeScr != null ? activeScr.WorkingArea : Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
            dlgFont     = GdiHelpers.CreateCrispFont(new string[] { "Segoe UI Semibold", "Segoe UI" }, 12.0f * sc, FontStyle.Regular);
            previewFont = GdiHelpers.CreateCrispFont(new string[] { "Cascadia Mono SemiBold", "Consolas" }, 15.0f * sc, FontStyle.Regular);
            statusFont  = GdiHelpers.CreateCrispFont(new string[] { "Segoe UI Semibold", "Segoe UI" }, 11.0f * sc, FontStyle.Regular);
            saveFont    = GdiHelpers.CreateCrispFont(new string[] { "Calibri", "Segoe UI Semibold" }, 12.5f * sc, FontStyle.Bold);
            Font = dlgFont;
            var titleLbl = new Label { Text = "Press any key combination on your keyboard:", Left = px(16), Top = px(14), Width = px(312), Height = px(20), ForeColor = palette.TextSecondary };
            previewBox = new Label { Text = SelectedLabel, Left = px(16), Top = px(40), Width = px(312), Height = px(44), TextAlign = ContentAlignment.MiddleCenter, Font = previewFont, BackColor = palette.MenuHoverBg, ForeColor = palette.Accent, BorderStyle = BorderStyle.FixedSingle };
            statusLabel = new Label { Text = "Tip: Use Ctrl/Alt/Shift + key, or a function key (F1-F24).", Left = px(16), Top = px(92), Width = px(312), Height = px(36), ForeColor = palette.TextSecondary, Font = statusFont };
            saveBtn = new Button { Text = "Save", Left = px(16), Top = px(140), Width = px(98), Height = px(32), FlatStyle = FlatStyle.Flat, BackColor = palette.Accent, ForeColor = Color.White, Font = saveFont, Enabled = (currentKey != Keys.None) };
            saveBtn.FlatAppearance.BorderSize = 0; saveBtn.Click += delegate { Cleared = false; DialogResult = DialogResult.OK; Close(); };
            clearBtn = new Button { Text = "Disable", Left = px(123), Top = px(140), Width = px(98), Height = px(32), FlatStyle = FlatStyle.Flat, BackColor = palette.MenuHoverBg, ForeColor = palette.TextPrimary };
            clearBtn.FlatAppearance.BorderColor = palette.MenuBorder; clearBtn.Click += delegate { SelectedModifiers = 0; SelectedKey = Keys.None; SelectedLabel = "Disabled"; Cleared = true; DialogResult = DialogResult.OK; Close(); };
            cancelBtn = new Button { Text = "Cancel", Left = px(230), Top = px(140), Width = px(98), Height = px(32), FlatStyle = FlatStyle.Flat, BackColor = palette.MenuHoverBg, ForeColor = palette.TextPrimary };
            cancelBtn.FlatAppearance.BorderColor = palette.MenuBorder; cancelBtn.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Controls.AddRange(new Control[] { titleLbl, previewBox, statusLabel, saveBtn, clearBtn, cancelBtn });
            HandleCreated += delegate { NativeDwm.ApplySheetFrame(Handle, palette.IsDark, Color.Empty); };
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DPICHANGED)
            {
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { if (dlgFont != null) dlgFont.Dispose(); if (previewFont != null) previewFont.Dispose(); if (statusFont != null) statusFont.Dispose(); if (saveFont != null) saveFont.Dispose(); }
            base.Dispose(disposing);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys keyCode = keyData & Keys.KeyCode;
            if (keyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); return true; }
            if (IsModifierOnlyKey(keyCode)) { previewBox.Text = FormatHotkeyCombo(ExtractModifiers(keyData), Keys.None) + " ..."; return true; }
            uint mods = ExtractModifiers(keyData);
            if (!IsAllowedHotkey(mods, keyCode)) { previewBox.Text = FormatKeyName(keyCode); statusLabel.ForeColor = Color.FromArgb(235, 105, 95); statusLabel.Text = "Blocked: plain typing key needs Ctrl, Alt, or Shift (or use F1-F24)."; saveBtn.Enabled = false; return true; }
            string formatted = FormatHotkeyCombo(mods, keyCode); previewBox.Text = formatted;
            bool available = MessageWindow.RegisterHotKey(Handle, TEST_HOTKEY_ID, mods | MessageWindow.MOD_NOREPEAT, (uint)keyCode);
            if (available) MessageWindow.UnregisterHotKey(Handle, TEST_HOTKEY_ID);
            SelectedModifiers = mods; SelectedKey = keyCode; SelectedLabel = formatted; saveBtn.Enabled = true;
            bool altGrRisk = (mods == (MessageWindow.MOD_CONTROL | MessageWindow.MOD_ALT)) && ((keyCode >= Keys.A && keyCode <= Keys.Z) || (keyCode >= Keys.D0 && keyCode <= Keys.D9));
            if (!available) { statusLabel.ForeColor = Color.FromArgb(245, 180, 70); statusLabel.Text = "Warning: Windows reports this combo is already in use by another app."; }
            else if (altGrRisk) { statusLabel.ForeColor = Color.FromArgb(245, 180, 70); statusLabel.Text = "Available! (Note: Ctrl+Alt+Letter can clash with AltGr on EU layouts.)"; }
            else { statusLabel.ForeColor = palette.IsDark ? Color.FromArgb(110, 215, 140) : Color.FromArgb(30, 140, 65); statusLabel.Text = "Available and ready to save."; }
            return true;
        }

        public static bool IsModifierOnlyKey(Keys keyCode) { return keyCode == Keys.ControlKey || keyCode == Keys.ShiftKey || keyCode == Keys.Menu || keyCode == Keys.LControlKey || keyCode == Keys.RControlKey || keyCode == Keys.LShiftKey || keyCode == Keys.RShiftKey || keyCode == Keys.LMenu || keyCode == Keys.RMenu || keyCode == Keys.LWin || keyCode == Keys.RWin; }
        public static bool IsAllowedHotkey(uint mods, Keys keyCode) { if (keyCode == Keys.None || IsModifierOnlyKey(keyCode) || (mods & ~0x0007u) != 0) return false; if (mods != 0) return true; return (keyCode >= Keys.F1 && keyCode <= Keys.F24) || keyCode == Keys.Pause || keyCode == Keys.Scroll || keyCode == Keys.PrintScreen || keyCode == Keys.Insert || keyCode == Keys.Home || keyCode == Keys.End || keyCode == Keys.PageUp || keyCode == Keys.PageDown; }
        private static uint ExtractModifiers(Keys keyData) { uint m = 0; if ((keyData & Keys.Control) == Keys.Control) m |= MessageWindow.MOD_CONTROL; if ((keyData & Keys.Alt) == Keys.Alt) m |= MessageWindow.MOD_ALT; if ((keyData & Keys.Shift) == Keys.Shift) m |= MessageWindow.MOD_SHIFT; return m; }
        public static string FormatHotkeyCombo(uint mods, Keys key) { var parts = new List<string>(); if ((mods & MessageWindow.MOD_CONTROL) != 0) parts.Add("Ctrl"); if ((mods & MessageWindow.MOD_ALT) != 0) parts.Add("Alt"); if ((mods & MessageWindow.MOD_SHIFT) != 0) parts.Add("Shift"); if (key != Keys.None) parts.Add(FormatKeyName(key)); return parts.Count == 0 ? "Disabled" : string.Join(" + ", parts.ToArray()); }
        private static string FormatKeyName(Keys k) { if (k >= Keys.D0 && k <= Keys.D9) return ((char)('0' + (k - Keys.D0))).ToString(); if (k >= Keys.NumPad0 && k <= Keys.NumPad9) return "Num" + (k - Keys.NumPad0); if (k == Keys.Oemtilde) return "`"; if (k == Keys.OemMinus) return "-"; if (k == Keys.Oemplus) return "="; if (k == Keys.OemOpenBrackets) return "["; if (k == Keys.OemCloseBrackets) return "]"; if (k == Keys.OemPipe) return "\\"; if (k == Keys.OemSemicolon) return ";"; if (k == Keys.OemQuotes) return "'"; if (k == Keys.Oemcomma) return ","; if (k == Keys.OemPeriod) return "."; if (k == Keys.OemQuestion) return "/"; return k.ToString(); }
    }
}
