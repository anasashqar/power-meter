using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PowerMeter
{
    public partial class App : Application
    {
        Mutex mutex; EventWaitHandle wake;
        Engine engine; Tray tray; Flyout flyout;
        ContextMenu menu; Window menuHost; MenuItem miAuto, miSaver;
        string alertDay; bool dayAlerted, monAlerted; DateTime highUntil = DateTime.MinValue; int highTicks;

        protected override void OnStartup(StartupEventArgs args)
        {
            base.OnStartup(args);
            int shot = Array.IndexOf(args.Args, "--shot");
            if (shot >= 0) { Shot(shot + 1 < args.Args.Length ? args.Args[shot + 1] : Path.GetTempPath()); return; }

            // نسخة وحدة بس: لو انفتح مرة تانية، بيفتح نافذة النسخة الشغّالة
            mutex = new Mutex(true, @"Local\PowerMeter.Native", out bool first);
            if (!first)
            {
                try { EventWaitHandle.OpenExisting(@"Local\PowerMeter.Open").Set(); } catch { }
                Shutdown(); return;
            }
            wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PowerMeter.Open");
            new Thread(() => { while (wake.WaitOne()) Dispatcher.BeginInvoke(new Action(() => flyout.Open())); }) { IsBackground = true }.Start();

            DispatcherUnhandledException += (s, e) => { Engine.Log(e.Exception.ToString()); e.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Engine.Log("crash: " + e.ExceptionObject);
            Engine.Log("start " + string.Join(" ", args.Args));
            Theme.Init();
            engine = new Engine();
            if (!engine.S.Initialized) { AutoStart.Enabled = true; engine.S.Initialized = true; engine.SaveSettings(); }

            flyout = new Flyout(engine);
            tray = new Tray();
            tray.Click += Toggle;
            tray.RightClick += ShowMenu;
            Theme.Changed += OnTick;

            engine.Ticked += () => Dispatcher.BeginInvoke(new Action(OnTick));
            engine.Start();
            SessionEnding += (s, e) => { Engine.Log("exit: windows " + e.ReasonSessionEnding); engine.Save(); };

            if (!args.Args.Contains("--tray")) Dispatcher.BeginInvoke(new Action(() => flyout.Open()));
        }

        /* تصوير النافذة لملفات PNG (فاتح وداكن) بدون ما يلمس البيانات */
        async void Shot(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                Theme.Init();
                engine = new Engine { ReadOnly = true }; engine.Start();
                flyout = new Flyout(engine) { Shooting = true, ShowActivated = false };
                await System.Threading.Tasks.Task.Delay(12000);
                foreach (var dark in new[] { false, true })
                {
                    Theme.Force = dark; Theme.Apply();
                    for (int p = 0; p < 4; p++) flyout.Snap(Path.Combine(dir, (dark ? "dark" : "light") + p + ".png"), p);
                }
            }
            catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "shot-error.txt"), ex.ToString()); }
            engine?.Dispose(); Shutdown();
        }

        void Toggle()
        {
            if (flyout.IsVisible) { flyout.Dismiss(); return; }
            // نفس الكبسة اللي سكّرت النافذة (فقدت التركيز) ما ترجع تفتحها
            if ((DateTime.Now - flyout.HiddenAt).TotalMilliseconds < 350) return;
            flyout.Open();
        }

        void OnTick()
        {
            if (engine == null) return;
            if (flyout.IsVisible) flyout.Refresh();
            double w, now = Engine.Now(), updated; string mode; Summary sum;
            lock (engine.Gate) { w = engine.TotalW; mode = engine.Mode; updated = engine.UpdatedAt; sum = engine.Summarize(); }
            var s = engine.S;
            double dayCost = sum.TodayWh / 1000 * s.Price;
            string today = Fmt.Money(dayCost, s.Currency);
            bool stale = mode != "start" && now - updated > 20;

            // الأيقونة
            if (mode == "start" || stale) tray.Set("–", true, false, stale ? "العداد متوقف" : "العداد يبدأ…");
            else if (mode == "battery") tray.Set(Fmt.W(w), true, false, "من البطارية، التكلفة واقفة · اليوم " + today);
            else
            {
                bool high = s.HighWatts > 0 && w >= s.HighWatts;
                tray.Set(Math.Round(w).ToString("0"), false, high, Fmt.LRE + Fmt.W(w) + Fmt.PDF + " واط · اليوم " + today);
            }

            // التنبيهات: مرة وحدة باليوم لكل ميزانية، وسحب عالي لدقيقة كاملة
            string d = Engine.DayKey(DateTime.Today);
            if (d != alertDay) { alertDay = d; dayAlerted = false; if (DateTime.Today.Day == 1) monAlerted = false; }
            if (s.DailyBudget > 0 && !dayAlerted && dayCost >= s.DailyBudget)
            { dayAlerted = true; tray.Balloon("وصلت ميزانية اليوم", "صرفت " + today + " من " + Fmt.Money(s.DailyBudget, s.Currency)); }
            double monCost = sum.MonthWh / 1000 * s.Price;
            if (s.MonthlyBudget > 0 && !monAlerted && monCost >= s.MonthlyBudget)
            { monAlerted = true; tray.Balloon("وصلت ميزانية الشهر", "صرفت " + Fmt.Money(monCost, s.Currency) + " من " + Fmt.Money(s.MonthlyBudget, s.Currency)); }
            highTicks = s.HighWatts > 0 && mode == "plugged" && w >= s.HighWatts ? highTicks + 1 : 0;
            if (highTicks >= 30 && DateTime.Now > highUntil)
            { highUntil = DateTime.Now.AddMinutes(30); tray.Balloon("سحب عالي", "الجهاز بيسحب " + Fmt.LRE + Fmt.W(w) + Fmt.PDF + " واط من دقيقة"); }
        }

        /* قائمة الكبسة اليمين: نافذة مخفية بتاخد التركيز عشان القائمة تسكّر لما تكبس برّا */
        MenuItem miNow;
        void ShowMenu()
        {
            if (menu == null)
            {
                menu = new ContextMenu { Placement = PlacementMode.AbsolutePoint };
                // سطر الحالة: الرقم الحالي وتكلفة اليوم (للقراءة بس)
                miNow = new MenuItem { IsHitTestVisible = false, Focusable = false, FontSize = 12.5 };
                miNow.SetResourceReference(Control.ForegroundProperty, "Muted");
                var open = new MenuItem { Header = "فتح العداد", FontWeight = FontWeights.SemiBold };
                open.Click += (s, e) => flyout.Open();
                var settings = new MenuItem { Header = "الإعدادات" };
                settings.Click += (s, e) => flyout.OpenSettings();
                miSaver = new MenuItem { Header = "توفير الطاقة", IsCheckable = true };
                miSaver.Click += (s, e) => flyout.ToggleSaver();
                miAuto = new MenuItem { Header = "يشتغل مع ويندوز", IsCheckable = true };
                miAuto.Click += (s, e) => AutoStart.Enabled = miAuto.IsChecked;
                var quit = new MenuItem { Header = "إغلاق العداد" };
                quit.Click += (s, e) => { Engine.Log("exit: menu"); Quit(); };
                foreach (var it in new Control[] { miNow, new Separator(), open, settings, new Separator(), miSaver, miAuto, new Separator(), quit }) menu.Items.Add(it);
                menu.Closed += (s, e) => menuHost.Hide();
                menuHost = new Window
                {
                    WindowStyle = WindowStyle.None, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize, Topmost = true,
                    Width = 1, Height = 1, Left = -32000, Top = -32000, ShowActivated = true,
                };
            }
            flyout.Dismiss();
            double w; string mode; Summary sum;
            lock (engine.Gate) { w = engine.TotalW; mode = engine.Mode; sum = engine.Summarize(); }
            string today = Fmt.Money(sum.TodayWh / 1000 * engine.S.Price, engine.S.Currency);
            miNow.Header = mode == "start" ? "يبدأ القياس…"
                : mode == "battery" ? "من البطارية، التكلفة واقفة · اليوم " + today
                : Fmt.LRE + Fmt.W(w) + Fmt.PDF + " واط · اليوم " + today;
            miAuto.IsChecked = AutoStart.Enabled; miSaver.IsChecked = engine.S.SaverOn;
            menuHost.Show(); menuHost.Activate();
            var p = System.Windows.Forms.Control.MousePosition;
            var src = PresentationSource.FromVisual(menuHost);
            var dip = src != null ? src.CompositionTarget.TransformFromDevice.Transform(new Point(p.X, p.Y)) : new Point(p.X, p.Y);
            menu.PlacementTarget = menuHost;
            menu.HorizontalOffset = dip.X; menu.VerticalOffset = dip.Y;
            menu.IsOpen = true;
        }

        void Quit()
        {
            engine?.Dispose();
            tray?.Dispose();
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { engine?.Save(); tray?.Dispose(); } catch { }
            base.OnExit(e);
        }
    }
}
