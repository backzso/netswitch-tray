// NetSwitchTray — switch Windows between Ethernet and Wi-Fi without unplugging the cable.
//
// Windows picks the outgoing connection by "interface metric" (lower wins), and Ethernet
// normally wins. One click changes the metrics through the IP Helper API (iphlpapi.dll),
// so both adapters stay connected and only the preference flips.
//
// No dependencies: Windows' own iphlpapi.dll + WinForms.
// Auto failover (UPS mode) checks the internet over the CABLE only (a TCP handshake from the
// Ethernet adapter's own IP); nothing is ever sent through Wi-Fi, so the hotspot is never charged.
// It writes: interface metrics, %APPDATA%\NetSwitchTray\route.txt + auto.txt + usage.txt, and (if you enable it
// from the menu) a Task Scheduler logon task.
//
// Build: build.bat (in-box .NET Framework 4.x csc.exe; C# 5 compatible). Runs as admin.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace NetSwitchTray
{
    enum Route { Cable, WiFi }

    // -----------------------------------------------------------------------
    // Interface metric via IP Helper API
    // -----------------------------------------------------------------------
    static class InterfaceMetric
    {
        const ushort AF_INET = 2;
        const ushort AF_INET6 = 23;

        // netioapi.h MIB_IPINTERFACE_ROW (168 bytes on x64).
        [StructLayout(LayoutKind.Sequential)]
        struct MIB_IPINTERFACE_ROW
        {
            public ushort Family;
            public ulong InterfaceLuid;
            public uint InterfaceIndex;
            public uint MaxReassemblySize;
            public ulong InterfaceIdentifier;
            public uint MinRouterAdvertisementInterval;
            public uint MaxRouterAdvertisementInterval;
            public byte AdvertisingEnabled;
            public byte ForwardingEnabled;
            public byte WeakHostSend;
            public byte WeakHostReceive;
            public byte UseAutomaticMetric;
            public byte UseNeighborUnreachabilityDetection;
            public byte ManagedAddressConfigurationSupported;
            public byte OtherStatefulConfigurationSupported;
            public byte AdvertiseDefaultRoute;
            public int RouterDiscoveryBehavior;
            public uint DadTransmits;
            public uint BaseReachableTime;
            public uint RetransmitTime;
            public uint PathMtuDiscoveryTimeout;
            public int LinkLocalAddressBehavior;
            public uint LinkLocalAddressTimeout;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public uint[] ZoneIndices;
            public uint SitePrefixLength;
            public uint Metric;
            public uint NlMtu;
            public byte Connected;
            public byte SupportsWakeUpPatterns;
            public byte SupportsNeighborDiscovery;
            public byte SupportsRouterDiscovery;
            public uint ReachableTime;
            public byte TransmitOffload;
            public byte ReceiveOffload;
            public byte DisableDefaultRoutes;
        }

        [DllImport("iphlpapi.dll")] static extern void InitializeIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);
        [DllImport("iphlpapi.dll")] static extern int GetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);
        [DllImport("iphlpapi.dll")] static extern int SetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

        /// <summary>metric = 0 restores Windows' automatic metric.</summary>
        public static void Set(int interfaceIndex, uint metric)
        {
            foreach (ushort family in new[] { AF_INET, AF_INET6 })
            {
                MIB_IPINTERFACE_ROW row = new MIB_IPINTERFACE_ROW();
                row.ZoneIndices = new uint[16];
                InitializeIpInterfaceEntry(ref row);
                row.Family = family;
                row.InterfaceLuid = 0;
                row.InterfaceIndex = (uint)interfaceIndex;

                if (GetIpInterfaceEntry(ref row) != 0)
                    continue; // e.g. IPv6 disabled on this adapter

                if (family == AF_INET)
                    row.SitePrefixLength = 0; // must be 0 for IPv4, else ERROR_INVALID_PARAMETER

                if (metric == 0)
                {
                    row.UseAutomaticMetric = 1;
                }
                else
                {
                    row.UseAutomaticMetric = 0;
                    row.Metric = metric;
                }

                int err = SetIpInterfaceEntry(ref row);
                if (err != 0 && family == AF_INET)
                    throw new Win32Exception(err);
            }
        }
    }

    // -----------------------------------------------------------------------
    // Which adapter Windows actually uses right now (routing table lookup, no packets sent)
    // -----------------------------------------------------------------------
    static class RouteInfo
    {
        [DllImport("iphlpapi.dll")] static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

        static readonly uint ProbeAddr = BitConverter.ToUInt32(IPAddress.Parse("1.1.1.1").GetAddressBytes(), 0);

        /// <summary>Name of the adapter that traffic to the internet goes through, or null.</summary>
        public static string CurrentInterfaceName()
        {
            uint index;
            if (GetBestInterface(ProbeAddr, out index) != 0) return null;

            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    IPv4InterfaceProperties v4 = n.GetIPProperties().GetIPv4Properties();
                    if (v4 != null && v4.Index == index) return n.Name;
                }
                catch (NetworkInformationException) { }
            }
            return null;
        }
    }

    // -----------------------------------------------------------------------
    // Adapter discovery
    // -----------------------------------------------------------------------
    class Adapter
    {
        public string Name;
        public int Index;
        public bool HasGateway;
        public NetworkInterface Nic;
        public IPAddress IPv4; // null when down / no address
    }

    static class Adapters
    {
        // Skip virtual adapters (VPN, Hyper-V, WSL, VMs, ...).
        static readonly string[] VirtualHints =
        {
            "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "tap-", "tap ",
            "wireguard", "wintun", "vpn", "loopback", "bluetooth", "miniport", "npcap",
        };

        public static Adapter FindCable() { return Find(NetworkInterfaceType.Ethernet); }
        public static Adapter FindWifi() { return Find(NetworkInterfaceType.Wireless80211); }

        static Adapter Find(NetworkInterfaceType type)
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.NetworkInterfaceType == type && !IsVirtual(n))
                .Select(n => ToAdapter(n))
                .Where(a => a != null)
                .OrderByDescending(a => a.HasGateway) // prefer the one actually connected
                .FirstOrDefault();
        }

        static bool IsVirtual(NetworkInterface n)
        {
            foreach (string h in VirtualHints)
            {
                if (n.Description.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (n.Name.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        static Adapter ToAdapter(NetworkInterface n)
        {
            try
            {
                IPInterfaceProperties props = n.GetIPProperties();
                IPv4InterfaceProperties v4 = props.GetIPv4Properties();
                if (v4 == null) return null;

                bool up = n.OperationalStatus == OperationalStatus.Up;
                bool gw = up && props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                Adapter a = new Adapter();
                a.Name = n.Name;
                a.Index = v4.Index;
                a.HasGateway = gw;
                a.Nic = n;
                if (up)
                {
                    foreach (UnicastIPAddressInformation u in props.UnicastAddresses)
                    {
                        if (u.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !u.Address.ToString().StartsWith("169.254."))
                        {
                            a.IPv4 = u.Address;
                            break;
                        }
                    }
                }
                return a;
            }
            catch (NetworkInformationException)
            {
                return null;
            }
        }
    }

    // -----------------------------------------------------------------------
    // Internet check over the cable: TCP handshake from the Ethernet adapter's own IP.
    // Windows' strong host model sends it out of that adapter even when Wi-Fi is preferred.
    // -----------------------------------------------------------------------
    static class Probe
    {
        static readonly IPEndPoint[] Targets =
        {
            new IPEndPoint(IPAddress.Parse("1.1.1.1"), 443),
            new IPEndPoint(IPAddress.Parse("8.8.8.8"), 443),
        };

        public static bool CableHasInternet()
        {
            Adapter cable = Adapters.FindCable();
            if (cable == null || cable.IPv4 == null || !cable.HasGateway) return false;
            foreach (IPEndPoint t in Targets)
                if (TryConnect(cable.IPv4, t, 1500)) return true;
            return false;
        }

        static bool TryConnect(IPAddress local, IPEndPoint target, int timeoutMs)
        {
            using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                try
                {
                    s.Bind(new IPEndPoint(local, 0));
                    IAsyncResult ar = s.BeginConnect(target, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false; // Dispose aborts it
                    s.EndConnect(ar);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }
    }

    // -----------------------------------------------------------------------
    // Hotspot data counter: bytes through the Wi-Fi adapter, read from Windows'
    // own adapter counters (nothing is sent). Kept per day and per calendar month.
    // -----------------------------------------------------------------------
    static class Usage
    {
        static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine("NetSwitchTray", "usage.txt"));

        static string dayKey, monthKey;
        static long dayBytes, monthBytes;
        static string adapterId;
        static long lastTotal = -1;
        static DateTime lastSave = DateTime.Now;
        static bool dirty;

        public static long Today { get { Roll(); return dayBytes; } }
        public static long Month { get { Roll(); return monthBytes; } }

        public static void Load()
        {
            Roll();
            try
            {
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] parts = line.Split(' ');
                    long v;
                    if (parts.Length != 2 || !long.TryParse(parts[1], out v)) continue;
                    if (parts[0] == dayKey) dayBytes = v;
                    else if (parts[0] == monthKey) monthBytes = v;
                }
            }
            catch { /* first run */ }
        }

        // Called every few seconds. Traffic while the app isn't running is not counted.
        public static void Tick()
        {
            Roll();
            Adapter wifi = Adapters.FindWifi();
            if (wifi == null) { adapterId = null; lastTotal = -1; return; }

            long total;
            try
            {
                IPInterfaceStatistics st = wifi.Nic.GetIPStatistics();
                total = st.BytesReceived + st.BytesSent;
            }
            catch (NetworkInformationException) { return; }

            if (wifi.Nic.Id != adapterId || lastTotal < 0)
            {
                adapterId = wifi.Nic.Id; // first sample is only a baseline
                lastTotal = total;
                return;
            }

            long delta = total - lastTotal;
            if (delta < 0) delta = total; // adapter counters were reset (restart/reconnect)
            lastTotal = total;

            if (delta > 0)
            {
                dayBytes += delta;
                monthBytes += delta;
                dirty = true;
            }
            if (dirty && (DateTime.Now - lastSave).TotalSeconds >= 60) Save();
        }

        public static void Reset()
        {
            Roll();
            dayBytes = 0;
            monthBytes = 0;
            dirty = true;
            Save();
        }

        public static void Save()
        {
            lastSave = DateTime.Now;
            if (!dirty) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, dayKey + " " + dayBytes + "\r\n" + monthKey + " " + monthBytes + "\r\n");
                dirty = false;
            }
            catch { /* try again next time */ }
        }

        static void Roll()
        {
            DateTime now = DateTime.Now;
            string d = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string m = now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (d != dayKey) { if (dayKey != null) dirty = true; dayKey = d; dayBytes = 0; }
            if (m != monthKey) { if (monthKey != null) dirty = true; monthKey = m; monthBytes = 0; }
        }

        public static string Format(long bytes)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.00", ci) + " GB";
            if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0", ci) + " MB";
            return (bytes / 1024.0).ToString("0", ci) + " KB";
        }
    }

    // -----------------------------------------------------------------------
    // Start with Windows (elevated, no UAC prompt) via Task Scheduler
    // -----------------------------------------------------------------------
    static class Startup
    {
        const string TaskName = "NetSwitchTray";

        public static bool IsEnabled()
        {
            return RunSchtasks("/Query /TN \"" + TaskName + "\"") == 0;
        }

        public static void Disable()
        {
            if (RunSchtasks("/Delete /TN \"" + TaskName + "\" /F") != 0)
                throw new InvalidOperationException("schtasks /Delete failed.");
        }

        public static void Enable(string exePath)
        {
            string user = SecurityElement.Escape(Environment.UserDomainName + "\\" + Environment.UserName);
            string cmd = SecurityElement.Escape(exePath);

            // XML instead of a plain /Create so we can drop the default 72-hour run limit
            // and the "only on AC power" conditions.
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + "</UserId></LogonTrigger></Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + user + "</UserId>" +
                "<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>7</Priority>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + cmd + "</Command></Exec></Actions>\r\n" +
                "</Task>\r\n";

            string tmp = Path.Combine(Path.GetTempPath(), "NetSwitchTray-task.xml");
            File.WriteAllText(tmp, xml, Encoding.Unicode);
            try
            {
                if (RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tmp + "\" /F") != 0)
                    throw new InvalidOperationException("schtasks /Create failed.");
            }
            finally
            {
                File.Delete(tmp);
            }
        }

        static int RunSchtasks(string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                p.StandardOutput.ReadToEnd();
                p.StandardError.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode;
            }
        }
    }

    // -----------------------------------------------------------------------
    // Settings + icons
    // -----------------------------------------------------------------------
    static class Settings
    {
        static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine("NetSwitchTray", "route.txt"));

        public static Route LoadRoute()
        {
            try { return (Route)Enum.Parse(typeof(Route), File.ReadAllText(FilePath).Trim()); }
            catch { return Route.Cable; }
        }

        public static void SaveRoute(Route route)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, route.ToString());
            }
            catch { /* not critical */ }
        }

        static readonly string AutoPath = Path.Combine(Path.GetDirectoryName(FilePath), "auto.txt");

        public static bool LoadAuto()
        {
            try { return File.ReadAllText(AutoPath).Trim() != "0"; }
            catch { return true; } // on by default
        }

        public static void SaveAuto(bool on)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AutoPath));
                File.WriteAllText(AutoPath, on ? "1" : "0");
            }
            catch { /* not critical */ }
        }
    }

    static class IconFactory
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);

        public static Icon Make(Color background, string letter)
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (SolidBrush brush = new SolidBrush(background))
                using (Font font = new Font("Segoe UI", 17, FontStyle.Bold, GraphicsUnit.Pixel))
                using (StringFormat sf = new StringFormat())
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.FillEllipse(brush, 1, 1, 30, 30);
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(letter, font, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
                }

                IntPtr h = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { DestroyIcon(h); }
            }
        }
    }

    // -----------------------------------------------------------------------
    // Tray UI (manual switching only)
    // -----------------------------------------------------------------------
    class TrayApp : ApplicationContext
    {
        const uint PreferredMetric = 5;
        const uint DeprioritizedMetric = 500;
        const int CheckEveryMs = 3000;
        const int FailThreshold = 3;     // ~9 s without internet on the cable -> Wi-Fi
        const int RecoverThreshold = 20; // ~60 s of healthy cable -> back to cable

        readonly NotifyIcon tray;
        readonly Icon iconCable, iconWifi, iconDown;
        readonly ToolStripMenuItem statusItem, usageItem, autoItem, cableItem, wifiItem, startupItem;
        readonly System.Windows.Forms.Timer usageTimer;
        readonly SynchronizationContext ui;
        readonly Thread checker;
        volatile bool running = true;
        Route route;
        bool auto;
        bool cableOk = true;
        int failCount, okCount;
        DateTime lastStatusRefresh = DateTime.MinValue;

        public TrayApp()
        {
            iconCable = IconFactory.Make(Color.FromArgb(46, 160, 67), "E");
            iconWifi = IconFactory.Make(Color.FromArgb(31, 111, 235), "W");
            iconDown = IconFactory.Make(Color.FromArgb(207, 34, 46), "!");

            statusItem = new ToolStripMenuItem("Traffic goes via: …");
            statusItem.Enabled = false;
            usageItem = new ToolStripMenuItem("Hotspot data: …");
            usageItem.Enabled = false;
            ToolStripMenuItem resetUsageItem = new ToolStripMenuItem("Reset data counter");
            resetUsageItem.Click += delegate { Usage.Reset(); RefreshStatus(true); };
            autoItem = new ToolStripMenuItem("Auto failover (UPS)");
            autoItem.Click += delegate { SetAuto(!auto, true); };
            cableItem = new ToolStripMenuItem("Use cable");
            cableItem.Click += delegate { Manual(Route.Cable); };
            wifiItem = new ToolStripMenuItem("Use Wi-Fi");
            wifiItem.Click += delegate { Manual(Route.WiFi); };
            startupItem = new ToolStripMenuItem("Start with Windows");
            startupItem.Click += delegate { ToggleStartup(); };
            ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit (restore Windows defaults)");
            exitItem.Click += delegate { Exit(); };

            ContextMenuStrip menu = new ContextMenuStrip();
            ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            menu.Items.Add(statusItem);
            menu.Items.Add(usageItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(autoItem);
            menu.Items.Add(cableItem);
            menu.Items.Add(wifiItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(startupItem);
            menu.Items.Add(resetUsageItem);
            menu.Items.Add(exitItem);
            menu.Opening += delegate
            {
                startupItem.Checked = Startup.IsEnabled();
                RefreshStatus(true);
            };

            tray = new NotifyIcon();
            tray.ContextMenuStrip = menu;
            tray.Icon = iconCable;
            tray.Visible = true;
            tray.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                    Manual(route == Route.Cable ? Route.WiFi : Route.Cable);
            };
            // Hovering the icon refreshes the tooltip (throttled to once a second).
            tray.MouseMove += delegate { RefreshStatus(false); };

            Usage.Load();
            usageTimer = new System.Windows.Forms.Timer();
            usageTimer.Interval = 5000;
            usageTimer.Tick += delegate { Usage.Tick(); };
            usageTimer.Start();
            Usage.Tick(); // baseline
            SystemEvents.SessionEnding += delegate { Usage.Tick(); Usage.Save(); };

            // Re-apply the last choice so metrics and the icon agree after a reboot.
            auto = Settings.LoadAuto();
            autoItem.Checked = auto;
            Apply(auto ? Route.Cable : Settings.LoadRoute(), false);

            // Cable check runs on a background thread so a dead link never freezes the menu.
            checker = new Thread(CheckLoop);
            checker.IsBackground = true;
            checker.Start();
        }

        void CheckLoop()
        {
            Thread.Sleep(10000); // grace period: right after logon the network may still be coming up
            while (running)
            {
                DateTime started = DateTime.Now;
                bool ok = Probe.CableHasInternet();
                if (!running) break;
                ui.Post(delegate { OnCableCheck(ok); }, null);

                // Keep a steady ~3 s rhythm even when a check times out.
                int elapsed = (int)(DateTime.Now - started).TotalMilliseconds;
                if (elapsed < CheckEveryMs) Thread.Sleep(CheckEveryMs - elapsed);
            }
        }

        void OnCableCheck(bool ok)
        {
            if (!running) return;
            cableOk = ok;
            if (ok) { okCount++; failCount = 0; }
            else { failCount++; okCount = 0; }

            if (auto)
            {
                if (route == Route.Cable && failCount >= FailThreshold)
                {
                    failCount = 0; // if switching fails, retry after another ~9 s
                    if (Apply(Route.WiFi, false))
                    {
                        Adapter wifi = Adapters.FindWifi();
                        if (wifi != null && wifi.HasGateway)
                            Balloon("Cable internet is down. Switched to Wi-Fi.", ToolTipIcon.Warning);
                        else
                            Balloon("Cable internet is down, but Wi-Fi is not connected. Is the hotspot on?", ToolTipIcon.Warning);
                    }
                }
                else if (route == Route.WiFi && okCount >= RecoverThreshold)
                {
                    okCount = 0;
                    if (Apply(Route.Cable, false))
                        Balloon("Cable internet is back. Switched to cable.", ToolTipIcon.Info);
                }
            }
            UpdateIcon();
        }

        // A manual switch turns auto failover off, so the app never fights your choice.
        void Manual(Route target)
        {
            bool wasAuto = auto;
            if (wasAuto) SetAuto(false, false);
            Apply(target, true, wasAuto ? "Auto failover off. " : "");
        }

        void SetAuto(bool on, bool notify)
        {
            auto = on;
            autoItem.Checked = on;
            Settings.SaveAuto(on);
            failCount = 0;
            okCount = 0;
            if (notify)
                Balloon(on ? "Auto failover on: switches to Wi-Fi when the cable loses internet."
                           : "Auto failover off.", ToolTipIcon.Info);
        }

        void UpdateIcon()
        {
            if (route == Route.WiFi) tray.Icon = iconWifi;
            else tray.Icon = cableOk ? iconCable : iconDown;
        }

        bool Apply(Route target, bool notify, string prefix = "")
        {
            bool success = false;
            Adapter cable = Adapters.FindCable();
            Adapter wifi = Adapters.FindWifi();
            try
            {
                if (target == Route.WiFi && wifi == null)
                    throw new InvalidOperationException("No Wi-Fi adapter found.");

                if (cable != null) InterfaceMetric.Set(cable.Index, target == Route.Cable ? PreferredMetric : DeprioritizedMetric);
                if (wifi != null) InterfaceMetric.Set(wifi.Index, target == Route.WiFi ? PreferredMetric : DeprioritizedMetric);

                route = target;
                Settings.SaveRoute(target);
                success = true;

                if (notify)
                {
                    string via = RouteInfo.CurrentInterfaceName() ?? "none";
                    if (target == Route.WiFi && !wifi.HasGateway)
                        Balloon(prefix + "Switched, but Wi-Fi is not connected. Is the hotspot on?", ToolTipIcon.Warning);
                    else
                        Balloon(prefix + (target == Route.Cable ? "Using cable." : "Using Wi-Fi.") + " Traffic goes via: " + via, ToolTipIcon.Info);
                }
            }
            catch (Exception ex)
            {
                Balloon("Could not switch: " + ex.Message, ToolTipIcon.Error);
            }

            UpdateIcon();
            cableItem.Checked = route == Route.Cable;
            wifiItem.Checked = route == Route.WiFi;
            RefreshStatus(true);
            return success;
        }

        // Asks Windows which adapter it would use to reach 1.1.1.1 — the real answer,
        // independent of what the taskbar network icon shows.
        void RefreshStatus(bool force)
        {
            if (!force && (DateTime.Now - lastStatusRefresh).TotalSeconds < 1) return;
            lastStatusRefresh = DateTime.Now;

            string via = RouteInfo.CurrentInterfaceName() ?? "none";
            statusItem.Text = "Traffic goes via: " + via + (cableOk ? "" : "  (cable: no internet)");
            usageItem.Text = "Hotspot data: " + Usage.Format(Usage.Today) + " today, " + Usage.Format(Usage.Month) + " this month";

            string text = "NetSwitch: via " + via + " | " + Usage.Format(Usage.Month) + " this month";
            tray.Text = text.Length > 63 ? text.Substring(0, 63) : text; // NotifyIcon limit
        }

        void ToggleStartup()
        {
            try
            {
                if (Startup.IsEnabled()) Startup.Disable();
                else Startup.Enable(Application.ExecutablePath);
                startupItem.Checked = Startup.IsEnabled();
            }
            catch (Exception ex)
            {
                Balloon("Startup task failed: " + ex.Message, ToolTipIcon.Error);
            }
        }

        void Balloon(string text, ToolTipIcon icon)
        {
            tray.ShowBalloonTip(2000, "NetSwitch", text, icon);
        }

        void Exit()
        {
            running = false;
            usageTimer.Stop();
            Usage.Tick();
            Usage.Save();
            try
            {
                Adapter c = Adapters.FindCable();
                Adapter w = Adapters.FindWifi();
                if (c != null) InterfaceMetric.Set(c.Index, 0);
                if (w != null) InterfaceMetric.Set(w.Index, 0);
            }
            catch { /* best effort */ }

            Settings.SaveRoute(Route.Cable);
            tray.Visible = false;
            tray.Dispose();
            ExitThread();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool firstInstance;
            using (Mutex mutex = new Mutex(true, @"Local\NetSwitchTray", out firstInstance))
            {
                if (!firstInstance) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}
