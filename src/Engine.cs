using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;

namespace PowerMeter
{
    /* ───────────────────────── نماذج البيانات ───────────────────────── */

    public struct Pt
    {
        public double T, W; public bool Bat;
        public Pt(double t, double w, bool bat) { T = t; W = w; Bat = bat; }
    }

    public sealed class Hour { public double Wh, Cpu, Gpu, Other, Chg, Sec, Peak; public double? Min; }

    public sealed class Settings
    {
        public double Price = 0.6;
        public string Currency = "₪";
        public double DailyBudget, MonthlyBudget, HighWatts;
        public double PowerHours;                 // ساعات الكهربا باليوم للتوقع (0 = تلقائي من أيامك)
        public bool SaverOn; public int SaverPrevBright = -1; public string SaverPrevOverlay;
        // متقدّم (من الملف بس)
        public double OtherWatts = 14, ChargerEff = 0.90, ChargerWatts = 65, CpuIdleWatts = 4, CpuMaxWatts = 28, IgpuMaxWatts = 8;
        public bool Initialized;
    }

    public sealed class DayRow { public DateTime Date; public double Wh, AvgW; }

    public sealed class Summary
    {
        public double TodayWh, TodayAvgW, TodayPeak, MonthWh;
        public List<DayRow> Days = new List<DayRow>();
        public double? ForecastWh; public double ForecastAvgW, ForecastHours; public int FullDays;
        public double[] HourWh = new double[24], HourSec = new double[24];
        public List<KeyValuePair<string, double>> AppsToday = new List<KeyValuePair<string, double>>();
    }

    sealed class Interval { public double T0, T1, Dt, TotalWh, CpuW, IgpuW, GpuW; public Dictionary<int, double> GpuByPid; }

    /* ───────────────────────── المحرك: القياس + الحساب + الحفظ ─────────────────────────
       منقول من نسخة بايثون (accounting.py) بنفس النموذج:
       المعالج (عدّاد طاقة ويندوز أو تقدير من الاستخدام) ÷ كفاءة منظّم الجهد
       + الكرت + الشحن ÷ كفاءة دارة الشحن + الشاشة والقطع (يتعلّمها من فترات البطارية)
       والمجموع ÷ كفاءة الشاحن (أقل بالأحمال الخفيفة) = السحب من الحيط. على البطارية ما في عدّ. */
    public sealed class Engine : IDisposable
    {
        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PowerMeter");
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public static double Now() => (DateTime.UtcNow - Epoch).TotalSeconds;
        public static DateTime Local(double t) => Epoch.AddSeconds(t).ToLocalTime();
        public static string HourKey(DateTime d) => d.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture);
        public static string DayKey(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        const double MaxGap = 20, VrmEff = 0.90, ChargeEff = 0.95, BrightSlope0 = 0.06, NoValue = -2147483648;

        public readonly object Gate = new object();
        public Settings S = new Settings();
        public readonly Dictionary<string, Hour> Hours = new Dictionary<string, Hour>();
        public readonly Dictionary<string, Dictionary<string, double>> Apps = new Dictionary<string, Dictionary<string, double>>();
        public readonly List<Pt> Recent = new List<Pt>();
        public bool ReadOnly;                     // وضع التصوير: ما يكتب على البيانات

        // الحالة الحيّة
        public double TotalW, CpuW, GpuW, OtherW, ChargeW, UpdatedAt;
        public double? BatteryPct, Brightness, CpuUtil;
        public bool HasBattery;
        public string Mode = "start", CpuSource;

        // التعلّم والمعايرة
        public double? OtherLearned; public int LearnN; public double CalOffset; double[] scr;   // b, r, bb, br

        public event Action Ticked;

        readonly Sampler sampler = new Sampler();
        readonly Attributor attributor = new Attributor();
        Timer timer; int busy; DateTime lastSave = DateTime.Now;
        double? pT, pPwh, pGpu, pDis; bool pOnline;

        public Engine() { Directory.CreateDirectory(Dir); Load(); }
        public void Start() => timer = new Timer(_ => Tick(), null, 300, 2000);

        void Tick()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                var info = Account(sampler.Read());
                if (info != null) attributor.Step(this, info);
                if ((DateTime.Now - lastSave).TotalSeconds >= 60) { Save(); lastSave = DateTime.Now; }
                Ticked?.Invoke();
            }
            catch (Exception ex) { Log(ex.ToString()); }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        /* ── النموذج ── */
        double ChargerEffAt(double dcW)
        {
            double frac = Math.Max(0, dcW) / Math.Max(30.0, S.ChargerWatts);
            return Math.Max(0.5, S.ChargerEff - 0.10 * Math.Exp(-frac / 0.12));
        }

