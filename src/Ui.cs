using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Draw = System.Drawing;
using Forms = System.Windows.Forms;

namespace PowerMeter
{
    public sealed class AppInfo { public string Name, Path; }

    /* ───────────────────────── تنسيق الأرقام ───────────────────────── */
    static class Fmt
    {
        static readonly CultureInfo C = CultureInfo.InvariantCulture;
        // يثبّت الرقم والعملة باتجاه واحد داخل الجملة العربية
        public const string LRE = "‪", PDF = "‬";
        public static string W(double w) => w >= 9.95 ? Math.Round(w).ToString("0", C) : w.ToString("0.0", C);
        public static string Cost(double x) =>
            !(x > 0) ? "0.00" : x < 0.001 ? "<0.001" : x < 0.01 ? x.ToString("0.000", C) : x < 10000 ? x.ToString("#,0.00", C) : x.ToString("#,0", C);
        public static string Kwh(double wh)
        {
            double k = wh / 1000;
            return !(k > 0) ? "0" : k < 0.001 ? "<0.001" : k < 10 ? k.ToString("0.000", C) : k.ToString("#,0.0", C);
        }
        public static string Money(double x, string cur) => LRE + Cost(x) + " " + cur + PDF;
        public static readonly string[] Months = { "يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو", "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر" };
        public static string Pct(double p) => p < 1 ? "<1%" : Math.Round(p).ToString("0", C) + "%";

        public static double? Parse(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var t = new string(s.Trim().Select(ch => ch >= '٠' && ch <= '٩' ? (char)('0' + (ch - '٠')) : ch == '٫' || ch == '،' || ch == ',' ? '.' : ch).ToArray());
            return double.TryParse(t, NumberStyles.Float, C, out var v) ? v : (double?)null;
        }

