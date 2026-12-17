using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace PowerMeter
{
    public partial class Flyout : Window
    {
        readonly Engine e;
        public DateTime HiddenAt = DateTime.MinValue;
        public double AvgHigh;                     // متوسط آخر 5 دقائق (للتنبيه)

        static readonly Geometry IcoPlug = Geometry.Parse("M9,2 V8 M15,2 V8 M6,8 H18 V11 A6,6 0 0 1 6,11 Z M12,17 V22");
        static readonly Geometry IcoBolt = Geometry.Parse("M13,2 L4,14 H12 L11,22 L20,10 H12 Z");
        static readonly Geometry IcoBatt = Geometry.Parse("M2,7 H18 A1,1 0 0 1 19,8 V16 A1,1 0 0 1 18,17 H2 A1,1 0 0 1 1,16 V8 A1,1 0 0 1 2,7 Z M22,11 V13");
        static readonly Geometry IcoOff = Geometry.Parse("M12,3 A9,9 0 1 1 11.99,3 Z M12,8 V12 M12,16 V16.01");

        readonly List<(Grid row, TextBlock name, TextBlock pct, ColumnDefinition fill, ColumnDefinition rest)> appRows =
            new List<(Grid, TextBlock, TextBlock, ColumnDefinition, ColumnDefinition)>();

        public Flyout(Engine engine)
        {
            e = engine;
            InitializeComponent();
            BuildApps();
            BtnSettings.Click += (s, a) => ShowSettings(true);
            BtnBack.Click += (s, a) => ShowSettings(false);
            BtnSave.Click += (s, a) => SaveSettings();
            FCur.TextChanged += (s, a) => Units();
            LnkData.Click += (s, a) => Process.Start("explorer.exe", "\"" + Engine.Dir + "\"");
            SegApps.Checked += (s, a) => View(true);
            SegDays.Checked += (s, a) => View(false);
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
            var wa = SystemParameters.WorkArea;
            double w = ActualWidth > 0 ? ActualWidth : Width, h = ActualHeight;
            Left = wa.Right - w;
            Top = wa.Bottom - h;
            if (wa.Top > 0) Top = wa.Top;            // شريط المهام فوق
            if (wa.Left > 0) Left = wa.Left;         // شريط المهام يسار
        }

        void View(bool apps)
        {
            if (AppsList == null) return;
            AppsList.Visibility = apps ? Visibility.Visible : Visibility.Collapsed;
            Days.Visibility = apps ? Visibility.Collapsed : Visibility.Visible;
            AppsEmpty.Visibility = apps && AppsList.Children.OfType<Grid>().All(g => g.Visibility != Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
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
            CostLine.Inlines.Clear();
            if (start) CostLine.Text = "يبدأ القياس…";
            else if (stale) CostLine.Text = "ما في قراءات جديدة";
            else if (onBat) CostLine.Text = "على البطارية، بتنحسب لما تشحن";
            else
            {
                CostLine.Inlines.Add(new Run("≈ "));
                CostLine.Inlines.Add(new Run(Fmt.Money(total / 1000 * s.Price, cur)) { Foreground = Theme.B("Ink"), FontWeight = FontWeights.SemiBold });
                CostLine.Inlines.Add(new Run(" بالساعة"));
                if (high) CostLine.Inlines.Add(new Run("  ·  سحب عالي") { Foreground = Theme.B("Warn") });
            }
            bool showEst = !start && (acc == "approx" || acc == "good");
            EstTag.Visibility = showEst ? Visibility.Visible : Visibility.Collapsed;
            EstTag.ToolTip = note;

            Trace.Set(pts, now);
            Split(start || stale ? 0 : cpu, gpu, start || stale ? 0 : oth, chg);

            // الأرقام التلاتة
            double dayCost = sum.TodayWh / 1000 * s.Price, monCost = sum.MonthWh / 1000 * s.Price;
            DayCost.Text = Fmt.Money(dayCost, cur); DayKwh.Text = Fmt.Kwh(sum.TodayWh) + " kWh";
            KDay.ToolTip = sum.TodayWh > 0 ? "متوسط " + Fmt.LRE + Fmt.W(sum.TodayAvgW) + Fmt.PDF + " واط · أعلى " + Fmt.LRE + Fmt.W(sum.TodayPeak) + Fmt.PDF + " واط" : null;
            MonCost.Text = Fmt.Money(monCost, cur); MonKwh.Text = Fmt.Kwh(sum.MonthWh) + " kWh";
            Budget(DayBud, DayBudFill, dayCost, s.DailyBudget, KDay, "ميزانية اليوم");
            Budget(MonBud, MonBudFill, monCost, s.MonthlyBudget, KMon, "ميزانية الشهر");
            if (sum.ForecastWh != null)
            {
                FcCost.Text = Fmt.Money(sum.ForecastWh.Value / 1000 * s.Price, cur);
                FcCost.Foreground = Theme.B("Ink"); FcCost.FontWeight = FontWeights.SemiBold;
                FcSub.Text = "≈ " + Fmt.Kwh(sum.ForecastWh.Value) + " kWh";
                KFc.ToolTip = "حسب متوسط آخر أيامك";
            }
            else
            {
                int left = Math.Max(1, 3 - sum.FullDays);
                FcCost.Text = "–"; FcCost.Foreground = Theme.B("Muted"); FcCost.FontWeight = FontWeights.Normal;
                FcSub.Text = "بعد " + (left == 1 ? "يوم" : left == 2 ? "يومين" : left + " أيام");
                KFc.ToolTip = "بيظهر بعد 3 أيام قياس كاملة";
            }

            // البرامج
            var apps = sum.AppsToday; double appsTotal = apps.Sum(a => a.Value);
            for (int i = 0; i < appRows.Count; i++)
            {
                var r = appRows[i];
                if (i >= apps.Count) { r.row.Visibility = Visibility.Collapsed; continue; }
                var a = apps[i]; double share = a.Value / appsTotal * 100, ratio = a.Value / apps[0].Value;
                r.row.Visibility = Visibility.Visible;
                r.name.Text = Fmt.App(a.Key);
                r.pct.Text = Fmt.Pct(share);
                r.fill.Width = new GridLength(ratio, GridUnitType.Star);
                r.rest.Width = new GridLength(1 - ratio, GridUnitType.Star);
                r.row.ToolTip = Fmt.App(a.Key) + " · " + Fmt.LRE + (a.Value).ToString("0.00", CultureInfo.InvariantCulture) + " Wh" + Fmt.PDF + " · " + Fmt.Money(a.Value / 1000 * s.Price, cur);
            }
            View(SegApps.IsChecked == true);
            Days.Set(sum.Days, s.Price, cur);
        }

        void Budget(Grid bar, Border fill, double spent, double budget, FrameworkElement owner, string label)
        {
            bar.Visibility = budget > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (budget <= 0) return;
            double p = Math.Min(1, spent / budget);
            bar.ColumnDefinitions[0].Width = new GridLength(p, GridUnitType.Star);
            bar.ColumnDefinitions[1].Width = new GridLength(1 - p, GridUnitType.Star);
            fill.Background = spent / budget >= 0.9 ? Theme.B("Warn") : Theme.B("Accent");
            owner.ToolTip = label + " " + Fmt.Money(budget, e.S.Currency) + " · صرفت " + Fmt.LRE + Math.Round(spent / budget * 100) + "%" + Fmt.PDF;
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

        void BuildApps()
        {
            for (int i = 0; i < 4; i++)
            {
                var row = new Grid { Height = 33, Background = Brushes.Transparent, Visibility = Visibility.Collapsed };
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var name = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 3) };
                var pct = new TextBlock { FontSize = 12, Foreground = Theme.B("Muted"), HorizontalAlignment = HorizontalAlignment.Right, FontFamily = (FontFamily)FindResource("NumFont") };
                pct.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                var bar = new Grid { Height = 3 };
                Grid.SetRow(bar, 1);
                var fill = new ColumnDefinition(); var rest = new ColumnDefinition();
                bar.ColumnDefinitions.Add(fill); bar.ColumnDefinitions.Add(rest);
                var f = new Border(); f.SetResourceReference(Border.BackgroundProperty, "Accent");
                var t = new Border(); t.SetResourceReference(Border.BackgroundProperty, "Line"); Grid.SetColumn(t, 1);
                bar.Children.Add(f); bar.Children.Add(t);
                row.Children.Add(name); row.Children.Add(pct); row.Children.Add(bar);
                AppsList.Children.Add(row);
                appRows.Add((row, name, pct, fill, rest));
            }
        }

        /* ═════════ الإعدادات ═════════ */
        void ShowSettings(bool show, bool animate = true)
        {
            if (show)
            {
                var s = e.S; var C = CultureInfo.InvariantCulture;
                FPrice.Text = s.Price.ToString(C); FCur.Text = s.Currency;
                FDay.Text = s.DailyBudget > 0 ? s.DailyBudget.ToString(C) : "";
                FMon.Text = s.MonthlyBudget > 0 ? s.MonthlyBudget.ToString(C) : "";
                FHigh.Text = s.HighWatts > 0 ? s.HighWatts.ToString(C) : "";
                FStartup.IsChecked = AutoStart.Enabled; SaveMsg.Text = ""; Units();
            }
            MainPage.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            SettingsPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) Dispatcher.BeginInvoke(new Action(() => { FPrice.Focus(); FPrice.SelectAll(); }));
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
            }
            e.SaveSettings();
            AutoStart.Enabled = FStartup.IsChecked == true;
            ShowSettings(false);
        }

        void Err(string msg, TextBox box) { SaveMsg.Text = msg; SaveMsg.Foreground = Theme.B("Warn"); box.Focus(); box.SelectAll(); }
    }
}