        double BrightSlope()
        {
            if (scr == null) return BrightSlope0;
            double var = scr[2] - scr[0] * scr[0], cov = scr[3] - scr[0] * scr[1], lam = 100;
            return Math.Min(0.2, Math.Max(0, (cov + BrightSlope0 * lam) / (Math.Max(0, var) + lam)));
        }

        void LearnOther(double residual, double? bright)
        {
            OtherLearned = OtherLearned == null ? residual : OtherLearned.Value * 0.98 + residual * 0.02;
            LearnN++;
            if (bright == null) return;
            double b = bright.Value;
            if (scr == null) { scr = new[] { b, residual, b * b, b * residual }; return; }
            double[] v = { b, residual, b * b, b * residual };
            for (int i = 0; i < 4; i++) scr[i] += 0.01 * (v[i] - scr[i]);
        }

        double OtherWattsNow()
        {
            double baseW = OtherLearned ?? S.OtherWatts;
            if (OtherLearned != null && scr != null && Brightness != null) baseW += BrightSlope() * (Brightness.Value - scr[0]);
            return Math.Max(0.3, baseW + CalOffset);
        }

        void SplitAdd(double t0, double t1, double total, double cpu, double gpu, double other, double chg, double powerW)
        {
            double span = t1 - t0, t = t0;
            while (t < t1 - 1e-9)
            {
                var d = Local(t); var hs = new DateTime(d.Year, d.Month, d.Day, d.Hour, 0, 0, DateTimeKind.Local);
                double hsT = (hs.ToUniversalTime() - Epoch).TotalSeconds;
                double end = Math.Min(t1, hsT + 3600), f = (end - t) / span;
                string k = HourKey(hs);
                if (!Hours.TryGetValue(k, out var h)) Hours[k] = h = new Hour();
                h.Wh += total * f; h.Cpu += cpu * f; h.Gpu += gpu * f; h.Other += other * f; h.Chg += chg * f;
                h.Sec += end - t; h.Peak = Math.Max(h.Peak, powerW); h.Min = h.Min == null ? powerW : Math.Min(h.Min.Value, powerW);
                t = end;
            }
        }

