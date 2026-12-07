// HECATE dock audio switch
// Switches the Windows default playback device when the headset is picked up from / placed on its base.
//
// The dock pushes status frames on an HID control interface; it never reports "headset is on the base"
// through normal audio APIs, so the audio endpoint stays present forever and Windows never auto-switches.
//
// Everything machine specific is discovered at runtime:
//   - HID control interface : registry DeviceClasses\{HID}\..., filtered by VID/PID/interface string
//   - audio endpoint        : MMDevices\Audio\Render\..., filtered by the device description prefix
//
// Build: see build.ps1 (uses the C# compiler that ships with Windows, no SDK required).

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

public static class Program
{
    // ---- defaults, may be overridden by config.ini next to the exe ----
    static string CfgVid   = "35BB";
    static string CfgPid   = "A228";
    static string CfgDesc  = "HECATE";
    static string CfgIface = "MI_04&Col03";

    const string HidClassKey = @"SYSTEM\CurrentControlSet\Control\DeviceClasses\{4d1e55b2-f16f-11cf-88cb-001111000030}";
    const string RenderKey   = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";
    const string CaptureKey  = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Capture";
    // capture endpoints are addressed with a different prefix than render endpoints:
    //   render  {0.0.0.00000000}.{guid}   capture {0.0.1.00000000}.{guid}
    const string CaptureIdPrefix = "{0.0.1.00000000}.";
    const string DescPropId  = "{b3f8fa53-0004-438e-9003-51a46e139bfc},6";

    static string Dir = "";
    static string LogPath = "", StatePath = "", PrevPath = "", MicPrevPath = "", OverridePath = "", OutPath = "";

    static string hidPath = "";
    static string hsId = "";      // {0.0.0.00000000}.{guid}
    static string hsGuid = "";    // {guid}
    static string micId = "";     // the headset microphone, same discovery rule as the speakers
    static string micGuid = "";

    const int IdleReopenSec   = 120;   // reopen the handle if nothing arrives for this long (covers a stale handle opened during logon)
    const int DriverCheckSec  = 15;
    const int ConfirmReads    = 2;    // a state must be read twice in a row before it is applied
    const int EnforceEverySec = 5;    // idempotent correction at most this often (ApplyState handles changes)

    static DateTime lastFrameUtc = DateTime.UtcNow;
    static DateTime lastDriverCheck = DateTime.MinValue;
    static bool driverRunning = false;
    static string pendingState = "";
    static int pendingCount = 0;
    static DateTime lastEnforceUtc = DateTime.MinValue;

    static string applied = "";
    static string curState = "";
    static string lastHex = "";
    static string prevDefault = "";
    static string prevMic = "";

    // ------------------------------------------------------------------ lifecycle

    public static void Main(string[] args)
    {
        // When the code is hosted by PowerShell (Add-Type) the assembly has no on-disk location,
        // so the launcher passes the working directory in G5DOCK_HOME.
        Dir = Environment.GetEnvironmentVariable("G5DOCK_HOME");
        if (string.IsNullOrEmpty(Dir))
        {
            try { Dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location); } catch { }
            if (string.IsNullOrEmpty(Dir)) Dir = Directory.GetCurrentDirectory();
        }
        LogPath      = Path.Combine(Dir, "g5-switch.log");
        StatePath    = Path.Combine(Dir, "last-state.txt");
        PrevPath     = Path.Combine(Dir, "last-default.txt");
        MicPrevPath  = Path.Combine(Dir, "last-mic.txt");
        OverridePath = Path.Combine(Dir, "override.txt");
        OutPath      = Path.Combine(Dir, "probe.txt");

        LoadConfig();
        try { if (File.Exists(PrevPath)) prevDefault = File.ReadAllText(PrevPath).Trim(); } catch { }
        try { if (File.Exists(MicPrevPath)) prevMic = File.ReadAllText(MicPrevPath).Trim(); } catch { }

        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";

        if (mode == "--probe" || mode == "probe")   { Probe(); return; }
        if (mode == "--capture" || mode == "capture")
        {
            int secs = 60;
            if (args.Length > 1) { int.TryParse(args[1], out secs); if (secs <= 0) secs = 60; }
            Capture(secs);
            return;
        }
        if (mode == "headset"  || mode == "--headset")  { Manual("inuse");  return; }
        if (mode == "external" || mode == "--external") { Manual("docked"); return; }