        static readonly Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["firefox"] = "Firefox", ["chrome"] = "Chrome", ["msedge"] = "Edge", ["msedgewebview2"] = "Edge (مكوّنات)", ["opera"] = "Opera",
            ["brave"] = "Brave", ["claude"] = "Claude", ["chatgpt"] = "ChatGPT", ["code"] = "VS Code", ["onedrive"] = "OneDrive",
            ["explorer"] = "مستكشف الملفات", ["winword"] = "Word", ["excel"] = "Excel", ["powerpnt"] = "PowerPoint", ["outlook"] = "Outlook",
            ["onenote"] = "OneNote", ["teams"] = "Teams", ["ms-teams"] = "Teams", ["whatsapp"] = "WhatsApp", ["telegram"] = "Telegram",
            ["zoom"] = "Zoom", ["discord"] = "Discord", ["spotify"] = "Spotify", ["vlc"] = "VLC", ["idman"] = "Internet Download Manager",
            ["obs64"] = "OBS", ["photoshop"] = "Photoshop", ["afterfx"] = "After Effects", ["adobe premiere pro"] = "Premiere",
            ["resolve"] = "DaVinci Resolve", ["capcut"] = "CapCut", ["steam"] = "Steam", ["camtasia"] = "Camtasia",
            ["svchost"] = "خدمات ويندوز", ["system"] = "النظام", ["audiodg"] = "الصوت", ["dwm"] = "عرض الشاشة",
            ["searchhost"] = "بحث ويندوز", ["searchapp"] = "بحث ويندوز", ["msmpeng"] = "حماية ويندوز", ["mrt"] = "حماية ويندوز",
            ["python"] = "Python", ["pythonw"] = "Python", ["powershell"] = "PowerShell", ["node"] = "Node.js",
            ["powermeter"] = "عداد الكهرباء", ["antigravity"] = "Antigravity",
        };
        // الاسم: عربي لخدمات ويندوز، وإلا الاسم الحقيقي من ملف البرنامج
        public static readonly ConcurrentDictionary<string, AppInfo> Known = new ConcurrentDictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);
        public static string App(string exe) =>
            Names.TryGetValue(exe, out var n) ? n : Known.TryGetValue(exe, out var a) && !string.IsNullOrEmpty(a.Name) ? a.Name : exe;

        static readonly Dictionary<string, ImageSource> icons = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        public static ImageSource Icon(string exe)
        {
            if (icons.TryGetValue(exe, out var img)) return img;
            try
            {
                if (Known.TryGetValue(exe, out var a) && a.Path != null && System.IO.File.Exists(a.Path))
                    using (var ic = Draw.Icon.ExtractAssociatedIcon(a.Path))
                    {
                        var src = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        src.Freeze(); img = src;
                    }
            }
            catch { }
            if (img != null || Known.ContainsKey(exe)) icons[exe] = img;     // ما في مسار؟ ما منعيد المحاولة كل ثانيتين
            return img;
        }
    }

    /* ───────────────────────── الألوان: فاتح/داكن حسب ويندوز، وبتتبدّل لحالها ───────────────────────── */
    static class Theme
    {
        public static event Action Changed;
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        static int Reg(string name, int def)
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k?.GetValue(name) is int i ? i : def; }
            catch { return def; }
        }
        public static bool TaskbarLight => Reg("SystemUsesLightTheme", 0) == 1;
        public static bool Dark { get; private set; }

        public static void Init()
        {
            Apply();
            SystemEvents.UserPreferenceChanged += (s, e) =>
                Application.Current?.Dispatcher.BeginInvoke(new Action(Apply));
        }

        public static bool? Force;                 // للتصوير بس
        public static void Apply()
        {
            Dark = Force ?? Reg("AppsUseLightTheme", 1) == 0;
            var r = Application.Current.Resources;
            void S(string k, string hex)
            {
                var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); r[k] = b;
            }
            // الكهرماني = الكهربا الشغّالة (الخط الحي، الشحن، القابس). الفلوس بلون الحبر. الأحمر للتنبيه بس.
            if (!Dark)
            {
                S("Surface", "#FAFAFA"); S("Raised", "#F0F0F0"); S("Ink", "#1B1C1E"); S("Muted", "#6A6E75");
                S("Line", "#17000000"); S("LineStrong", "#3D000000"); S("Hover", "#0F000000"); S("Edge", "#2E000000");
                S("Accent", "#E39B0B"); S("AccentText", "#8A5A00"); S("AccentInk", "#1B1C1E"); S("AccentSoft", "#26E39B0B"); S("AccentMid", "#8CE39B0B");
                S("Warn", "#C0392B"); S("Bar", "#C8CCD1"); S("Track", "#EDEDED"); S("Selected", "#FFFFFF");
                S("CCpu", "#E39B0B"); S("CGpu", "#8B6FCB"); S("COth", "#A3ABB5"); S("CChg", "#3E9B5F");
            }
            else
            {
                S("Surface", "#202020"); S("Raised", "#2A2A2A"); S("Ink", "#F2F2F2"); S("Muted", "#A6A6A6");
                S("Line", "#1AFFFFFF"); S("LineStrong", "#4DFFFFFF"); S("Hover", "#12FFFFFF"); S("Edge", "#2EFFFFFF");
                S("Accent", "#FFB938"); S("AccentText", "#FFC965"); S("AccentInk", "#1B1B1B"); S("AccentSoft", "#2EFFB938"); S("AccentMid", "#80FFB938");
                S("Warn", "#FF7B6B"); S("Bar", "#565B61"); S("Track", "#2C2C2C"); S("Selected", "#3D3D3D");
                S("CCpu", "#FFB938"); S("CGpu", "#A891E8"); S("COth", "#8F99A5"); S("CChg", "#5CC47E");
            }
            Changed?.Invoke();
        }

        public static Brush B(string key) => (Brush)Application.Current.Resources[key];
    }

    /* ───────────────────────── الخط الحي: آخر 10 دقائق (الأقدم يمين، «الآن» شمال) ───────────────────────── */
    sealed class TraceChart : FrameworkElement
    {
        static readonly int[] Steps = { 20, 40, 60, 80, 100, 150, 200, 300, 400, 600, 800, 1000 };
        const double Window = 600, Gap = 40;
        List<Pt> pts = new List<Pt>(); double now, ymax; bool live;
        public bool Compact { get; set; }            // بدون عناوين: شريط حي جنب الرقم
        // نبضة خفيفة حول آخر نقطة: يعني القياس شغّال هلأ (بتوقف لو النافذة مسكّرة أو الحركة مطفية بويندوز)
        readonly DispatcherTimer pulse = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(40) };

        public TraceChart()
        {
            Theme.Changed += InvalidateVisual;
            pulse.Tick += (s, e) => InvalidateVisual();
            IsVisibleChanged += (s, e) => Pulse();
        }
        public void Set(List<Pt> points, double t)
        {
            pts = points; now = t;
            live = pts.Count > 0 && t - pts[pts.Count - 1].T < Gap && !pts[pts.Count - 1].Bat;
            Pulse(); InvalidateVisual();
        }
        void Pulse()
        {
            bool on = IsVisible && live && SystemParameters.ClientAreaAnimation;
            if (on && !pulse.IsEnabled) pulse.Start(); else if (!on && pulse.IsEnabled) pulse.Stop();
        }

        // الأرقام لاتينية زي باقي البرنامج. النص RTL: نقطة الرسم هي طرفه اليمين
        FormattedText Text(string s, Brush b, double size = 11.5) =>
            new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.RightToLeft,
                new Typeface((FontFamily)Application.Current.Resources["UiFont"], FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            if (W <= 0 || H <= 0) return;
            Brush accent = Theme.B("Accent"), soft = Theme.B("AccentSoft"), muted = Theme.B("Muted"), surface = Theme.B("Surface");
            double top = Compact ? 6 : 18, bottom = Compact ? 1 : 18;
            double t0 = now - Window;
            double X(double t) => W - (t - t0) / Window * W;
            var p = pts.Where(q => q.T >= t0 - Gap).ToList();

            // المحور: يكبر فوراً، ويصغر بس لو الفرق كبير (ما يتنطّط)
            double peak = Math.Max(10, p.Count > 0 ? p.Max(q => q.W) : 0) * 1.08;
            int want = Steps.FirstOrDefault(s => s >= peak); if (want == 0) want = (int)(Math.Ceiling(peak / 500) * 500);
            if (ymax == 0 || want > ymax || want < ymax * 0.55) ymax = want;
            double Y(double v) => H - bottom - Math.Min(v, ymax) / ymax * (H - top - bottom);

            double yTop = Math.Round(Y(ymax)) + 0.5, yBase = Math.Round(Y(0)) + 0.5;
            if (Compact) dc.DrawLine(new Pen(Theme.B("Line"), 1), new Point(0, yBase), new Point(W, yBase));
            else
            {
            dc.DrawLine(new Pen(Theme.B("Line"), 1), new Point(0, yTop), new Point(W, yTop));
            dc.DrawLine(new Pen(Theme.B("LineStrong"), 1), new Point(0, yBase), new Point(W, yBase));
            var lt = Text(ymax.ToString(CultureInfo.InvariantCulture) + " واط", muted); dc.DrawText(lt, new Point(W, yTop - lt.Height - 1));
            var l0 = Text("الآن", muted); dc.DrawText(l0, new Point(l0.Width, H - l0.Height + 2));
            var l1 = Text("قبل 10 دقائق", muted); dc.DrawText(l1, new Point(W, H - l1.Height + 2));
            }

            if (p.Count == 0 && Compact) return;
            if (p.Count == 0)
            {
                var m = Text("يبدأ القياس…", muted, 13); dc.DrawText(m, new Point((W + m.Width) / 2, (top + yBase - m.Height) / 2));
                return;
            }

            // قطع متصلة: تنقطع عند الفراغات، وعند الانتقال بين الشاحن والبطارية
            var segs = new List<List<Pt>>();
            for (int i = 0; i < p.Count; i++)
            {
                if (i == 0 || p[i].T - p[i - 1].T > Gap) segs.Add(new List<Pt> { p[i] });
                else if (p[i].Bat != p[i - 1].Bat) segs.Add(new List<Pt> { p[i - 1], p[i] });
                else segs[segs.Count - 1].Add(p[i]);
            }
            var line = new Pen(accent, 1.6) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var bat = new Pen(muted, 1.4) { DashStyle = new DashStyle(new[] { 2.5, 2.0 }, 0) };
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, W, H)));
            foreach (var s in segs.Where(s => s.Count > 1))
            {
                bool b = s[s.Count - 1].Bat;
                if (!b)
                {
                    var area = new StreamGeometry();
                    using (var g = area.Open())
                    {
                        g.BeginFigure(new Point(X(s[0].T), yBase), true, true);
                        foreach (var q in s) g.LineTo(new Point(X(q.T), Y(q.W)), true, true);
                        g.LineTo(new Point(X(s[s.Count - 1].T), yBase), true, false);
                    }
                    area.Freeze(); dc.DrawGeometry(soft, null, area);
                }
                var ln = new StreamGeometry();
                using (var g = ln.Open())
                {
                    g.BeginFigure(new Point(X(s[0].T), Y(s[0].W)), false, false);
                    for (int i = 1; i < s.Count; i++) g.LineTo(new Point(X(s[i].T), Y(s[i].W)), true, true);
                }
                ln.Freeze(); dc.DrawGeometry(null, b ? bat : line, ln);
            }
            dc.Pop();
            var last = p[p.Count - 1];
            if (now - last.T < Gap)
            {
                var head = new Point(Math.Max(4, X(last.T)), Y(last.W));
                if (live && pulse.IsEnabled)
                {
                    double ph = (Environment.TickCount % 1800) / 1800.0;
                    var ring = new SolidColorBrush(((SolidColorBrush)accent).Color) { Opacity = 0.5 * (1 - ph) };
                    dc.DrawEllipse(null, new Pen(ring, 1.5), head, 3.6 + 7 * ph, 3.6 + 7 * ph);
                }
                dc.DrawEllipse(last.Bat ? muted : accent, new Pen(surface, 2), head, 3.6, 3.6);
            }
        }
    }

    /* ───────────────────────── أعمدة: آخر 14 يوم، أو اليوم بالساعة (الأحدث شمال) ───────────────────────── */
    public sealed class Bar { public string Label, Tip; public double Wh; public bool Current, Pre, ShowLabel = true; }

    sealed class BarsChart : FrameworkElement
    {
        List<Bar> bars = new List<Bar>(); double floor = 300; string empty;
        int hover = -1;

        public BarsChart()
        {
            Theme.Changed += InvalidateVisual;
            ToolTipService.SetInitialShowDelay(this, 150);
            ToolTipService.SetBetweenShowDelay(this, 0);
            MouseMove += (s, e) => Hover(e.GetPosition(this).X);
            MouseLeave += (s, e) => { hover = -1; ToolTip = null; InvalidateVisual(); };
        }

        // floor: أعلى المحور ما بينزل عنه، فساعة قياس وحدة ما بتطلع عمود كامل
        public void Set(List<Bar> b, double floorWh, string emptyText = null)
        {
            bars = b; floor = floorWh; empty = emptyText;
            if (hover >= 0 && hover < bars.Count) ToolTip = bars[hover].Tip;
            InvalidateVisual();
        }

        double ColW => ActualWidth / Math.Max(1, bars.Count);
        double ColX(int i) => ActualWidth - (i + 1) * ColW;          // i = 0 الأقدم (يمين)

        void Hover(double x)
        {
            if (bars.Count == 0) return;
            int i = Math.Max(0, Math.Min(bars.Count - 1, bars.Count - 1 - (int)Math.Floor(x / ColW)));
            if (i == hover) return;
            hover = i; ToolTip = bars[i].Tip; InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            if (W <= 0 || H <= 0 || bars.Count == 0) return;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, W, H));
            const double label = 20;
            double area = H - label, cw = ColW, gap = Math.Max(2, Math.Min(4, cw * 0.22));
            double max = Math.Max(floor, bars.Max(d => d.Wh));
            var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var tf = new Typeface((FontFamily)Application.Current.Resources["NumFont"], FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var tfB = new Typeface((FontFamily)Application.Current.Resources["NumFont"], FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            Brush mid = Theme.B("AccentMid"), acc = Theme.B("Accent"), muted = Theme.B("Muted"), ink = Theme.B("Ink"), line = Theme.B("LineStrong"), bar = Theme.B("Bar");
            var faded = new SolidColorBrush(((SolidColorBrush)muted).Color) { Opacity = 0.45 }; faded.Freeze();
            var stripes = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute, SpreadMethod = GradientSpreadMethod.Repeat,
                StartPoint = new Point(0, 0), EndPoint = new Point(4.2, 4.2),
            };
            var ac = ((SolidColorBrush)acc).Color; var mc = ((SolidColorBrush)mid).Color;
            stripes.GradientStops.Add(new GradientStop(ac, 0)); stripes.GradientStops.Add(new GradientStop(ac, 0.5));
            stripes.GradientStops.Add(new GradientStop(mc, 0.5)); stripes.GradientStops.Add(new GradientStop(mc, 1));

            dc.DrawLine(new Pen(Theme.B("Line"), 1), new Point(0, Math.Round(area) + 0.5), new Point(W, Math.Round(area) + 0.5));
            for (int i = 0; i < bars.Count; i++)
            {
                var d = bars[i];
                double x = ColX(i) + gap / 2, w = cw - gap;
                if (i == hover) dc.DrawRectangle(Theme.B("Hover"), null, new Rect(ColX(i), 0, cw, H));
                if (!d.Pre && d.Wh > 0)
                {
                    double h = Math.Max(2, d.Wh / max * (area - 4));
                    var r = new Rect(Math.Round(x), Math.Round(area - h), Math.Max(1, Math.Round(w)), Math.Round(h));
                    if (d.Current) { dc.DrawRectangle(stripes, null, r); dc.DrawRectangle(acc, null, new Rect(r.X, r.Y, r.Width, Math.Min(2, r.Height))); }
                    else dc.DrawRectangle(bar, null, r);
                }
                if (d.ShowLabel)
                {
                    var t = new FormattedText(d.Label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, d.Current ? tfB : tf, 11,
                        d.Current ? ink : d.Pre ? faded : muted, ppd);
                    dc.DrawText(t, new Point(ColX(i) + (cw - t.Width) / 2, area + 4));
                }
            }
            if (empty != null)
            {
                var m = new FormattedText(empty, CultureInfo.InvariantCulture, FlowDirection.RightToLeft,
                    new Typeface((FontFamily)Application.Current.Resources["UiFont"], FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 13, muted, ppd);
                dc.DrawText(m, new Point((W + m.Width) / 2, (area - m.Height) / 2));
            }
        }
    }

    /* ───────────────────────── الأيقونة جنب الساعة: الرقم بلون شريط المهام، زي الساعة ───────────────────────── */
    sealed class Tray : IDisposable
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
        readonly Forms.NotifyIcon ni = new Forms.NotifyIcon();
        IntPtr handle; string lastKey;
        public event Action Click, RightClick;

        public Tray()
        {
            ni.MouseClick += (s, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left) Click?.Invoke();
                else if (e.Button == Forms.MouseButtons.Right) RightClick?.Invoke();
            };
            Render("–", true, false);
            ni.Text = "عداد الكهرباء";
            ni.Visible = true;
        }

        public void Set(string text, bool dim, bool warn, string tip)
        {
            Render(text, dim, warn);
            ni.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        static Draw.FontFamily Family(int len)
        {
            // Bahnschrift المضغوط للأرقام التلاتة: بتساع بدون ما تصغر
            foreach (var name in len >= 3 ? new[] { "Bahnschrift SemiBold Condensed", "Bahnschrift SemiBold", "Segoe UI Semibold" } : new[] { "Bahnschrift SemiBold", "Segoe UI Semibold" })
                try { return new Draw.FontFamily(name); } catch { }
            return new Draw.FontFamily("Segoe UI");
        }

        void Render(string text, bool dim, bool warn)
        {
            bool light = Theme.TaskbarLight;
            string key = text + dim + warn + light;
            if (key == lastKey) return;
            lastKey = key;
            int size = Forms.SystemInformation.SmallIconSize.Width;
            Draw.Color ink = warn ? (light ? Draw.Color.FromArgb(192, 57, 43) : Draw.Color.FromArgb(255, 123, 107))
                : light ? Draw.Color.FromArgb(dim ? 130 : 255, 23, 32, 43) : Draw.Color.FromArgb(dim ? 150 : 255, 255, 255, 255);
            using (var bmp = new Draw.Bitmap(size, size))
            using (var g = Draw.Graphics.FromImage(bmp))
            using (var fam = Family(text.Length))
            using (var path = new Draw.Drawing2D.GraphicsPath())
            using (var digit = new Draw.Drawing2D.GraphicsPath())
            using (var brush = new Draw.SolidBrush(ink))
            using (var m = new Draw.Drawing2D.Matrix())
            {
                g.SmoothingMode = Draw.Drawing2D.SmoothingMode.AntiAlias;
                g.PixelOffsetMode = Draw.Drawing2D.PixelOffsetMode.HighQuality;
                var fmt = Draw.StringFormat.GenericTypographic;
                path.AddString(text, fam, 0, 100, Draw.PointF.Empty, fmt);
                digit.AddString("0", fam, 0, 100, Draw.PointF.Empty, fmt);
                var b = path.GetBounds(); var d0 = digit.GetBounds();
                // كل الأرقام بنفس الارتفاع (زي الساعة)، وبتنضغط بالعرض بس لو ما ساعت
                float sc = Math.Min(size * 0.68f / d0.Height, (size - 1f) / Math.Max(1f, b.Width));
                m.Translate(size / 2f, size / 2f);
                m.Scale(sc, sc);
                m.Translate(-(b.X + b.Width / 2f), -(d0.Y + d0.Height / 2f));
                path.Transform(m);
                g.FillPath(brush, path);
                IntPtr h = bmp.GetHicon();
                var old = ni.Icon;
                ni.Icon = Draw.Icon.FromHandle(h);
                if (handle != IntPtr.Zero) DestroyIcon(handle);
                old?.Dispose();
                handle = h;
            }
        }

        public void Balloon(string title, string text) => ni.ShowBalloonTip(6000, title, text, Forms.ToolTipIcon.None);

        public void Dispose()
        {
            ni.Visible = false; ni.Dispose();
            if (handle != IntPtr.Zero) DestroyIcon(handle);
        }
    }

    /* ───────────────────────── التشغيل مع ويندوز ───────────────────────── */
    static class AutoStart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "PowerMeter";
        static string Exe => System.Reflection.Assembly.GetExecutingAssembly().Location;
        public static bool Enabled
        {
            get { try { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k?.GetValue(Name) != null; } catch { return false; } }
            set
            {
                try
                {
                    using (var k = Registry.CurrentUser.CreateSubKey(Key))
                        if (value) k.SetValue(Name, "\"" + Exe + "\" --tray"); else k.DeleteValue(Name, false);
                }
                catch (Exception ex) { Engine.Log(ex.ToString()); }
            }
        }
    }
}