        Interval Account(Sample s)
        {
            double now = s.T, gpuW = s.GpuW;
            bool online = s.Online ?? true;
            double? dis = s.DischargeMw; bool disOk = dis != null && dis.Value != NoValue && dis.Value > 0;

            double? t0 = pT, pwh0 = pPwh, gpu0 = pGpu, dis0 = pDis; bool online0 = pOnline;
            pT = now; pPwh = s.CpuPwh; pGpu = gpuW; pDis = (!online && disOk) ? dis : null; pOnline = online;

            lock (Gate)
            {
                if (s.CpuUtil != null) CpuUtil = s.CpuUtil;
                if (s.BatteryPct != null) BatteryPct = s.BatteryPct;
                if (s.Brightness != null) Brightness = s.Brightness;
                HasBattery = s.HasBattery; UpdatedAt = now;
            }

            double dt = t0 != null ? now - t0.Value : 0;
            if (dt <= 0 || dt > MaxGap) return null;

            // المعالج
            double cpuWh; string source;
            if (s.CpuPwh == null && s.CpuMw == null)
            {
                double u = Math.Min(100, CpuUtil ?? 0);
                cpuWh = (S.CpuIdleWatts + (S.CpuMaxWatts - S.CpuIdleWatts) * u / 100) * dt / 3600; source = "model";
            }
            else if (s.CpuPwh != null && pwh0 != null && s.CpuPwh >= pwh0) { cpuWh = (s.CpuPwh.Value - pwh0.Value) / 1e12; source = "meter"; }
            else { cpuWh = (s.CpuMw ?? 0) / 1000 * dt / 3600; source = "meter"; }
            // كرت الشاشة المدمج جوّا المعالج: عدّاد الطاقة بيحسبه أصلاً، والتقدير لازم يزيده
            double igpuW = gpuW < 0.5 ? S.IgpuMaxWatts * Math.Min(100, s.GpuUtil) / 100 : 0;
            if (source == "model") cpuWh += igpuW * dt / 3600;
            double cpuW = cpuWh * 3600 / dt;
            igpuW = Math.Min(igpuW, cpuW * 0.6);
            double gpuAvg = gpu0 != null ? (gpu0.Value + gpuW) / 2 : gpuW, gpuWh = gpuAvg * dt / 3600, igpuWh = igpuW * dt / 3600;

            // على البطارية: ما في سحب من الكهربا، بس منتعلّم منه سحب الشاشة والقطع
            if (!online || !online0)
            {
                double batW;
                lock (Gate)
                {
                    if (disOk)
                    {
                        double dW = dis.Value / 1000; batW = dis0 != null ? (dis0.Value / 1000 + dW) / 2 : dW;
                        LearnOther(Math.Max(0, batW - cpuW / VrmEff - gpuAvg), s.Brightness);
                    }
                    else batW = cpuW / VrmEff + gpuAvg + OtherWattsNow();
                    TotalW = batW; CpuW = cpuW - igpuW; GpuW = gpuAvg + igpuW; OtherW = Math.Max(0, batW - cpuW - gpuAvg); ChargeW = 0;
                    Mode = "battery"; CpuSource = source;
                    Push(new Pt(now, batW, true));
                }
                return null;
            }

            double chargeDc = (s.Charging && s.ChargeMw != null && s.ChargeMw.Value != NoValue && s.ChargeMw > 0) ? s.ChargeMw.Value / 1000 : 0;
            Interval info;
            lock (Gate)
            {
                double dcWh = cpuWh / VrmEff + gpuWh + (OtherWattsNow() + chargeDc / ChargeEff) * dt / 3600;
                double e = ChargerEffAt(dcWh * 3600 / dt);
                double totalWh = dcWh / e, chgWh = chargeDc * dt / 3600 / ChargeEff / e;
                double otherWh = Math.Max(0, totalWh - cpuWh - gpuWh - chgWh), totalW = totalWh * 3600 / dt;
                SplitAdd(t0.Value, now, totalWh, cpuWh - igpuWh, gpuWh + igpuWh, otherWh, chgWh, totalW);
                TotalW = totalW; CpuW = cpuW - igpuW; GpuW = gpuAvg + igpuW; OtherW = otherWh * 3600 / dt; ChargeW = chgWh * 3600 / dt;
                Mode = "plugged"; CpuSource = source;
                Push(new Pt(now, totalW, false));
                info = new Interval { T0 = t0.Value, T1 = now, Dt = dt, TotalWh = totalWh, CpuW = cpuW, IgpuW = igpuW, GpuW = gpuAvg, GpuByPid = s.GpuByPid };
            }
            return info;
        }

        void Push(Pt p)
        {
            Recent.Add(p);
            double cut = p.T - 900;
            int n = 0; while (n < Recent.Count && Recent[n].T < cut) n++;
            if (n > 0) Recent.RemoveRange(0, n);
        }

        public void AddApp(DateTime when, string app, double wh)
        {
            string d = DayKey(when);
            if (!Apps.TryGetValue(d, out var m)) Apps[d] = m = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            m.TryGetValue(app, out var v); m[app] = v + wh;
        }

        /* ── قراءة للواجهة (تحت القفل) ── */
        public string Accuracy(out string note)
        {
            if (CpuSource == "model") { note = "جهازك ما فيه عدّاد طاقة للمعالج، فسحبه مقدّر من نسبة الاستخدام"; return "approx"; }
            if (LearnN >= 150) { note = "تعلّم سحب الشاشة والقطع من البطارية"; return "high"; }
            note = "بتزيد الدقة لحالها لما تشتغل شوي على البطارية"; return "good";
        }

