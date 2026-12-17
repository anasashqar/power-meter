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
        public const int Bright = 40;

        public static bool Set(Engine e, bool on)
        {
            var s = e.S; bool any = false;
            if (on)
            {
                try
                {
                    if (PowerGetEffectiveOverlayScheme(out var cur) == 0 && cur != Efficient) s.SaverPrevOverlay = cur.ToString();
                    var g = Efficient; any |= PowerSetActiveOverlayScheme(ref g) == 0;
                }
                catch (Exception ex) { Engine.Log("saver overlay: " + ex.Message); }
                int b = GetBright();
                if (b > Bright && SetBright(Bright)) { s.SaverPrevBright = b; any = true; }
                else if (b >= 0) { s.SaverPrevBright = -1; any = true; }
                if (!any) return false;
            }
            else
            {
                try
                {
                    var g = Guid.TryParse(s.SaverPrevOverlay ?? "", out var p) ? p : Guid.Empty;
                    PowerSetActiveOverlayScheme(ref g);
                }
                catch { }
                // الإضاءة بترجع بس إذا ما غيّرتها إنت بعد التوفير
                if (s.SaverPrevBright >= 0 && Math.Abs(GetBright() - Bright) <= 2) SetBright(s.SaverPrevBright);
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