        bool created;
        using (var mutex = new Mutex(true, "HECATE_DockAudioSwitch", out created))
        {
            if (!created) return;
            Run();
        }
    }

    static void LoadConfig()
    {
        string cfg = Path.Combine(Dir, "config.ini");
        if (!File.Exists(cfg)) return;
        try
        {
            foreach (string raw in File.ReadAllLines(cfg))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                if (v.Length == 0) continue;
                switch (k)
                {
                    case "vid":   CfgVid = v; break;
                    case "pid":   CfgPid = v; break;
                    case "desc":  CfgDesc = v; break;
                    case "iface": CfgIface = v; break;
                }
            }
        }
        catch { }
    }

    // ------------------------------------------------------------------ discovery

    static void Resolve()
    {
        if (hidPath.Length == 0) hidPath = FindHidPath() ?? "";
        if (hsId.Length == 0)
        {
            string g;
            string id = FindEndpoint(out g);
            if (id != null) { hsId = id; hsGuid = g; }
        }
        if (micId.Length == 0)
        {
            string g;
            string id = FindCaptureEndpoint(out g);
            if (id != null) { micId = id; micGuid = g; }
        }
    }

    static string FindHidPath()
    {
        try
        {
            string wantVid = "vid_" + CfgVid.ToLowerInvariant();
            string wantPid = "pid_" + CfgPid.ToLowerInvariant();
            string wantIf = CfgIface.ToLowerInvariant();

            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var k = baseKey.OpenSubKey(HidClassKey))
            {
                if (k == null) return null;
                foreach (string name in k.GetSubKeyNames())
                {
                    string low = name.ToLowerInvariant();
                    if (!low.Contains(wantVid)) continue;
                    if (!low.Contains(wantPid)) continue;
                    if (wantIf.Length > 0 && !low.Contains(wantIf)) continue;
                    // key names look like: ##?#HID#VID_35BB&PID_A228&MI_04&Col03#7&...&0002#{guid}
                    // the real device path is the same string with "\\?\" instead of the leading "##?#"
                    if (!name.StartsWith("##?#")) continue;
                    return "\\\\?\\" + name.Substring(4);
                }
            }
        }
        catch { }
        return null;
    }

    static string FindEndpoint(out string guid)
    {
        guid = null;
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var root = baseKey.OpenSubKey(RenderKey))
            {
                if (root == null) return null;
                foreach (string sub in root.GetSubKeyNames())
                {
                    using (var props = root.OpenSubKey(sub + "\\Properties"))
                    {
                        if (props == null) continue;
                        object v = props.GetValue(DescPropId);
                        string desc = v as string;
                        if (desc == null) continue;
                        if (!desc.StartsWith(CfgDesc, StringComparison.OrdinalIgnoreCase)) continue;
                        guid = sub;
                        return CaptureIdPrefix + sub;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    static int HsDeviceState()
    {
        if (hsGuid == null || hsGuid.Length == 0) return -1;
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var k = baseKey.OpenSubKey(RenderKey + "\\" + hsGuid))
            {
                if (k == null) return -1;
                object v = k.GetValue("DeviceState");
                return v == null ? -1 : Convert.ToInt32(v);
            }
        }
        catch { return -1; }
    }

    static bool IsActiveRender(string id)
    {
        string guid = GuidOfId(id);
        if (guid == null) return false;
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var k = baseKey.OpenSubKey(RenderKey + "\\" + guid))
            {
                if (k == null) return false;
                object v = k.GetValue("DeviceState");
                return v != null && Convert.ToInt32(v) == 1;
            }
        }
        catch { return false; }
    }

    static string FirstOtherActive()
    {
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var root = baseKey.OpenSubKey(RenderKey))
            {
                if (root == null) return null;
                foreach (string sub in root.GetSubKeyNames())
                {
                    if (sub == hsGuid) continue;
                    using (var k = root.OpenSubKey(sub))
                    {
                        if (k == null) continue;
                        object v = k.GetValue("DeviceState");
                        if (v == null || Convert.ToInt32(v) != 1) continue;
                        return "{0.0.0.00000000}." + sub;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    // ------------------------------------------------------------------ daemon

    static void Run()
    {
        Log("=== start pid=" + System.Diagnostics.Process.GetCurrentProcess().Id + " ===");
        Thread.Sleep(5000);   // let the dock finish enumerating after logon
        Resolve();
        if (hidPath.Length == 0) Log("warn: dock HID interface not found yet");
        if (hsId.Length == 0) Log("warn: headset audio endpoint not found yet");
        if (micId.Length == 0) Log("warn: headset microphone not found yet");

        try { if (File.Exists(StatePath)) applied = File.ReadAllText(StatePath).Trim(); } catch { }
        if (applied == "docked" || applied == "inuse")
        {
            Log("startup: applying last known state '" + applied + "'");
            ApplyState(applied, false);
        }

        IntPtr h = new IntPtr(-1), ev = IntPtr.Zero, evW = IntPtr.Zero;
        byte[] buf = new byte[256];
        DateTime lastResolve = DateTime.UtcNow;

        while (true)
        {
            try
            {
                if ((DateTime.UtcNow - lastResolve).TotalSeconds > 30)
                {
                    lastResolve = DateTime.UtcNow;
                    if (hidPath.Length == 0) hidPath = FindHidPath() ?? "";
                    if (hsId.Length == 0) { string g; string id = FindEndpoint(out g); if (id != null) { hsId = id; hsGuid = g; } }
                }

                if (hidPath.Length == 0) { Thread.Sleep(2000); continue; }

                if (h == IntPtr.Zero || h == new IntPtr(-1))
                {
                    h = OpenHid(hidPath);
                    if (h == new IntPtr(-1)) { Thread.Sleep(2000); continue; }
                    ev = CreateEvent(IntPtr.Zero, true, false, null);
                    evW = CreateEvent(IntPtr.Zero, true, false, null);
                    lastFrameUtc = DateTime.UtcNow;
                    Log("hid: listening " + hidPath);
                }

                // watchdog: a handle opened while the dock was still coming up can end up deaf forever
                if (h != new IntPtr(-1) && (DateTime.UtcNow - lastFrameUtc).TotalSeconds > IdleReopenSec)
                {
                    Log("hid: no answer for " + IdleReopenSec + "s, reopening handle");
                    CloseHandle(h); CloseHandle(ev); CloseHandle(evW);
                    h = new IntPtr(-1); ev = IntPtr.Zero; evW = IntPtr.Zero;
                    lastFrameUtc = DateTime.UtcNow;
                    Thread.Sleep(500);
                    continue;
                }

                // the vendor app and this tool compete for the same HID input queue: whichever reads first wins
                if ((DateTime.UtcNow - lastDriverCheck).TotalSeconds > DriverCheckSec)
                {
                    lastDriverCheck = DateTime.UtcNow;
                    bool running = false;
                    try { running = System.Diagnostics.Process.GetProcessesByName("HECATE").Length > 0; } catch { }
                    if (running != driverRunning)
                    {
                        driverRunning = running;
                        if (running) Log("warn: Edifier driver (HECATE.exe) is running - it consumes the dock HID reports, auto-switch is inactive until it is closed");
                        else Log("info: Edifier driver closed - listening should resume");
                    }
                }

                byte[] f = Query(h, ev, evW, buf, 1200);
                if (f == null)
                {
                    lastFrameUtc = DateTime.UtcNow;
                    if (LastWriteState == 1)
                    {
                        // the write never came back: the control channel is stuck, only a new handle helps
                        Log("hid: query blocked, reopening handle");
                        CloseHandle(h); CloseHandle(ev); CloseHandle(evW);
                        h = new IntPtr(-1); ev = IntPtr.Zero; evW = IntPtr.Zero;
                        Thread.Sleep(500);
                    }
                    Thread.Sleep(300);
                    continue;
                }
                if (f.Length >= 4)
                {
                    lastFrameUtc = DateTime.UtcNow;
                    string hex = Hex(f, Math.Min(f.Length, 14));
                    string st = Decode(f);
                    if (hex != lastHex)
                    {
                        lastHex = hex;
                        Log("frame: cmd=0x" + f[3].ToString("X2") + " [" + hex + "] -> " + (st ?? "ignored"));
                    }
                    if (st != null)
                    {
                        // require two consecutive identical reads: the dock occasionally emits a
                        // single transitional frame (for example 01 64 01 right after docking) and
                        // acting on it steals the audio device for a second
                        if (st == pendingState) pendingCount++;
                        else { pendingState = st; pendingCount = 1; }

                        if (pendingCount >= ConfirmReads && st != applied)
                        {
                            if (File.Exists(OverridePath))
                            {
                                try { File.Delete(OverridePath); Log("override cleared by dock event"); } catch { }
                            }
                            curState = st;
                            applied = st;
                            Log("state: " + st);
                            ApplyState(st, false);
                        }
                    }
                }

                string desired = curState;
                if (File.Exists(OverridePath))
                {
                    string ov = "";
                    try { ov = File.ReadAllText(OverridePath).Trim(); } catch { }
                    if (ov == "inuse" || ov == "docked") desired = ov;
                }
                if (desired.Length > 0 && hsId.Length > 0) Enforce(desired);
                Thread.Sleep(400);
            }
            catch (Exception ex)
            {
                Log("error: " + ex.Message);
                if (h != IntPtr.Zero && h != new IntPtr(-1)) CloseHandle(h);
                if (ev != IntPtr.Zero) CloseHandle(ev);
                if (evW != IntPtr.Zero) CloseHandle(evW);
                h = new IntPtr(-1); ev = IntPtr.Zero; evW = IntPtr.Zero;
                Thread.Sleep(2000);
            }
        }
    }

    // ------------------------------------------------------------------ decoding
    //
    // 0x0A frame, payload bytes 5..10:
    //     in use   : 01 64 00 01 01 09
    //     on base  : 00 00 00 00 00 00   (headset is powered down, no telemetry)
    //     reduced  : 00 64 01 00 00 00  = on base
    //                00 64 02 00 00 00  = in use
    // 0x03 frame, byte 4: EF = in use, 01 = on base
    //
    // The reduced record shows up while the headset sits on the base, before the dock has full
    // headset telemetry. The dock alternates between 00 64 01 and 00 64 02; both mean "on base",
    // and a real pickup is always announced with the detailed payloads. An earlier build mapped
    // 00 64 02 to "in use", which stole the audio device while the headset was docked and made the
    // speakers go silent.
    //
    // The dock answers a 0x0A output report with one status frame holding the real current state,
    // so the tool polls instead of waiting for pushes: pushes stop after a cold boot (the dongle's
    // report channel stays silent until the host asks), which made a passive listener go blind.

    static string Decode(byte[] f)
    {
        if (f.Length < 8) return null;
        if (f[0] != 0xD0 || f[1] != 0x35 || f[2] != 0xBB) return null;

        if (f[3] == 0x0A)
        {
            bool nz = false;
            for (int j = 5; j <= 10; j++) if (f[j] != 0) { nz = true; break; }
            if (!nz) return "docked";
            if (f[5] != 0) return "inuse";
            if (f[6] == 0x64)
            {
                // Reduced record while the headset sits on the base. The dock alternates between
                // 00 64 01 and 00 64 02 (a charging tick); neither means "in use" - a real pickup
                // always switches to the detailed payloads. Treating 00 64 02 as "in use" made the
                // tool grab the audio device while the headset was docked, so the speakers went
                // silent. Bias to "docked" on purpose: a wrong "docked" only means audio stays on
                // the speakers, a wrong "in use" means silence.
                return "docked";
            }
            return null;
        }
        if (f[3] == 0x03 && f.Length >= 6)
        {
            if (f[4] == 0xEF) return "inuse";
            if (f[4] == 0x01) return "docked";
            return null;
        }
        return null;
    }

    // ------------------------------------------------------------ capture endpoints

    static string FindCaptureEndpoint(out string guid)
    {
        guid = null;
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var root = baseKey.OpenSubKey(CaptureKey))
            {
                if (root == null) return null;
                foreach (string sub in root.GetSubKeyNames())
                {
                    using (var props = root.OpenSubKey(sub + "\\Properties"))
                    {
                        if (props == null) continue;
                        string desc = props.GetValue(DescPropId) as string;
                        if (desc == null || !desc.StartsWith(CfgDesc, StringComparison.OrdinalIgnoreCase)) continue;
                        guid = sub;
                        return CaptureIdPrefix + sub;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    static int CaptureStateByGuid(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return -1;
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var k = baseKey.OpenSubKey(CaptureKey + "\\" + guid))
            {
                if (k == null) return -1;
                object v = k.GetValue("DeviceState");
                return v == null ? -1 : Convert.ToInt32(v);
            }
        }
        catch { return -1; }
    }

    static int MicDeviceState()
    {
        return CaptureStateByGuid(micGuid);
    }

    static bool SameDevice(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        string ga = GuidOfId(a), gb = GuidOfId(b);
        return ga != null && gb != null && string.Equals(ga, gb, StringComparison.OrdinalIgnoreCase);
    }

    static string GuidOfId(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        int i = id.IndexOf("}.");
        return i < 0 ? null : id.Substring(i + 2);
    }

    static string FirstOtherActiveCapture()
    {
        // prefer whatever was the default microphone before the headset took over
        string pref = GuidOfId(prevMic);
        if (pref != null && pref != micGuid && CaptureStateByGuid(pref) == 1) return CaptureIdPrefix + pref;
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var root = baseKey.OpenSubKey(CaptureKey))
            {
                if (root == null) return null;
                foreach (string sub in root.GetSubKeyNames())
                {
                    if (sub == micGuid) continue;
                    if (CaptureStateByGuid(sub) != 1) continue;
                    return CaptureIdPrefix + sub;
                }
            }
        }
        catch { }
        return null;
    }

    static string DefaultMicId()
    {
        try
        {
            var en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorCom());
            IMMDevice dev;
            if (en.GetDefaultAudioEndpoint(1, 0, out dev) != 0 || dev == null) return null;
            string id;
            dev.GetId(out id);
            return id;
        }
        catch { return null; }
    }
    // ------------------------------------------------------------------ audio

    static void ApplyState(string st, bool manual)
    {
        if (hsId.Length == 0) { Log("audio: headset endpoint unknown"); return; }
        string tag = manual ? "[manual] " : "";

        if (st == "inuse")
        {
            // remember the device we are taking over from, BEFORE showing the headset: showing a
            // previously hidden endpoint can make Windows restore it as the default on its own,
            // which used to wipe the value we wanted to store
            string cur = DefaultId();
            if (cur != null && !SameDevice(cur, hsId))
            {
                prevDefault = cur;
                try { File.WriteAllText(PrevPath, cur, Encoding.ASCII); } catch { }
                Log(tag + "audio: remember external = " + cur);
            }
            int hr = Show(hsId);
            Thread.Sleep(250);
            SetDefault(hsId);
            Log(tag + "audio: HEADSET (Show hr=" + hr + ")");

            if (micId.Length > 0)
            {
                string curMic = DefaultMicId();
                if (curMic != null && curMic != micId)
                {
                    prevMic = curMic;
                    try { File.WriteAllText(MicPrevPath, curMic, Encoding.ASCII); } catch { }
                }
                Show(micId);
                Thread.Sleep(150);
                SetDefault(micId);
                Log(tag + "mic  : HEADSET");
            }
        }
        else
        {
            int hr = Hide(hsId);
            Thread.Sleep(250);
            string target = prevDefault;
            if (string.IsNullOrEmpty(target) || SameDevice(target, hsId) || !IsActiveRender(target)) target = FirstOtherActive();
            if (target != null) SetDefault(target);
            Log(tag + "audio: EXTERNAL (Hide hr=" + hr + " -> " + (target ?? "none") + ")");

            if (micId.Length > 0)
            {
                Hide(micId);
                Thread.Sleep(150);
                string micTarget = prevMic;
                if (string.IsNullOrEmpty(micTarget) || micTarget == micId) micTarget = FirstOtherActiveCapture();
                if (micTarget != null)
                {
                    SetDefault(micTarget);
                    prevMic = micTarget;
                    try { File.WriteAllText(MicPrevPath, micTarget, Encoding.ASCII); } catch { }
                }
                Log(tag + "mic  : LOCAL (" + (micTarget ?? "none") + ")");
            }
        }

        try { File.WriteAllText(StatePath, st, Encoding.ASCII); } catch { }
    }

    static void Enforce(string st)
    {
        // Throttle: if the OS refuses to apply a change (for example when the headset is docked and
        // a manual override asks for it anyway) the loop would otherwise retry every iteration and
        // flood the log. Real state changes go through ApplyState, so this delay costs nothing.
        if ((DateTime.UtcNow - lastEnforceUtc).TotalSeconds < EnforceEverySec) return;
        lastEnforceUtc = DateTime.UtcNow;

        int devState = HsDeviceState();
        string cur = DefaultId();

        if (st == "inuse")
        {
            if (devState != 1)
            {
                // read the current default first: showing the endpoint makes Windows restore it
                // as the default, after which the previous device is no longer visible here
                if (cur != null && !SameDevice(cur, hsId))
                {
                    prevDefault = cur;
                    try { File.WriteAllText(PrevPath, cur, Encoding.ASCII); } catch { }
                    Log("enforce: remember external = " + cur);
                }
                Show(hsId);
                Log("enforce: show headset");
                Thread.Sleep(200);
                cur = DefaultId();
            }
            if (!SameDevice(cur, hsId))
            {
                if (cur != null && !SameDevice(cur, hsId))
                {
                    prevDefault = cur;
                    try { File.WriteAllText(PrevPath, cur, Encoding.ASCII); } catch { }
                    Log("enforce: remember external = " + cur);
                }
                SetDefault(hsId);
                Log("enforce: default -> headset");
            }
        }
        else
        {
            if (devState == 1)
            {
                Hide(hsId);
                Log("enforce: hide headset");
                Thread.Sleep(200);
                cur = DefaultId();
            }
            if (cur == hsId)
            {
                string target = prevDefault;
                if (string.IsNullOrEmpty(target) || SameDevice(target, hsId) || !IsActiveRender(target)) target = FirstOtherActive();
                if (target != null) { SetDefault(target); Log("enforce: default -> external"); }
            }
        }

        // the microphone follows the same rule; without this a docked headset keeps the recording
        // device and the local microphone is never used
        if (micId.Length > 0)
        {
            int micState = MicDeviceState();
            string curMic = DefaultMicId();

            if (st == "inuse")
            {
                if (micState != 1) { Show(micId); Thread.Sleep(150); curMic = DefaultMicId(); }
                if (curMic != micId)
                {
                    if (curMic != null) { prevMic = curMic; try { File.WriteAllText(MicPrevPath, curMic, Encoding.ASCII); } catch { } }
                    SetDefault(micId);
                    Log("enforce: default mic -> headset");
                }
            }
            else
            {
                if (micState == 1) { Hide(micId); Thread.Sleep(150); curMic = DefaultMicId(); }
                if (curMic == micId || string.IsNullOrEmpty(curMic))
                {
                    string target = prevMic;
                    if (string.IsNullOrEmpty(target) || target == micId) target = FirstOtherActiveCapture();
                    if (target != null) { SetDefault(target); Log("enforce: default mic -> local"); }
                }
            }
        }
    }

    static void Manual(string st)
    {
        Resolve();
        Log("[manual] -> " + st);
        try { File.WriteAllText(OverridePath, st, Encoding.ASCII); } catch { }
        ApplyState(st, true);
    }

    // ------------------------------------------------------------------ diagnostic modes

    static void Say(string line)
    {
        try { Console.WriteLine(line); } catch { }
        try { File.AppendAllText(OutPath, line + "\r\n", Encoding.UTF8); } catch { }
    }

    static void Probe()
    {
        Resolve();
        Say("== HECATE dock audio switch probe ==");
        Say("time        : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        Say("config      : vid=" + CfgVid + " pid=" + CfgPid + " desc=" + CfgDesc + " iface=" + CfgIface);
        Say("hid path    : " + (hidPath.Length > 0 ? hidPath : "(not found)"));
        Say("endpoint id : " + (hsId.Length > 0 ? hsId : "(not found)"));
        Say("endpoint vis: " + HsDeviceState());
        Say("default id  : " + (DefaultId() ?? "(none)"));
        Say("mic id      : " + (micId.Length > 0 ? micId : "(not found)"));
        Say("mic vis     : " + MicDeviceState());
        Say("default mic : " + (DefaultMicId() ?? "(none)"));

        if (hidPath.Length > 0)
        {
            IntPtr h = OpenHid(hidPath);
            if (h == new IntPtr(-1)) Say("open        : failed err=" + Marshal.GetLastWin32Error());
            else
            {
                IntPtr ev = CreateEvent(IntPtr.Zero, true, false, null);
                byte[] buf = new byte[256];
                Say("listening   : 3 seconds for pushed frames...");
                DateTime end = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < end)
                {
                    byte[] f = ReadOnce(h, ev, buf, 500);
                    if (f == null || f.Length < 4) continue;
                    Say("frame       : cmd=0x" + f[3].ToString("X2") + " [" + Hex(f, Math.Min(f.Length, 14)) + "] -> " + (Decode(f) ?? "ignored"));
                }
                CloseHandle(ev);
                CloseHandle(h);
            }
        }
        Say("");
        Say("output also written to: " + OutPath);
    }

    static void Capture(int seconds)
    {
        Resolve();
        string file = Path.Combine(Dir, "capture.log");
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("# capture started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("# hid path: " + hidPath);
        if (hidPath.Length == 0) { File.AppendAllText(file, sb.ToString(), Encoding.UTF8); Say("hid not found"); return; }

        IntPtr h = OpenHid(hidPath);
        if (h == new IntPtr(-1)) { Say("open failed"); return; }
        IntPtr ev = CreateEvent(IntPtr.Zero, true, false, null);
        byte[] buf = new byte[256];
        DateTime end = DateTime.UtcNow.AddSeconds(seconds);
        Say("capturing " + seconds + "s -> " + file);
        while (DateTime.UtcNow < end)
        {
            byte[] f = ReadOnce(h, ev, buf, 500);
            if (f == null || f.Length < 4) continue;
            sb.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  cmd=0x").Append(f[3].ToString("X2"))
              .Append("  ").Append(Hex(f, f.Length)).Append("  -> ").Append(Decode(f) ?? "ignored").AppendLine();
            File.AppendAllText(file, sb.ToString(), Encoding.UTF8);
            sb.Length = 0;
        }
        CloseHandle(ev);
        CloseHandle(h);
        Say("done");
    }

    // ------------------------------------------------------------------ plumbing

    static void Log(string msg)
    {
        string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + msg + "\r\n";
        for (int i = 0; i < 3; i++)
        {
            try { File.AppendAllText(LogPath, line, Encoding.UTF8); return; }
            catch { Thread.Sleep(40); }
        }
    }

    static string Hex(byte[] b, int n)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < n && i < b.Length; i++) { if (i > 0) sb.Append(' '); sb.Append(b[i].ToString("X2")); }
        return sb.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct OVERLAPPED
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public int Offset;
        public int OffsetHigh;
        public IntPtr hEvent;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr h, byte[] buf, uint n, out uint read, ref OVERLAPPED ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(IntPtr h, byte[] buf, uint n, out uint written, ref OVERLAPPED ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetOverlappedResult(IntPtr h, ref OVERLAPPED ov, out uint read, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateEvent(IntPtr sa, bool manual, bool initial, string name);
    [DllImport("kernel32.dll")]
    static extern bool ResetEvent(IntPtr h);
    [DllImport("kernel32.dll")]
    static extern bool CancelIoEx(IntPtr h, IntPtr ov);
    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    static IntPtr OpenHid(string path)
    {
        // read + write: the status query is an output report, a read-only handle cannot send it
        IntPtr h = CreateFile(path, 0xC0000000u, 3, IntPtr.Zero, 3, 0x40000000u, IntPtr.Zero);
        if (h == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            Log("hid: read+write open failed (err=" + err + "), falling back to read-only");
            h = CreateFile(path, 0x80000000u, 3, IntPtr.Zero, 3, 0x40000000u, IntPtr.Zero);
        }
        return h;
    }

    // The dock answers a 0x0A write with one status frame carrying the real current state.
    // A write may block on a device whose control channel is stuck, so it is always bounded and
    // callers reopen the handle when it does not come back in time.
    static int LastWriteState = 0;   // 0 = ok, 1 = blocked, 2 = error
    static byte[] Query(IntPtr h, IntPtr evR, IntPtr evW, byte[] buf, int timeoutMs)
    {
        LastWriteState = 0;
        var frame = new byte[64];
        frame[0] = 0xD0; frame[1] = 0x35; frame[2] = 0xBB; frame[3] = 0x0A; frame[63] = 0x04;

        // arm the read first so the answer cannot be missed
        var ovR = new OVERLAPPED(); ovR.hEvent = evR;
        ResetEvent(evR);
        uint rd = 0;
        bool readImmediate = ReadFile(h, buf, 64, out rd, ref ovR);
        int eR = Marshal.GetLastWin32Error();

        var ovW = new OVERLAPPED(); ovW.hEvent = evW;
        ResetEvent(evW);
        uint wr = 0;
        bool okW = WriteFile(h, frame, 64, out wr, ref ovW);
        int eW = Marshal.GetLastWin32Error();
        if (!okW && eW == 997)
        {
            if (WaitForSingleObject(evW, 1500) != 0)
            {
                CancelIoEx(h, IntPtr.Zero);
                uint j; GetOverlappedResult(h, ref ovW, out j, true);
                uint k; GetOverlappedResult(h, ref ovR, out k, true);
                LastWriteState = 1;
                return null;
            }
            uint w2;
            GetOverlappedResult(h, ref ovW, out w2, false);
        }
        else if (!okW) LastWriteState = 2;

        if (readImmediate) { var r0 = new byte[rd]; Array.Copy(buf, r0, (int)rd); return r0; }
        if (eR != 997) return null;
        uint res = WaitForSingleObject(evR, (uint)timeoutMs);
        if (res != 0)
        {
            CancelIoEx(h, IntPtr.Zero);
            uint j2; GetOverlappedResult(h, ref ovR, out j2, true);
            return null;
        }
        if (!GetOverlappedResult(h, ref ovR, out rd, false)) return null;
        var r = new byte[rd];
        Array.Copy(buf, r, (int)rd);
        return r;
    }
    static byte[] ReadOnce(IntPtr h, IntPtr ev, byte[] buf, int timeoutMs)
    {
        var ov = new OVERLAPPED();
        ov.hEvent = ev;
        ResetEvent(ev);
        uint read;
        bool imm = ReadFile(h, buf, 64, out read, ref ov);
        if (imm)
        {
            var r = new byte[read];
            Array.Copy(buf, r, (int)read);
            return r;
        }
        if (Marshal.GetLastWin32Error() != 997) return null;
        if (WaitForSingleObject(ev, (uint)timeoutMs) != 0)
        {
            CancelIoEx(h, IntPtr.Zero);
            uint junk;
            GetOverlappedResult(h, ref ov, out junk, true);
            return null;
        }
        if (!GetOverlappedResult(h, ref ov, out read, false)) return null;
        var r2 = new byte[read];
        Array.Copy(buf, r2, (int)read);
        return r2;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int ctx, IntPtr p, out IntPtr pp);
        int OpenPropertyStore(int access, out IntPtr store);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class CPolicyConfigClient { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        int GetMixFormat(string id, out IntPtr fmt);
        int GetDeviceFormat(string id, bool def, out IntPtr fmt);
        int ResetDeviceFormat(string id);
        int SetDeviceFormat(string id, IntPtr fmt, IntPtr fmt2);
        int GetProcessingPeriod(string id, bool def, out long a, out long b);
        int SetProcessingPeriod(string id, ref long p);
        int GetShareMode(string id, out IntPtr m);
        int SetShareMode(string id, IntPtr m);
        int GetPropertyValue(string id, IntPtr key, out IntPtr v);
        int SetPropertyValue(string id, IntPtr key, IntPtr v);
        int SetDefaultEndpoint(string id, int role);
        int SetEndpointVisibility(string id, bool visible);
    }

    static string DefaultId()
    {
        try
        {
            var en = (IMMDeviceEnumerator)(new MMDeviceEnumeratorCom());
            IMMDevice dev;
            if (en.GetDefaultAudioEndpoint(0, 0, out dev) != 0 || dev == null) return null;
            string id;
            dev.GetId(out id);
            return id;
        }
        catch { return null; }
    }

    static int Hide(string id)
    {
        try { return ((IPolicyConfig)(new CPolicyConfigClient())).SetEndpointVisibility(id, false); }
        catch { return -1; }
    }

    static int Show(string id)
    {
        try { return ((IPolicyConfig)(new CPolicyConfigClient())).SetEndpointVisibility(id, true); }
        catch { return -1; }
    }

    static void SetDefault(string id)
    {
        try
        {
            var pc = (IPolicyConfig)(new CPolicyConfigClient());
            for (int role = 0; role < 3; role++) pc.SetDefaultEndpoint(id, role);
        }
        catch { }
    }
}