        public Summary Summarize()
        {
            var r = new Summary(); var today = DateTime.Today;
            string dk = DayKey(today), mk = today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            double tSec = 0;
            var dayWh = new Dictionary<string, double>(); var daySec = new Dictionary<string, double>();
            foreach (var kv in Hours)
            {
                string day = kv.Key.Substring(0, 10); var h = kv.Value;
                dayWh.TryGetValue(day, out var w); dayWh[day] = w + h.Wh;
                daySec.TryGetValue(day, out var sc); daySec[day] = sc + h.Sec;
                if (day == dk)
                {
                    r.TodayWh += h.Wh; tSec += h.Sec; r.TodayPeak = Math.Max(r.TodayPeak, h.Peak);
                    if (int.TryParse(kv.Key.Substring(11, 2), out int hr) && hr >= 0 && hr < 24) { r.HourWh[hr] += h.Wh; r.HourSec[hr] += h.Sec; }
                }
                if (kv.Key.StartsWith(mk, StringComparison.Ordinal)) r.MonthWh += h.Wh;
            }
            r.TodayAvgW = tSec > 0 ? r.TodayWh * 3600 / tSec : 0;
            for (int i = 13; i >= 0; i--)
            {
                var d = today.AddDays(-i); string k = DayKey(d);
                dayWh.TryGetValue(k, out var w); daySec.TryGetValue(k, out var sc);
                r.Days.Add(new DayRow { Date = d, Wh = w, AvgW = sc > 0 ? w * 3600 / sc : 0 });
            }
            // توقّع الشهر
            int dim = DateTime.DaysInMonth(today.Year, today.Month), rest = dim - today.Day;
            double wh7 = 0, sec7 = 0;
            for (int i = 0; i < 7; i++) { string k = DayKey(today.AddDays(-i)); dayWh.TryGetValue(k, out var w); daySec.TryGetValue(k, out var sc); wh7 += w; sec7 += sc; }
            r.ForecastAvgW = sec7 >= 900 ? wh7 * 3600 / sec7 : 0;
            r.ForecastHours = S.PowerHours;
            if (S.PowerHours > 0)
            {
                // عدد ساعات كهربا ثابت: متوسط السحب × الساعات، من أول ربع ساعة قياس
                if (r.ForecastAvgW > 0)
                {
                    double daily = r.ForecastAvgW * S.PowerHours;
                    r.ForecastWh = r.MonthWh + Math.Max(0, daily - r.TodayWh) + daily * rest;
                }
            }
            else
            {
                // تلقائي: متوسط أيامك الماضية (يومين على الأقل)
                var full = r.Days.Take(13).Skip(6).Where(x => x.Wh > 0 && x.AvgW > 0).Select(x => x.Wh).ToList();
                r.FullDays = full.Count;
                if (full.Count >= 2)
                {
                    double avg = full.Average();
                    r.ForecastWh = r.MonthWh + Math.Max(0, avg - r.TodayWh) + avg * rest;
                }
            }
            if (Apps.TryGetValue(dk, out var apps))
                r.AppsToday = apps.Where(a => a.Value > 0).OrderByDescending(a => a.Value).ToList();
            return r;
        }

        /* ── الحفظ: نفس صيغة نسخة بايثون (hourly.json) ── */
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        string P(string f) => Path.Combine(Dir, f);

        static double D(object o) => o == null ? 0 : Convert.ToDouble(o, CultureInfo.InvariantCulture);

