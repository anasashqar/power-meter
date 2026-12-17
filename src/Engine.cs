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
        // متقدّم (من الملف بس)
        public double OtherWatts = 14, ChargerEff = 0.90, ChargerWatts = 65, CpuIdleWatts = 4, CpuMaxWatts = 28;
        public bool Initialized;
    }

    public sealed class DayRow { public DateTime Date; public double Wh, AvgW; }

    public sealed class Summary
    {
        public double TodayWh, TodayAvgW, TodayPeak, MonthWh;
        public List<DayRow> Days = new List<DayRow>();
        public double? ForecastWh; public int FullDays;
        public List<KeyValuePair<string, double>> AppsToday = new List<KeyValuePair<string, double>>();
    }

    sealed class Interval { public double T0, T1, Dt, TotalWh, CpuW, GpuW; }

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
            double cpuW = cpuWh * 3600 / dt;
            double gpuAvg = gpu0 != null ? (gpu0.Value + gpuW) / 2 : gpuW, gpuWh = gpuAvg * dt / 3600;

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
                    TotalW = batW; CpuW = cpuW; GpuW = gpuAvg; OtherW = Math.Max(0, batW - cpuW - gpuAvg); ChargeW = 0;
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
                SplitAdd(t0.Value, now, totalWh, cpuWh, gpuWh, otherWh, chgWh, totalW);
                TotalW = totalW; CpuW = cpuW; GpuW = gpuAvg; OtherW = otherWh * 3600 / dt; ChargeW = chgWh * 3600 / dt;
                Mode = "plugged"; CpuSource = source;
                Push(new Pt(now, totalW, false));
                info = new Interval { T0 = t0.Value, T1 = now, Dt = dt, TotalWh = totalWh, CpuW = cpuW, GpuW = gpuAvg };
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
                if (day == dk) { r.TodayWh += h.Wh; tSec += h.Sec; r.TodayPeak = Math.Max(r.TodayPeak, h.Peak); }
                if (kv.Key.StartsWith(mk, StringComparison.Ordinal)) r.MonthWh += h.Wh;
            }
            r.TodayAvgW = tSec > 0 ? r.TodayWh * 3600 / tSec : 0;
            for (int i = 13; i >= 0; i--)
            {
                var d = today.AddDays(-i); string k = DayKey(d);
                dayWh.TryGetValue(k, out var w); daySec.TryGetValue(k, out var sc);
                r.Days.Add(new DayRow { Date = d, Wh = w, AvgW = sc > 0 ? w * 3600 / sc : 0 });
            }
            // توقّع الشهر: متوسط آخر 7 أيام كاملة (بدون اليوم)، ويحتاج 3 أيام على الأقل
            var full = r.Days.Skip(6).Take(7).Where(x => x.Wh > 0).Select(x => x.Wh).ToList();
            r.FullDays = full.Count;
            if (full.Count >= 3)
            {
                double avg = full.Average(); int dim = DateTime.DaysInMonth(today.Year, today.Month);
                r.ForecastWh = (r.MonthWh - r.TodayWh) + Math.Max(r.TodayWh, avg) + avg * (dim - today.Day);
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

        public void SaveSettings() { lock (Gate) Write("settings.json", Json.Serialize(S)); }

        public void Save()
        {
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
        public bool? Online; public bool Charging, HasBattery; public double GpuW;
    }

    sealed class Sampler : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        readonly PerformanceCounter util, energy, power;
        readonly bool rapl;
        readonly ManagementObjectSearcher battQ, brightQ;
        long pi, pk, pu; int n; double? bright;
        readonly Gpu gpu = new Gpu();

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
            if (s.HasBattery)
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
            return s;
        }

        public void Dispose() { util?.Dispose(); energy?.Dispose(); power?.Dispose(); battQ.Dispose(); brightQ.Dispose(); }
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

    /* ───────────────────────── توزيع الاستهلاك على البرامج (تقدير) ─────────────────────────
       طاقة المعالج فوق "القاع" (أقل سحب معتاد) تتوزّع على البرامج حسب حصة كل واحد من وقت المعالج. */
    sealed class Attributor
    {
        const uint QueryLimited = 0x1000;
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long c, out long e, out long k, out long u);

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
                    try { if (GetProcessTimes(h, out _, out _, out var k, out var u)) r[p.Id] = new KeyValuePair<string, long>(p.ProcessName, k + u); }
                    finally { CloseHandle(h); }
                }
            }
            return r;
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
            hist.Enqueue(info.CpuW); if (hist.Count > 300) hist.Dequeue();
            var last = prev; prev = snap;
            if (last == null) return;
            var deltas = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in snap)
                if (last.TryGetValue(kv.Key, out var p) && p.Key == kv.Value.Key && kv.Value.Value > p.Value)
                {
                    deltas.TryGetValue(kv.Value.Key, out var d); deltas[kv.Value.Key] = d + (kv.Value.Value - p.Value) / 1e7;
                }
            double total = deltas.Values.Sum(), dyn = Math.Max(0, info.CpuW - Floor()) * info.Dt / 3600;
            if (total <= 0 || dyn <= 0) return;
            var when = Engine.Local(info.T1);
            lock (e.Gate) foreach (var kv in deltas) e.AddApp(when, kv.Key, dyn * kv.Value / total);
        }
    }
}
