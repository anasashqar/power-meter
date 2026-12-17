using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace PowerMeter
{
    public partial class Flyout : Window
    {
        readonly Engine e;
        public DateTime HiddenAt = DateTime.MinValue;
        public double AvgHigh;                     // متوسط آخر 5 دقائق (للتنبيه)
        public bool Shooting;                      // وضع التصوير: ما بيتحرّك على الشاشة

        static readonly Geometry IcoPlug = Geometry.Parse("M9,2 V8 M15,2 V8 M6,8 H18 V11 A6,6 0 0 1 6,11 Z M12,17 V22");
        static readonly Geometry IcoBolt = Geometry.Parse("M13,2 L4,14 H12 L11,22 L20,10 H12 Z");
        static readonly Geometry IcoBatt = Geometry.Parse("M2,7 H18 A1,1 0 0 1 19,8 V16 A1,1 0 0 1 18,17 H2 A1,1 0 0 1 1,16 V8 A1,1 0 0 1 2,7 Z M22,11 V13");
        static readonly Geometry IcoOff = Geometry.Parse("M12,3 A9,9 0 1 1 11.99,3 Z M12,8 V12 M12,16 V16.01");

        sealed class AppRow { public Grid Row; public Image Icon; public Border Blank; public TextBlock Letter, Name, Pct; public ColumnDefinition Fill, Rest; }
        readonly List<AppRow> appRows = new List<AppRow>();

        public Flyout(Engine engine)
        {
            e = engine;
            InitializeComponent();
            BuildApps();
            BtnSettings.Click += (s, a) => ShowSettings(true);
            BtnBack.Click += (s, a) => ShowSettings(false);
            BtnSave.Click += (s, a) => SaveSettings();
            BtnSaver.Click += (s, a) => ToggleSaver();
            KFc.Cursor = Cursors.Hand;
            KFc.MouseLeftButtonUp += (s, a) => ShowSettings(true, focusHours: true);
            FCur.TextChanged += (s, a) => Units();
            LnkData.Click += (s, a) => Process.Start("explorer.exe", "\"" + Engine.Dir + "\"");
            SegApps.Checked += (s, a) => View(0);
            SegHours.Checked += (s, a) => View(1);
            SegDays.Checked += (s, a) => View(2);
            Deactivated += (s, a) => Dismiss();
            PreviewKeyDown += (s, a) =>
            {
                if (a.Key != Key.Escape) return;
                if (SettingsPage.Visibility == Visibility.Visible) ShowSettings(false); else Dismiss();
                a.Handled = true;
            };
            SizeChanged += (s, a) => Place();
            Theme.Changed += () => { splitKey = null; if (IsVisible) Refresh(); };
        }

        /* ═════════ الظهور: بالزاوية فوق الساعة، زي نوافذ ويندوز ═════════ */
        public void Open()
        {
            ShowSettings(false, animate: false);
            Refresh();
            Show(); UpdateLayout(); Place();
            Activate(); Focus();
            if (SystemParameters.ClientAreaAnimation)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                Lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
                Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
            }
        }

        public void Dismiss()
        {
            if (!IsVisible) return;
            HiddenAt = DateTime.Now;
            Hide();
        }

        void Place()
        {
            if (Shooting) { Left = -6000; Top = 0; return; }
            var wa = SystemParameters.WorkArea;
            double w = ActualWidth > 0 ? ActualWidth : Width, h = ActualHeight;
            Left = wa.Right - w;
            Top = wa.Bottom - h;
            if (wa.Top > 0) Top = wa.Top;            // شريط المهام فوق
            if (wa.Left > 0) Left = wa.Left;         // شريط المهام يسار
        }

        int view; Summary last;

        void View(int v)
        {
            if (AppsList == null) return;
            view = v;
            AppsList.Visibility = v == 0 ? Visibility.Visible : Visibility.Collapsed;
            Bars.Visibility = v == 0 ? Visibility.Collapsed : Visibility.Visible;
            AppsEmpty.Visibility = v == 0 && AppsList.Children.OfType<Grid>().All(g => g.Visibility != Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
            if (v > 0 && last != null) FillBars(last);
        }

        /* الأعمدة: «اليوم» بالساعة، أو آخر 14 يوم */
        void FillBars(Summary sum)
        {
            var s = e.S; string cur = s.Currency; var C = CultureInfo.InvariantCulture;
            var list = new List<Bar>();
            if (view == 2)
            {
                int first = sum.Days.FindIndex(x => x.Wh > 0);
                for (int i = 0; i < sum.Days.Count; i++)
                {
                    var d = sum.Days[i]; bool today = i == sum.Days.Count - 1, pre = first < 0 || i < first;
                    string date = Fmt.LRE + d.Date.Day.ToString(C) + Fmt.PDF + " " + Fmt.Months[d.Date.Month - 1];
                    string tip = pre ? date + "\nقبل ما يبدأ العداد"
                        : date + (today ? "، لسا ما خلص" : "") + "\n" + Fmt.Money(d.Wh / 1000 * s.Price, cur) + " · " + Fmt.LRE + Fmt.Kwh(d.Wh) + " kWh" + Fmt.PDF
                          + (d.AvgW > 0 ? "\nمتوسط " + Fmt.LRE + Fmt.W(d.AvgW) + Fmt.PDF + " واط" : "");
                    list.Add(new Bar { Label = d.Date.Day.ToString(C), Wh = d.Wh, Current = today, Pre = pre, Tip = tip });
                }
                Bars.Set(list, 300);
            }
            else
            {
                int nowH = DateTime.Now.Hour;
                for (int h = 0; h < 24; h++)
                {
                    bool pre = h > nowH; double wh = sum.HourWh[h], sec = sum.HourSec[h];
                    string span = Fmt.LRE + h.ToString("00", C) + ":00 – " + ((h + 1) % 24).ToString("00", C) + ":00" + Fmt.PDF;
                    string tip = pre ? span + "\nلسا ما إجت"
                        : wh <= 0 ? span + "\nما في سحب من الكهربا"
                        : span + (h == nowH ? "، لسا ما خلصت" : "") + "\n" + Fmt.Money(wh / 1000 * s.Price, cur) + " · " + Fmt.LRE + wh.ToString(wh < 10 ? "0.0" : "0", C) + " Wh" + Fmt.PDF
                          + (sec > 60 ? "\nمتوسط " + Fmt.LRE + Fmt.W(wh * 3600 / sec) + Fmt.PDF + " واط على " + Fmt.LRE + Math.Round(sec / 60).ToString(C) + Fmt.PDF + " دقيقة" : "");
                    list.Add(new Bar { Label = h.ToString(C), ShowLabel = h == nowH || (h % 3 == 0 && Math.Abs(h - nowH) > 1), Wh = wh, Current = h == nowH, Pre = pre, Tip = tip });
                }
                Bars.Set(list, 40);
            }
        }

        /* المبلغ: الرقم بخطه، والعملة أصغر وباهتة */
        void Money(TextBlock tb, double x, string cur, double unit = 0.64)
        {
            tb.Inlines.Clear();
            tb.Inlines.Add(new Run(Fmt.Cost(x)));
            var u = new Run(" " + cur) { FontSize = Math.Round(tb.FontSize * unit), FontWeight = FontWeights.Normal };
            u.SetResourceReference(TextElement.ForegroundProperty, "Muted");
            tb.Inlines.Add(u);
        }

        /* ═════════ التحديث (كل ثانيتين والنافذة ظاهرة) ═════════ */
        public void Refresh()
        {
            Settings s = e.S; string cur = s.Currency;
            double total, cpu, gpu, oth, chg, updated, now = Engine.Now();
            double? bat; string mode, acc, note; List<Pt> pts; Summary sum;
            lock (e.Gate)
            {
                total = e.TotalW; cpu = e.CpuW; gpu = e.GpuW; oth = e.OtherW; chg = e.ChargeW; updated = e.UpdatedAt;
                bat = e.BatteryPct; mode = e.Mode; acc = e.Accuracy(out note);
                pts = e.Recent.Where(p => p.T >= now - 660).ToList();
                sum = e.Summarize();
            }
            bool stale = mode != "start" && now - updated > 20, start = mode == "start", onBat = mode == "battery";
            var recent = pts.Where(p => p.T >= now - 300 && !p.Bat).ToList();
            AvgHigh = recent.Count > 20 ? recent.Average(p => p.W) : 0;
            bool high = !onBat && !stale && s.HighWatts > 0 && AvgHigh >= s.HighWatts;

            // الحالة
            string pct = bat != null ? " · " + Fmt.LRE + Math.Round(bat.Value).ToString(CultureInfo.InvariantCulture) + "%" + Fmt.PDF : "";
            if (stale) { PillIcon.Data = IcoOff; PillIcon.Stroke = Theme.B("Muted"); PillText.Text = "العداد متوقف"; Pill.ToolTip = "ما في قراءات جديدة"; }
            else if (start) { PillIcon.Data = IcoBolt; PillIcon.Stroke = Theme.B("Muted"); PillText.Text = "يبدأ القياس…"; Pill.ToolTip = null; }
            else if (onBat) { PillIcon.Data = IcoBatt; PillIcon.Stroke = Theme.B("Muted"); PillText.Text = "بطارية" + pct; Pill.ToolTip = "ما في سحب من الكهربا هلأ. اللي بتصرفه البطارية بينحسب لما تشحن"; }
            else
            {
                bool charging = chg > 0.5;
                PillIcon.Data = IcoPlug; PillIcon.Stroke = Theme.B("Accent");
                PillText.Text = (charging ? "يشحن" : "شاحن") + pct;
                Pill.ToolTip = charging ? "الشاحن موصول والبطارية بتشحن" : "الشاحن موصول";
            }

            // الرقم الكبير
            Watts.Text = start ? "–" : Fmt.W(total);
            Watts.Foreground = high ? Theme.B("Warn") : (onBat || stale) ? Theme.B("Muted") : Theme.B("Ink");
            Watts.Opacity = onBat ? 0.6 : 1;                 // على البطارية: الرقم للمعلومة بس، مش عم ينعدّ
            CostLine.ToolTip = onBat ? "الكهربا اللي بتصرفها البطارية بتنحسب لما توصل الشاحن وتشحن" : null;
            CostLine.Inlines.Clear();
            if (start) CostLine.Text = "يبدأ القياس…";
            else if (stale) CostLine.Text = "ما في قراءات جديدة";
            else if (onBat)
            {
                CostLine.Inlines.Add(new Run("من البطارية، "));
                CostLine.Inlines.Add(new Run("التكلفة واقفة") { Foreground = Theme.B("Ink"), FontWeight = FontWeights.SemiBold });
            }
            else
            {
                CostLine.Inlines.Add(new Run("≈ "));
                CostLine.Inlines.Add(new Run(Fmt.Cost(total / 1000 * s.Price)) { Foreground = Theme.B("Ink"), FontWeight = FontWeights.SemiBold, FontFamily = (FontFamily)FindResource("NumFont") });
                CostLine.Inlines.Add(new Run(" " + cur));
                CostLine.Inlines.Add(new Run(" بالساعة"));
            }
            // الدقّة بتلميح: على البطارية القراءة مقاسة، وعلى الشاحن تقدير
            Live.ToolTip = start || stale ? null : onBat ? "مقاس من البطارية" : high ? "سحب عالي\nتقدير: " + note : "تقدير: " + note;

            Trace.Set(pts, now);
            var tp = pts.Where(p => p.T >= now - 600).ToList();
            Trace.ToolTip = tp.Count > 1 ? "آخر 10 دقائق\nأعلى " + Fmt.LRE + Fmt.W(tp.Max(p => p.W)) + Fmt.PDF + " واط، وأقل " + Fmt.LRE + Fmt.W(tp.Min(p => p.W)) + Fmt.PDF + " واط" : null;
            Split(start || stale ? 0 : cpu, gpu, start || stale ? 0 : oth, chg);

            // الأرقام التلاتة
            double dayCost = sum.TodayWh / 1000 * s.Price, monCost = sum.MonthWh / 1000 * s.Price;
            Money(DayCost, dayCost, cur, 0.42);
            Money(MonCost, monCost, cur);
            Sub(DayKwh, KDay, sum.TodayWh, dayCost, s.DailyBudget, "ميزانية اليوم",
                sum.TodayWh > 0 ? "متوسط " + Fmt.LRE + Fmt.W(sum.TodayAvgW) + Fmt.PDF + " واط، وأعلى " + Fmt.LRE + Fmt.W(sum.TodayPeak) + Fmt.PDF + " واط" : null);
            Sub(MonKwh, KMon, sum.MonthWh, monCost, s.MonthlyBudget, "ميزانية الشهر", null);
            bool fixedHours = sum.ForecastHours > 0;
            if (sum.ForecastWh != null)
            {
                Money(FcCost, sum.ForecastWh.Value / 1000 * s.Price, cur);
                FcCost.Foreground = Theme.B("Ink"); FcCost.FontWeight = FontWeights.SemiBold;
                FcSub.Text = fixedHours ? Hours(sum.ForecastHours) + " باليوم" : Fmt.Kwh(sum.ForecastWh.Value) + " kWh";
                KFc.ToolTip = (fixedHours
                    ? "متوسط سحبك " + Fmt.LRE + Fmt.W(sum.ForecastAvgW) + Fmt.PDF + " واط على " + Hours(sum.ForecastHours) + " كهربا باليوم"
                    : "حسب متوسط أيامك الماضية") + "\n" + Fmt.LRE + Fmt.Kwh(sum.ForecastWh.Value) + " kWh" + Fmt.PDF + " · كبسة لتغيير ساعات الكهربا";
            }
            else
            {
                FcCost.Text = "–"; FcCost.Foreground = Theme.B("Muted"); FcCost.FontWeight = FontWeights.Normal;
                if (fixedHours) { FcSub.Text = "بعد دقائق"; KFc.ToolTip = "بيظهر بعد ربع ساعة قياس"; }
                else
                {
                    int left = Math.Max(1, 2 - sum.FullDays);
                    FcSub.Text = "بعد " + (left == 1 ? "يوم" : "يومين");
                    KFc.ToolTip = "بيظهر بعد يومين قياس، أو فوراً لو حدّدت ساعات الكهربا باليوم. كبسة للإعدادات";
                }
            }
            BtnSaver.IsChecked = s.SaverOn;
            BtnSaver.ToolTip = s.SaverOn ? "التوفير شغّال: إضاءة أقل ووضع توفير الطاقة. كبسة بترجّع زي ما كان" : "توفير: إضاءة أقل ووضع توفير الطاقة";

            // البرامج
            var apps = sum.AppsToday; double appsTotal = apps.Sum(a => a.Value);
            for (int i = 0; i < appRows.Count; i++)
            {
                var r = appRows[i];
                if (i >= apps.Count) { r.Row.Visibility = Visibility.Collapsed; continue; }
                var a = apps[i]; double share = a.Value / appsTotal * 100, ratio = a.Value / apps[0].Value;
                string name = Fmt.App(a.Key); var icon = Fmt.Icon(a.Key);
                r.Row.Visibility = Visibility.Visible;
                r.Name.Text = name;
                r.Icon.Source = icon; r.Icon.Visibility = icon != null ? Visibility.Visible : Visibility.Collapsed;
                r.Blank.Visibility = icon != null ? Visibility.Collapsed : Visibility.Visible;
                r.Letter.Text = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "";
                r.Pct.Text = Fmt.Pct(share);
                r.Fill.Width = new GridLength(ratio, GridUnitType.Star);
                r.Rest.Width = new GridLength(1 - ratio, GridUnitType.Star);
                r.Row.ToolTip = name + "\n" + Fmt.Money(a.Value / 1000 * s.Price, cur) + " · " + Fmt.LRE + a.Value.ToString(a.Value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " Wh" + Fmt.PDF + " اليوم";
            }
            last = sum;
            View(view);
        }

        /* السطر تحت المبلغ: الكيلوواط، أو إذا في ميزانية: قديش باقي منها (كلام بدل خط) */
        void Sub(TextBlock tb, FrameworkElement owner, double wh, double spent, double budget, string label, string extra)
        {
            string cur = e.S.Currency, kwh = Fmt.LRE + Fmt.Kwh(wh) + " kWh" + Fmt.PDF;
            tb.Inlines.Clear();
            if (budget <= 0)
            {
                tb.Inlines.Add(new Run(Fmt.Kwh(wh) + " kWh"));
                tb.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                owner.ToolTip = extra;
                return;
            }
            double left = budget - spent;
            tb.Inlines.Add(new Run(left >= 0 ? "باقي " : "زيادة ") { FontFamily = (FontFamily)FindResource("UiFont") });
            tb.Inlines.Add(new Run(Fmt.Cost(Math.Abs(left)) + " " + cur));
            if (spent / budget >= 0.9) tb.Foreground = Theme.B("Warn"); else tb.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            owner.ToolTip = label + " " + Fmt.Money(budget, cur) + "\n" + kwh + (extra != null ? "\n" + extra : "");
        }

        /* ═════════ توزيع السحب: شريط رفيع + مفتاح ═════════ */
        static readonly (string key, string name, string brush, double min)[] Parts =
        {
            ("cpu", "المعالج", "CCpu", 0.05), ("gpu", "كرت الشاشة", "CGpu", 0.05), ("oth", "الشاشة والقطع", "COth", 0.05), ("chg", "شحن البطارية", "CChg", 0.5),
        };
        string splitKey;

        void Split(double cpu, double gpu, double oth, double chg)
        {
            double[] v = { cpu, gpu, oth, chg };
            var on = Enumerable.Range(0, 4).Where(i => v[i] >= Parts[i].min).ToList();
            string key = string.Join(",", on);
            if (key != splitKey)
            {
                splitKey = key;
                SplitBar.Children.Clear(); SplitBar.ColumnDefinitions.Clear(); Legend.Children.Clear();
                if (on.Count == 0) { SplitBar.Children.Add(new Border { Background = Theme.B("Line") }); }
                int c = 0;
                foreach (int i in on)
                {
                    if (c > 0) SplitBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
                    SplitBar.ColumnDefinitions.Add(new ColumnDefinition());
                    var seg = new Border { Background = Theme.B(Parts[i].brush), Tag = i };
                    Grid.SetColumn(seg, SplitBar.ColumnDefinitions.Count - 1);
                    SplitBar.Children.Add(seg); c++;

                    var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 0), Tag = i };
                    item.Children.Add(new Rectangle { Width = 7, Height = 7, Fill = Theme.B(Parts[i].brush), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 6, 0) });
                    item.Children.Add(new TextBlock { Text = Parts[i].name, FontSize = 12, Foreground = Theme.B("Muted"), VerticalAlignment = VerticalAlignment.Center });
                    item.Children.Add(new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, FontFamily = (FontFamily)FindResource("NumFont") });
                    Legend.Children.Add(item);
                }
            }
            int col = 0;
            foreach (int i in on)
            {
                SplitBar.ColumnDefinitions[col].Width = new GridLength(Math.Max(0.01, v[i]), GridUnitType.Star);
                col += 2;
            }
            foreach (Border seg in SplitBar.Children.OfType<Border>().Where(b => b.Tag is int))
                seg.ToolTip = Parts[(int)seg.Tag].name + " · " + Fmt.LRE + Fmt.W(v[(int)seg.Tag]) + Fmt.PDF + " واط";
            foreach (StackPanel item in Legend.Children)
                ((TextBlock)item.Children[2]).Text = Fmt.W(v[(int)item.Tag]);
        }

        /* صف البرنامج: أيقونته الحقيقية، اسمه، حصته، وشريط رفيع تحت */
        void BuildApps()
        {
            for (int i = 0; i < 4; i++)
            {
                var r = new AppRow();
                r.Row = new Grid { Height = 33, Background = Brushes.Transparent, Visibility = Visibility.Collapsed };
                r.Row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
                r.Row.ColumnDefinitions.Add(new ColumnDefinition());
                r.Row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                r.Row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                r.Row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                r.Icon = new Image { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, FlowDirection = FlowDirection.LeftToRight };
                RenderOptions.SetBitmapScalingMode(r.Icon, BitmapScalingMode.HighQuality);
                r.Letter = new TextBlock { FontSize = 10, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontFamily = (FontFamily)FindResource("NumFont") };
                r.Letter.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                r.Blank = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Left, Child = r.Letter };
                r.Blank.SetResourceReference(Border.BackgroundProperty, "Line");

                r.Name = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 10, 3), VerticalAlignment = VerticalAlignment.Center };
                r.Pct = new TextBlock { FontSize = 12, FontFamily = (FontFamily)FindResource("NumFont"), VerticalAlignment = VerticalAlignment.Center };
                r.Pct.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                Grid.SetColumn(r.Name, 1); Grid.SetColumn(r.Pct, 2);

                var bar = new Grid { Height = 3 };
                Grid.SetRow(bar, 1); Grid.SetColumn(bar, 1); Grid.SetColumnSpan(bar, 2);
                r.Fill = new ColumnDefinition(); r.Rest = new ColumnDefinition();
                bar.ColumnDefinitions.Add(r.Fill); bar.ColumnDefinitions.Add(r.Rest);
                var f = new Border(); f.SetResourceReference(Border.BackgroundProperty, "Bar");
                var t = new Border(); t.SetResourceReference(Border.BackgroundProperty, "Line"); Grid.SetColumn(t, 1);
                bar.Children.Add(f); bar.Children.Add(t);

                r.Row.Children.Add(r.Icon); r.Row.Children.Add(r.Blank); r.Row.Children.Add(r.Name); r.Row.Children.Add(r.Pct); r.Row.Children.Add(bar);
                AppsList.Children.Add(r.Row);
                appRows.Add(r);
            }
        }

        static string Hours(double h)
        {
            string n = Fmt.LRE + h.ToString("0", CultureInfo.InvariantCulture) + Fmt.PDF;
            return h == 1 ? "ساعة" : h == 2 ? "ساعتين" : h <= 10 ? n + " ساعات" : n + " ساعة";
        }

        /* ═════════ التوفير ═════════ */
        public void OpenSettings() { Open(); ShowSettings(true); }

        public void ToggleSaver()
        {
            bool want = !e.S.SaverOn;
            if (!Saver.Set(e, want)) { BtnSaver.IsChecked = e.S.SaverOn; BtnSaver.ToolTip = "التوفير ما زبط على هالجهاز"; return; }
            if (IsVisible) Refresh();
        }

        /* ═════════ التصوير (للمراجعة): 0 البرامج، 1 اليوم، 2 الأيام، 3 الإعدادات ═════════ */
        public void Snap(string file, int page)
        {
            if (page == 3) ShowSettings(true, animate: false);
            else { ShowSettings(false, animate: false); (page == 0 ? SegApps : page == 1 ? SegHours : SegDays).IsChecked = true; Refresh(); }
            if (!IsVisible) Show();
            UpdateLayout();
            var root = (FrameworkElement)Content; const double sc = 2;
            double w = root.ActualWidth, h = root.ActualHeight;
            // النافذة RTL بتنعكس وقت العرض، فالتصوير المباشر بيطلع مقلوب: منرجّعه
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(-1, 1, w / 2, 0));
                dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, w, h));
            }
            var rtb = new RenderTargetBitmap((int)Math.Ceiling(w * sc), (int)Math.Ceiling(h * sc), 96 * sc, 96 * sc, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var f = File.Create(file)) enc.Save(f);
        }

        /* ═════════ الإعدادات ═════════ */
        void ShowSettings(bool show, bool animate = true, bool focusHours = false)
        {
            if (show)
            {
                foreach (RadioButton rb in FHours.Children) rb.IsChecked = Convert.ToDouble(rb.Tag, CultureInfo.InvariantCulture) == e.S.PowerHours;
                var s = e.S; var C = CultureInfo.InvariantCulture;
                FPrice.Text = s.Price.ToString(C); FCur.Text = s.Currency;
                FDay.Text = s.DailyBudget > 0 ? s.DailyBudget.ToString(C) : "";
                FMon.Text = s.MonthlyBudget > 0 ? s.MonthlyBudget.ToString(C) : "";
                FHigh.Text = s.HighWatts > 0 ? s.HighWatts.ToString(C) : "";
                FStartup.IsChecked = AutoStart.Enabled; SaveMsg.Text = ""; Units();
            }
            MainPage.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            SettingsPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show && focusHours) Dispatcher.BeginInvoke(new Action(() => (FHours.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true) ?? (RadioButton)FHours.Children[0]).Focus()));
            else if (show) Dispatcher.BeginInvoke(new Action(() => { FPrice.Focus(); FPrice.SelectAll(); }));
            else if (animate) Refresh();
        }

        void Units() { UPrice.Text = UDay.Text = UMon.Text = string.IsNullOrWhiteSpace(FCur.Text) ? e.S.Currency : FCur.Text.Trim(); }

        void SaveSettings()
        {
            double? price = Fmt.Parse(FPrice.Text);
            if (price == null || price <= 0 || price > 1000) { Err("اكتب سعر الكيلو رقم، مثلاً 0.6", FPrice); return; }
            double? day = Fmt.Parse(FDay.Text), mon = Fmt.Parse(FMon.Text), high = Fmt.Parse(FHigh.Text);
            if (FDay.Text.Trim() != "" && day == null) { Err("ميزانية اليوم لازم تكون رقم", FDay); return; }
            if (FMon.Text.Trim() != "" && mon == null) { Err("ميزانية الشهر لازم تكون رقم", FMon); return; }
            if (FHigh.Text.Trim() != "" && high == null) { Err("التنبيه لازم يكون رقم بالواط", FHigh); return; }
            lock (e.Gate)
            {
                e.S.Price = price.Value;
                e.S.Currency = string.IsNullOrWhiteSpace(FCur.Text) ? e.S.Currency : FCur.Text.Trim();
                e.S.DailyBudget = Math.Max(0, day ?? 0); e.S.MonthlyBudget = Math.Max(0, mon ?? 0); e.S.HighWatts = Math.Max(0, high ?? 0);
                var hrs = FHours.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true);
                if (hrs != null) e.S.PowerHours = Convert.ToDouble(hrs.Tag, CultureInfo.InvariantCulture);
            }
            e.SaveSettings();
            AutoStart.Enabled = FStartup.IsChecked == true;
            ShowSettings(false);
        }

        void Err(string msg, TextBox box) { SaveMsg.Text = msg; SaveMsg.Foreground = Theme.B("Warn"); box.Focus(); box.SelectAll(); }
    }
}