        void Load()
        {
            try { if (File.Exists(P("settings.json"))) S = Json.Deserialize<Settings>(File.ReadAllText(P("settings.json"))) ?? new Settings(); } catch (Exception ex) { Log(ex.ToString()); }
            try
            {
                if (File.Exists(P("hourly.json")))
                    foreach (var kv in Json.Deserialize<Dictionary<string, Dictionary<string, object>>>(File.ReadAllText(P("hourly.json"))))
                    {
                        var m = kv.Value;
                        m.TryGetValue("min", out var mn);
                        Hours[kv.Key] = new Hour
                        {
                            Wh = D(m.ContainsKey("wh") ? m["wh"] : null), Cpu = D(m.ContainsKey("cpu") ? m["cpu"] : null),
                            Gpu = D(m.ContainsKey("gpu") ? m["gpu"] : null), Other = D(m.ContainsKey("other") ? m["other"] : null),
                            Chg = D(m.ContainsKey("chg") ? m["chg"] : null), Sec = D(m.ContainsKey("sec") ? m["sec"] : null),
                            Peak = D(m.ContainsKey("peak") ? m["peak"] : null), Min = mn == null ? (double?)null : D(mn),
                        };
                    }
            }
            catch (Exception ex) { Log(ex.ToString()); }
            try
            {
                if (File.Exists(P("apps.json")))
                    foreach (var kv in Json.Deserialize<Dictionary<string, Dictionary<string, object>>>(File.ReadAllText(P("apps.json"))))
                        Apps[kv.Key] = kv.Value.ToDictionary(a => a.Key, a => D(a.Value), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) { Log(ex.ToString()); }
            try
            {
                if (File.Exists(P("names.json")))
                    foreach (var kv in Json.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(P("names.json"))))
                        if (kv.Value != null && kv.Value.Length == 2) Fmt.Known[kv.Key] = new AppInfo { Name = kv.Value[0], Path = kv.Value[1] };
            }
            catch (Exception ex) { Log(ex.ToString()); }
            try
            {
                if (File.Exists(P("state.json")))
                {
                    var m = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(P("state.json")));
                    if (m.TryGetValue("other_w", out var o) && o != null) OtherLearned = D(o);
                    if (m.TryGetValue("n", out var n)) LearnN = (int)D(n);
                    if (m.TryGetValue("cal_offset_w", out var c)) CalOffset = D(c);
                    if (m.TryGetValue("scr", out var sc) && sc is Dictionary<string, object> sd)
                        scr = new[] { D(sd["b"]), D(sd["r"]), D(sd["bb"]), D(sd["br"]) };
                }
            }
            catch (Exception ex) { Log(ex.ToString()); }
        }

        public void SaveSettings() { if (ReadOnly) return; lock (Gate) Write("settings.json", Json.Serialize(S)); }

        public void Save()
        {
            if (ReadOnly) return;
            lock (Gate)
            {
                var hours = Hours.ToDictionary(kv => kv.Key, kv => new Dictionary<string, object>
                {
                    ["wh"] = kv.Value.Wh, ["cpu"] = kv.Value.Cpu, ["gpu"] = kv.Value.Gpu, ["other"] = kv.Value.Other,
                    ["chg"] = kv.Value.Chg, ["sec"] = kv.Value.Sec, ["peak"] = kv.Value.Peak, ["min"] = kv.Value.Min,
                });
                Write("hourly.json", Json.Serialize(hours));
                string cut = DayKey(DateTime.Today.AddDays(-90));              // البرامج: آخر 90 يوم بيكفي
                foreach (var k in Apps.Keys.Where(k => string.CompareOrdinal(k, cut) < 0).ToList()) Apps.Remove(k);
                Write("apps.json", Json.Serialize(Apps));
                Write("state.json", Json.Serialize(new Dictionary<string, object>
                {
                    ["other_w"] = OtherLearned, ["n"] = LearnN, ["cal_offset_w"] = CalOffset,
                    ["scr"] = scr == null ? null : new Dictionary<string, object> { ["b"] = scr[0], ["r"] = scr[1], ["bb"] = scr[2], ["br"] = scr[3] },
                }));
                Write("settings.json", Json.Serialize(S));
                Write("names.json", Json.Serialize(Fmt.Known.ToDictionary(kv => kv.Key, kv => new[] { kv.Value.Name, kv.Value.Path })));
            }
        }

        void Write(string file, string text)
        {
            try
            {
                string path = P(file), tmp = path + ".tmp";
                File.WriteAllText(tmp, text);
                if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            }
            catch (Exception ex) { Log(ex.ToString()); }
        }

        public static void Log(string msg)
        {
            try
            {
                string f = Path.Combine(Dir, "meter.log");
                if (File.Exists(f) && new FileInfo(f).Length > 512 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("s") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }

        public void Dispose() { timer?.Dispose(); Save(); sampler.Dispose(); }
    }

    /* ───────────────────────── القراءة من الجهاز ───────────────────────── */

    sealed class Sample
    {
        public double T; public double? CpuPwh, CpuMw, CpuUtil, DischargeMw, ChargeMw, BatteryPct, Brightness;
        public bool? Online; public bool Charging, HasBattery; public double GpuW, GpuUtil;
        public Dictionary<int, double> GpuByPid;
    }

    sealed class Sampler : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_BATTERY_STATE
        {
            public byte AcOnLine, BatteryPresent, Charging, Discharging, S1, S2, S3, Tag;
            public uint MaxCapacity, RemainingCapacity; public int Rate; public uint EstimatedTime, Alert1, Alert2;
        }
        [DllImport("powrprof.dll")] static extern uint CallNtPowerInformation(int level, IntPtr inBuf, uint inLen, out SYSTEM_BATTERY_STATE outBuf, uint outLen);

        readonly PerformanceCounter util, energy, power;
        readonly bool rapl;
        readonly ManagementObjectSearcher battQ, brightQ;
        long pi, pk, pu; int n; double? bright;
        readonly Gpu gpu = new Gpu();
        readonly GpuEngines engines = new GpuEngines();
        bool native = true;

        public Sampler()
        {
            try { util = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", true); util.NextValue(); } catch { util = null; }
            try
            {
                energy = new PerformanceCounter("Energy Meter", "Energy", "rapl_package0_pkg", true);
                power = new PerformanceCounter("Energy Meter", "Power", "rapl_package0_pkg", true);
                rapl = energy.RawValue > 0; if (rapl) power.NextValue();
            }
            catch { rapl = false; }
            battQ = new ManagementObjectSearcher(new ManagementScope(@"root\wmi"), new ObjectQuery("SELECT PowerOnline, Charging, DischargeRate, ChargeRate FROM BatteryStatus"));
            brightQ = new ManagementObjectSearcher(new ManagementScope(@"root\wmi"), new ObjectQuery("SELECT CurrentBrightness, Active FROM WmiMonitorBrightness"));
            GetSystemTimes(out pi, out pk, out pu);
        }

        double? SysUtil()
        {
            if (!GetSystemTimes(out var i, out var k, out var u)) return null;
            long di = i - pi, tot = (k - pk) + (u - pu); pi = i; pk = k; pu = u;
            return tot > 0 ? Math.Max(0, Math.Min(100, (tot - di) * 100.0 / tot)) : (double?)null;
        }

        public Sample Read()
        {
            var s = new Sample { T = Engine.Now() };
            if (rapl) { try { s.CpuPwh = energy.RawValue; s.CpuMw = power.NextValue(); } catch { } }
            double? sys = SysUtil();
            try { s.CpuUtil = util != null ? Math.Min(100, util.NextValue()) : sys; } catch { s.CpuUtil = sys; }

            GetSystemPowerStatus(out var ps);
            s.HasBattery = ps.BatteryFlag != 128 && ps.BatteryFlag != 255;
            if (ps.BatteryLifePercent <= 100) s.BatteryPct = ps.BatteryLifePercent;
            // البطارية: من ويندوز مباشرة (أسرع وأخف)، وإذا ما زبط من WMI
            if (s.HasBattery && native)
            {
                try
                {
                    if (CallNtPowerInformation(5, IntPtr.Zero, 0, out var st, (uint)Marshal.SizeOf(typeof(SYSTEM_BATTERY_STATE))) == 0 && st.BatteryPresent != 0)
                    {
                        s.Online = st.AcOnLine != 0; s.Charging = st.Charging != 0;
                        if (st.Rate != int.MinValue) { if (st.Rate < 0) s.DischargeMw = -st.Rate; else if (st.Rate > 0) s.ChargeMw = st.Rate; }
                    }
                    else native = false;
                }
                catch { native = false; }
            }
            if (s.HasBattery && !native)
            {
                try
                {
                    foreach (ManagementObject o in battQ.Get())
                        using (o)
                        {
                            s.Online = (bool)o["PowerOnline"]; s.Charging = (bool)o["Charging"];
                            s.DischargeMw = Convert.ToDouble(o["DischargeRate"]); s.ChargeMw = Convert.ToDouble(o["ChargeRate"]);
                            break;
                        }
                }
                catch { }
            }
            if (ps.ACLineStatus == 1) s.Online = true; else if (ps.ACLineStatus == 0) s.Online = false;
            else if (!s.HasBattery) s.Online = true;

            if (n++ % 5 == 0)
            {
                try
                {
                    bright = null;
                    foreach (ManagementObject o in brightQ.Get()) using (o) if ((bool)o["Active"]) { bright = Convert.ToDouble(o["CurrentBrightness"]); break; }
                }
                catch { bright = null; }
            }
            s.Brightness = bright;
            s.GpuW = gpu.Read();
            s.GpuByPid = engines.Read(out s.GpuUtil);
            return s;
        }

        public void Dispose() { util?.Dispose(); energy?.Dispose(); power?.Dispose(); battQ.Dispose(); brightQ.Dispose(); engines.Dispose(); }
    }

    /* كرت NVIDIA: إذا نايم سحبه صفر وما منسأله (السؤال بيصحّيه). وإذا صاحي وفاضي منسأله كل 10 ثواني بس */
    sealed class Gpu
    {
        [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid fmtid; public uint pid; }
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint dev, string id, uint flags);
        [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_PropertyW(uint dev, ref DEVPROPKEY key, out uint type, byte[] buf, ref uint size, uint flags);

        readonly string smi, device;
        double last; double lastUtil; DateTime at = DateTime.MinValue;

        public Gpu()
        {
            try
            {
                using (var q = new ManagementObjectSearcher("SELECT PNPDeviceID FROM Win32_VideoController WHERE Name LIKE '%NVIDIA%'"))
                    foreach (ManagementObject o in q.Get()) using (o) { device = o["PNPDeviceID"] as string; break; }
            }
            catch { }
            if (device == null) return;
            foreach (var p in new[] { Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"), @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe" })
                if (File.Exists(p)) { smi = p; break; }
        }

        int State()
        {
            if (CM_Locate_DevNodeW(out var dev, device, 0) != 0) return 0;
            var k = new DEVPROPKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 32 };
            var buf = new byte[64]; uint size = 64;
            if (CM_Get_DevNode_PropertyW(dev, ref k, out _, buf, ref size, 0) != 0 || size < 8) return 0;
            return BitConverter.ToInt32(buf, 4);
        }

        public double Read()
        {
            if (device == null || smi == null) return 0;
            try
            {
                if (State() >= 2) { last = 0; return 0; }
                if (lastUtil <= 0 && (DateTime.Now - at).TotalSeconds < 10) return last;
                var psi = new ProcessStartInfo(smi, "--query-gpu=power.draw,utilization.gpu --format=csv,noheader,nounits")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    var parts = p.StandardOutput.ReadLine()?.Split(',');
                    p.WaitForExit(2000);
                    if (parts != null && parts.Length >= 2)
                    {
                        last = double.Parse(parts[0].Trim(), CultureInfo.InvariantCulture);
                        lastUtil = double.Parse(parts[1].Trim(), CultureInfo.InvariantCulture);
                        at = DateTime.Now;
                    }
                }
            }
            catch { }
            return last;
        }
    }

    /* استخدام كرت الشاشة لكل برنامج: نفس عدّادات مدير المهام (GPU Engine) */
    sealed class GpuEngines : IDisposable
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string src, IntPtr user, out IntPtr q);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr q, string path, IntPtr user, out IntPtr c);
        [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr q);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArrayW(IntPtr c, uint fmt, ref uint size, out uint count, IntPtr buf);
        [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr q);
        const uint FmtDouble = 0x200, FmtNoCap = 0x8000, MoreData = 0x800007D2;
        IntPtr q, c; bool ok;

        public GpuEngines()
        {
            try { ok = PdhOpenQueryW(null, IntPtr.Zero, out q) == 0 && PdhAddEnglishCounterW(q, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out c) == 0 && PdhCollectQueryData(q) == 0; }
            catch { ok = false; }
        }

        // كل برنامج: أعلى محرّك عنده (زي مدير المهام). المجموع: أكثر محرّك مشغول
        public Dictionary<int, double> Read(out double total)
        {
            total = 0; var r = new Dictionary<int, double>();
            if (!ok) return r;
            IntPtr buf = IntPtr.Zero;
            try
            {
                if (PdhCollectQueryData(q) != 0) return r;
                uint size = 0;
                if (PdhGetFormattedCounterArrayW(c, FmtDouble | FmtNoCap, ref size, out uint n, IntPtr.Zero) != MoreData || size == 0) return r;
                buf = Marshal.AllocHGlobal((int)size);
                if (PdhGetFormattedCounterArrayW(c, FmtDouble | FmtNoCap, ref size, out n, buf) != 0) return r;
                var perEngine = new Dictionary<string, double>();
                for (int i = 0; i < n; i++)
                {
                    IntPtr item = buf + i * 24;                           // {اسم, الحالة, القيمة}
                    if (Marshal.ReadInt32(item, 8) != 0) continue;
                    double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                    if (!(v > 0.05)) continue;
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                    int a = name.IndexOf("pid_", StringComparison.Ordinal), b = a < 0 ? -1 : name.IndexOf('_', a + 4);
                    if (b < 0 || !int.TryParse(name.Substring(a + 4, b - a - 4), out int pid) || pid <= 4) continue;
                    int l = name.IndexOf("luid_", StringComparison.Ordinal);
                    string eng = l < 0 ? name : name.Substring(l);
                    r.TryGetValue(pid, out var pv); r[pid] = Math.Max(pv, v);
                    perEngine.TryGetValue(eng, out var ev); perEngine[eng] = ev + v;
                }
                total = perEngine.Count > 0 ? Math.Min(100, perEngine.Values.Max()) : 0;
            }
            catch { }
            finally { if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf); }
            return r;
        }

        public void Dispose() { if (q != IntPtr.Zero) PdhCloseQuery(q); }
    }

    /* ───────────────────────── توزيع الاستهلاك على البرامج (تقدير) ─────────────────────────
       طاقة المعالج فوق "القاع" (أقل سحب معتاد) تتوزّع على البرامج حسب حصة كل واحد من وقت المعالج. */
    sealed class Attributor
    {
        const uint QueryLimited = 0x1000;
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long c, out long e, out long k, out long u);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, System.Text.StringBuilder s, ref int size);

        Dictionary<int, KeyValuePair<string, long>> prev;
        readonly Queue<double> hist = new Queue<double>();

        static Dictionary<int, KeyValuePair<string, long>> Snapshot()
        {
            var r = new Dictionary<int, KeyValuePair<string, long>>();
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                using (p)
                {
                    if (p.Id <= 4) continue;
                    var h = OpenProcess(QueryLimited, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        if (GetProcessTimes(h, out _, out _, out var k, out var u)) r[p.Id] = new KeyValuePair<string, long>(p.ProcessName, k + u);
                        if (!Fmt.Known.ContainsKey(p.ProcessName)) Learn(p.ProcessName, h);
                    }
                    finally { CloseHandle(h); }
                }
            }
            return r;
        }

        // اسم البرنامج الحقيقي من ملفه (FileDescription)، ومساره للأيقونة
        static void Learn(string exe, IntPtr h)
        {
            string path = null, name = null;
            try { var sb = new System.Text.StringBuilder(1024); int n = sb.Capacity; if (QueryFullProcessImageNameW(h, 0, sb, ref n)) path = sb.ToString(); } catch { }
            if (path != null)
                try
                {
                    var v = FileVersionInfo.GetVersionInfo(path);
                    name = Clean(v.FileDescription);
                    if (name == null || name.Length > 32) name = Clean(v.ProductName) ?? name;
                }
                catch { }
            Fmt.Known[exe] = new AppInfo { Name = name, Path = path };
        }

        static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            foreach (var junk in new[] { " (64-bit)", " (32-bit)", " 64-bit", " x64", " Application", " executable" })
                if (s.EndsWith(junk, StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - junk.Length).Trim();
            return s.Length == 0 ? null : s;
        }

        double Floor()
        {
            if (hist.Count == 0) return 0;
            var s = hist.OrderBy(x => x).ToList();
            return hist.Count < 30 ? s[0] : s[s.Count / 10];
        }

        public void Step(Engine e, Interval info)
        {
            var snap = Snapshot();
            double cpuOnly = Math.Max(0, info.CpuW - info.IgpuW);
            hist.Enqueue(cpuOnly); if (hist.Count > 300) hist.Dequeue();
            var last = prev; prev = snap;
            if (last == null) return;
            var deltas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in snap)
                if (last.TryGetValue(kv.Key, out var p) && p.Key == kv.Value.Key && kv.Value.Value > p.Value)
                {
                    deltas.TryGetValue(kv.Value.Key, out var d); deltas[kv.Value.Key] = d + (kv.Value.Value - p.Value) / 1e7;
                }
            var when = Engine.Local(info.T1);
            // المعالج: الطاقة فوق القاع حسب وقت المعالج لكل برنامج
            double total = deltas.Values.Sum(), dyn = Math.Max(0, cpuOnly - Floor()) * info.Dt / 3600;
            if (total > 0 && dyn > 0) lock (e.Gate) foreach (var kv in deltas) e.AddApp(when, kv.Key, dyn * kv.Value / total);
            // كرت الشاشة: طاقته حسب استخدام كل برنامج إله
            double gpuWh = (info.IgpuW + info.GpuW) * info.Dt / 3600;
            if (gpuWh > 0 && info.GpuByPid != null && info.GpuByPid.Count > 0)
            {
                var g = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in info.GpuByPid)
                    if (snap.TryGetValue(kv.Key, out var pr)) { g.TryGetValue(pr.Key, out var v); g[pr.Key] = v + kv.Value; }
                double gt = g.Values.Sum();
                if (gt > 0) lock (e.Gate) foreach (var kv in g) e.AddApp(when, kv.Key, gpuWh * kv.Value / gt);
            }
        }
    }
}
