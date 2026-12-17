using System;
using System.Management;
using System.Runtime.InteropServices;

namespace PowerMeter
{
    /* ───────────────────────── وضع التوفير: إضاءة أقل + «توفير الطاقة» تبع ويندوز، وبيرجّع كل إشي زي ما كان ───────────────────────── */
    static class Saver
    {
        [DllImport("powrprof.dll")] static extern uint PowerGetEffectiveOverlayScheme(out Guid g);
        [DllImport("powrprof.dll")] static extern uint PowerSetActiveOverlayScheme(ref Guid g);
        static readonly Guid Efficient = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
        static int Target(int b) => Math.Max(10, (int)Math.Round(b * 0.6));      // 40% أقل من الحالية

        public static bool Set(Engine e, bool on)
        {
            var s = e.S; bool any = false;
            if (on)
            {
                try
                {
                    s.SaverPrevOverlay = PowerGetEffectiveOverlayScheme(out var cur) == 0 ? cur.ToString() : null;
                    var g = Efficient; any |= PowerSetActiveOverlayScheme(ref g) == 0;
                }
                catch (Exception ex) { Engine.Log("saver overlay: " + ex.Message); }
                int b = GetBright();
                s.SaverPrevBright = -1;
                if (b > 12 && SetBright(Target(b))) { s.SaverPrevBright = b; any = true; }
                if (!any) return false;
            }
            else
            {
                try
                {
                    if (Guid.TryParse(s.SaverPrevOverlay ?? "", out var g)) PowerSetActiveOverlayScheme(ref g);
                }
                catch { }
                // الإضاءة بترجع بس إذا ما غيّرتها إنت بعد التوفير
                if (s.SaverPrevBright >= 0 && Math.Abs(GetBright() - Target(s.SaverPrevBright)) <= 2) SetBright(s.SaverPrevBright);
                s.SaverPrevBright = -1; s.SaverPrevOverlay = null;
            }
            s.SaverOn = on;
            e.SaveSettings();
            return true;
        }

        static int GetBright()
        {
            try
            {
                using (var q = new ManagementObjectSearcher(new ManagementScope(@"root\wmi"), new ObjectQuery("SELECT CurrentBrightness, Active FROM WmiMonitorBrightness")))
                    foreach (ManagementObject o in q.Get()) using (o) if ((bool)o["Active"]) return Convert.ToInt32(o["CurrentBrightness"]);
            }
            catch { }
            return -1;
        }

        static bool SetBright(int v)
        {
            try
            {
                using (var q = new ManagementObjectSearcher(new ManagementScope(@"root\wmi"), new ObjectQuery("SELECT * FROM WmiMonitorBrightnessMethods")))
                    foreach (ManagementObject o in q.Get())
                        using (o) { o.InvokeMethod("WmiSetBrightness", new object[] { (uint)0, (byte)v }); return true; }
            }
            catch (Exception ex) { Engine.Log("saver brightness: " + ex.Message); }
            return false;
        }
    }
}
