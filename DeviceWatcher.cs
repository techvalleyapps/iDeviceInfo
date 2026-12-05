using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using iDeviceInfo.Native;

namespace iDeviceInfo
{
    /// <summary>
    /// Detects and reads iOS device information directly via Apple's MobileDevice.dll.
    ///
    /// Apple Devices app (v1818+) delivers AMD notification callbacks via CF RunLoop,
    /// NOT via raw Win32 messages.  We therefore:
    ///   1. Call CFRunLoopGetCurrent() on the AMD thread BEFORE subscribing, which
    ///      creates and registers a CF RunLoop for that thread.
    ///   2. Call AMDeviceNotificationSubscribe — AMD now has a valid RunLoop to
    ///      schedule events on.
    ///   3. Call CFRunLoopRun() which blocks the thread and dispatches CF events
    ///      (including AMD callbacks) as they arrive.
    ///
    /// If CFRunLoopRun / CFRunLoopGetCurrent are not exported by the installed
    /// CoreFoundation.dll, we fall back to a Win32 GetMessage loop (works with the
    /// older iTunes-based DLL).
    ///
    /// Device info is read synchronously on the AMD thread while the device handle
    /// is guaranteed valid, then the plain C# result is marshalled to the UI thread.
    ///
    /// Events always fire on the WinForms UI thread.
    /// Does NOT depend on 3uTools or any LevelDB scraping.
    /// </summary>
    public sealed class DeviceWatcher : IDisposable
    {
        // ── Events ────────────────────────────────────────────────────────

        /// <summary>Fired when a device connects and all its fields have been read.</summary>
        public event EventHandler<DeviceInfo>? DeviceConnected;

        /// <summary>Fired when a device disconnects. Arg = SerialNumber.</summary>
        public event EventHandler<string>? DeviceDisconnected;

        // ── Win32 P/Invokes (AMD thread fallback) ─────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd, wParam, lParam;
            public uint   message, time;
            public int    ptX, ptY;
        }

        [DllImport("user32.dll")] private static extern int    GetMessage(out MSG m, IntPtr h, uint f, uint l);
        [DllImport("user32.dll")] private static extern bool   TranslateMessage(ref MSG m);
        [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG m);
        [DllImport("user32.dll")] private static extern bool   PostThreadMessage(uint id, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

        private const uint WM_QUIT = 0x0012;

        // ── State ─────────────────────────────────────────────────────────

        private bool _disposed;

        // UI-thread sync context (captured in Start)
        private SynchronizationContext? _uiCtx;

        // Background AMD thread
        private Thread? _amdThread;
        private uint    _amdThreadId;
        private readonly ManualResetEventSlim _amdReady = new(false);

        // CF RunLoop handle saved from the AMD thread so Dispose can stop it
        private IntPtr _amdRunLoop = IntPtr.Zero;

        // AMD subscription
        private IntPtr                          _amdSubscription = IntPtr.Zero;
        private AMD.DeviceNotificationCallback? _amdCallback;     // keep-alive ref

        // Per-device state — only touched on the UI thread
        private readonly Dictionary<string, DeviceInfo> _connected      = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<IntPtr, string>     _handleToSerial = new();

        // ── Trust-watcher cancellation (one per untrusted device) ────────
        private readonly Dictionary<IntPtr, CancellationTokenSource> _trustWatchers = new();

        // Blocks the trust-watcher poll loop while AMDevicePair is running
        // so we don't try to connect while the pairing thread owns the handle.
        private readonly ManualResetEventSlim _pairingComplete = new(true);

        // ── Diagnostics ───────────────────────────────────────────────────

        private int     _callbackFireCount;
        private uint    _lastCallbackMsg;
        private string? _lastReadException;
        private bool    _usingCFRunLoop;

        // ── Lifecycle ─────────────────────────────────────────────────────

        public void Start()
        {
            _uiCtx = SynchronizationContext.Current ?? new SynchronizationContext();

            // Fix pair-record permissions up front so devices can (re)pair right away.
            new Thread(() => LockdownAccess.EnsureServiceCanWrite(force: true))
            { IsBackground = true, Name = "iDeviceInfo-LockdownAccess" }.Start();

            StartAmdThread();

            // Wait up to 5 s for subscribe + RunLoop start
            _amdReady.Wait(5000);

            new Thread(ServiceWatchdog)
            {
                IsBackground = true,
                Name         = "iDeviceInfo-ServiceWatchdog"
            }.Start();
        }

        private void StartAmdThread()
        {
            _amdReady.Reset();
            var thread = new Thread(AmdThreadEntry)
            {
                IsBackground = true,
                Name         = "iDeviceInfo-AMD"
                // MTA (default) is correct — STA is NOT needed for AMD APIs
            };
            _amdThread = thread;
            thread.Start();
        }

        /// <summary>Re-fires DeviceConnected for every currently tracked device (Refresh menu).</summary>
        public void Restart()
        {
            // No live subscription (e.g. Apple Mobile Device Service was down): start over.
            if (_amdSubscription == IntPtr.Zero) ResubscribeAmd();

            foreach (var di in _connected.Values.ToList())
                DeviceConnected?.Invoke(this, di);
        }

        // ── Service watchdog ──────────────────────────────────────────────

        /// <summary>
        /// A subscription dies with the Apple Mobile Device Service that created it, and
        /// the service may be stopped or restarted (by Apple software, or by 3uTools which
        /// starts it) after this app launched. Notice a new service instance and subscribe again.
        /// </summary>
        private void ServiceWatchdog()
        {
            int lastPid = 0;
            DateTime lastServiceStart = DateTime.MinValue;
            while (!_disposed)
            {
                Thread.Sleep(3000);
                int pid = 0;
                try
                {
                    var procs = System.Diagnostics.Process.GetProcessesByName("AppleMobileDeviceService");
                    if (procs.Length > 0) pid = procs[0].Id;
                    foreach (var p in procs) p.Dispose();
                }
                catch { continue; }

                // Service not running (stopped, or set to Manual and only started by tools
                // like 3uTools): start it ourselves — the app already runs as administrator.
                if (pid == 0)
                {
                    if (DateTime.UtcNow - lastServiceStart > TimeSpan.FromSeconds(30))
                    {
                        lastServiceStart = DateTime.UtcNow;
                        TryStartAppleService();
                    }
                    continue;
                }

                bool serviceChanged = lastPid != pid && (lastPid != 0 || _amdSubscription == IntPtr.Zero);
                lastPid = pid;
                if (serviceChanged && !_disposed) { ResubscribeAmd(); continue; }

                CheckSubscriptionHealth();
            }
        }

        // ── Subscription health check ─────────────────────────────────────

        // UDIDs the AMD callback has reported since the current subscription started.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _seenUdids =
            new(StringComparer.OrdinalIgnoreCase);

        // When usbmux first listed a device that the callback had not reported.
        private readonly Dictionary<string, DateTime> _unreportedSince = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastHealthResub = DateTime.MinValue;
        private TimeSpan _healthBackoff   = TimeSpan.FromSeconds(20);
        private int      _healthResubCount;

        /// <summary>
        /// The notification subscription can be accepted yet never deliver events (e.g. the
        /// app started before the service was fully up). It then only recovered when another
        /// tool such as 3uTools restarted the service. Compare against what usbmuxd itself
        /// reports and subscribe again when a plugged-in device was never announced to us.
        /// </summary>
        private void CheckSubscriptionHealth()
        {
            if (_amdSubscription == IntPtr.Zero) return;

            List<string>? udids = UsbmuxClient.ListUsbDeviceUdids();
            if (udids == null) return;

            var now = DateTime.UtcNow;
            foreach (var key in _unreportedSince.Keys.ToList())
                if (!udids.Contains(key, StringComparer.OrdinalIgnoreCase) || _seenUdids.ContainsKey(key))
                    _unreportedSince.Remove(key);

            bool stale = false;
            foreach (var udid in udids)
            {
                if (_seenUdids.ContainsKey(udid)) continue;
                if (!_unreportedSince.TryGetValue(udid, out var since))
                    _unreportedSince[udid] = now;
                else if (now - since > TimeSpan.FromSeconds(6))
                    stale = true;
            }

            if (!stale)
            {
                if (_unreportedSince.Count == 0) _healthBackoff = TimeSpan.FromSeconds(20);
                return;
            }
            if (now - _lastHealthResub < _healthBackoff) return;

            _lastHealthResub = now;
            _healthResubCount++;
            // If resubscribing doesn't help, back off so we don't churn forever.
            _healthBackoff = TimeSpan.FromSeconds(Math.Min(300, _healthBackoff.TotalSeconds * 2));
            _unreportedSince.Clear();
            ResubscribeAmd();
        }

        private static void TryStartAppleService()
        {
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "sc.exe", "start \"Apple Mobile Device Service\"")
                {
                    CreateNoWindow  = true,
                    UseShellExecute = false
                });
                p?.WaitForExit(5000);
            }
            catch { }
        }

        private static string? DeviceUdid(IntPtr device)
        {
            try
            {
                IntPtr s = AMD.AMDeviceCopyDeviceIdentifier(device);
                if (s == IntPtr.Zero) return null;
                string? id = CF.CFValueToString(s);
                CF.CFRelease(s);
                return id == null ? null : UsbmuxClient.NormalizeUdid(id);
            }
            catch { return null; }
        }

        private readonly object _resubLock = new();

        private void ResubscribeAmd()
        {
            lock (_resubLock)
            {
                if (_disposed) return;

                if (_amdSubscription != IntPtr.Zero)
                {
                    try { AMD.AMDeviceNotificationUnsubscribe(_amdSubscription); } catch { }
                    _amdSubscription = IntPtr.Zero;
                }
                if (_amdRunLoop != IntPtr.Zero)
                {
                    try { CF.CFRunLoopStop(_amdRunLoop); } catch { }
                    _amdRunLoop = IntPtr.Zero;
                }
                if (_amdThreadId != 0)
                {
                    try { PostThreadMessage(_amdThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
                }

                // Device handles from the old service instance are stale.
                _uiCtx?.Post(_ =>
                {
                    foreach (var serial in _connected.Keys.ToList())
                        DeviceDisconnected?.Invoke(this, serial);
                    _connected.Clear();
                    _handleToSerial.Clear();
                }, null);

                _seenUdids.Clear();
                StartAmdThread();
            }
        }

        // ── AMD thread entry ──────────────────────────────────────────────

        private void AmdThreadEntry()
        {
            _amdThreadId = GetCurrentThreadId();
            _amdCallback = OnAmdNotification;

            // ── Step 1: initialise CF RunLoop for this thread ────────────────
            //
            // AMDeviceNotificationSubscribe in Apple Devices app v1818+ schedules
            // its callbacks on the calling thread's CF RunLoop.  If no RunLoop exists
            // when Subscribe is called, the native code calls abort() and the process
            // dies instantly — no managed exception, no MessageBox.
            //
            // CFRunLoopGetCurrent() creates the RunLoop lazily if needed.
            // The returned pointer is borrowed (do NOT CFRelease it).

            bool useCFRunLoop = false;
            try
            {
                _amdRunLoop  = CF.CFRunLoopGetCurrent();
                useCFRunLoop = _amdRunLoop != IntPtr.Zero;
            }
            catch
            {
                // EntryPointNotFoundException → CFRunLoopGetCurrent not exported
                // (older iTunes DLL).  Fall back to Win32 message loop below.
            }

            // ── Step 2: subscribe ────────────────────────────────────────────

            // Retry while the Apple Mobile Device Service isn't up yet (e.g. app launched
            // at login before the service, or the service was stopped).
            bool firstAttempt = true;
            while (!_disposed)
            {
                if (Thread.CurrentThread != _amdThread) return; // superseded by a newer AMD thread
                try
                {
                    int r = AMD.AMDeviceNotificationSubscribe(
                        _amdCallback, 0, 0, IntPtr.Zero, out _amdSubscription);
                    if (r != 0)
                        _amdSubscription = IntPtr.Zero;
                }
                catch
                {
                    _amdSubscription = IntPtr.Zero;
                }

                if (_amdSubscription != IntPtr.Zero) break;

                if (firstAttempt) { _usingCFRunLoop = useCFRunLoop; _amdReady.Set(); firstAttempt = false; }
                Thread.Sleep(2000);
            }

            _usingCFRunLoop = useCFRunLoop;
            _amdReady.Set(); // unblock Start()

            // ── Step 3: pump events ──────────────────────────────────────────

            if (useCFRunLoop)
            {
                try
                {
                    CF.CFRunLoopRun(); // blocks until CFRunLoopStop() is called
                    return;
                }
                catch
                {
                    // CFRunLoopRun not exported — fall through to Win32 loop
                    _usingCFRunLoop = false;
                }
            }

            // Win32 fallback (iTunes / legacy DLL)
            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }

        // ── AMD notification callback (runs on AMD thread) ────────────────

        private void OnAmdNotification(ref AMD.DeviceCallbackInfo info, IntPtr cookie)
        {
            _callbackFireCount++;
            _lastCallbackMsg = info.Message;

            IntPtr device = info.Device;
            uint   msg    = info.Message;

            // Ignore WiFi-connected devices — USB only
            try
            {
                if (AMD.AMDeviceGetInterfaceType(device) != AMD.INTERFACE_USB) return;
            }
            catch { /* if the call fails, allow through */ }

            string? udid = DeviceUdid(device);
            if (udid != null)
            {
                if (msg == AMD.MSG_CONNECTED) _seenUdids[udid] = 0;
                else if (msg == AMD.MSG_DISCONNECTED) _seenUdids.TryRemove(udid, out _);
            }

            if (msg == AMD.MSG_CONNECTED)
            {
                // Quick trust check
                bool trusted = false;
                try
                {
                    AMD.AMDeviceConnect(device);
                    trusted = AMD.AMDeviceValidatePairing(device) == 0;
                    AMD.AMDeviceDisconnect(device);
                }
                catch { try { AMD.AMDeviceDisconnect(device); } catch { } }

                if (trusted)
                {
                    DeviceInfo? di = ReadAllDeviceFields(device);
                    if (di == null || string.IsNullOrEmpty(di.SerialNumber))
                    {
                        // Lockdown not ready yet: keep retrying instead of silently giving up.
                        var retryCts = new CancellationTokenSource();
                        _trustWatchers[device] = retryCts;
                        new Thread(() => TrustWatcher(device, retryCts.Token))
                        { IsBackground = true, Name = "iDeviceInfo-TrustWatcher" }.Start();
                        return;
                    }
                    _uiCtx!.Post(_ =>
                    {
                        _handleToSerial[device]     = di.SerialNumber;
                        _connected[di.SerialNumber] = di;
                        DeviceConnected?.Invoke(this, di);
                    }, null);
                }
                else
                {
                    // Not trusted yet.
                    // 1. PairDevice thread — shows "Trust This Computer?" on the device.
                    // 2. TrustWatcher thread — polls every second until trusted,
                    //    then reads all fields.  This is how 3uTools works: it does
                    //    not rely on MSG_PAIRED timing; it simply polls.
                    _pairingComplete.Reset();
                    var devHandle = device;

                    var cts = new CancellationTokenSource();
                    _trustWatchers[device] = cts;

                    new Thread(() =>
                    {
                        try   { PairDevice(devHandle); }
                        finally { _pairingComplete.Set(); }
                    })
                    { IsBackground = true, Name = "iDeviceInfo-Pair" }.Start();

                    new Thread(() => TrustWatcher(devHandle, cts.Token))
                    { IsBackground = true, Name = "iDeviceInfo-TrustWatcher" }.Start();
                }
            }
            else if (msg == AMD.MSG_DISCONNECTED)
            {
                // Stop trust watcher for this device if running
                if (_trustWatchers.TryGetValue(device, out var cts))
                {
                    cts.Cancel();
                    _trustWatchers.Remove(device);
                }
                _uiCtx!.Post(_ => HandleDisconnected(device), null);
            }
        }

        // ── Disconnect handler (UI thread) ────────────────────────────────

        private void HandleDisconnected(IntPtr device)
        {
            if (!_handleToSerial.TryGetValue(device, out string? serial)) return;
            _handleToSerial.Remove(device);
            _connected.Remove(serial);
            DeviceDisconnected?.Invoke(this, serial);
        }

        // ── Device field reading (AMD thread) ─────────────────────────────

        // ── Pairing (runs on its own thread) ─────────────────────────────

        /// <summary>
        /// Calls AMDevicePair on a dedicated thread that has its own CF RunLoop.
        /// AMDevicePair needs a RunLoop on the calling thread so it can receive
        /// the device's Trust response — using the AMD thread's RunLoop would
        /// deadlock because that thread is blocked in its own callback.
        ///
        /// This method is the sole accessor of the device handle while it runs.
        /// ReadAllDeviceFields is called from MSG_PAIRED after this returns.
        /// </summary>
        private static void PairDevice(IntPtr device)
        {
            try { CF.CFRunLoopGetCurrent(); } catch { }
            try
            {
                AMD.AMDeviceConnect(device);
                // On iOS 11+ this does NOT block for the Trust tap: it returns
                // PairingDialogResponsePending right away and must be called again
                // after the user taps Trust. TrustWatcher keeps retrying it.
                _lastPairResult = AMD.AMDevicePair(device);
            }
            catch { }
            finally { try { AMD.AMDeviceDisconnect(device); } catch { } }
        }

        private static int _lastPairResult;

        /// <summary>
        /// Polls AMDeviceValidatePairing every second until the device is trusted,
        /// then reads all fields and fires DeviceConnected.  This mirrors how
        /// 3uTools detects trust — it does not rely on MSG_PAIRED timing at all.
        /// Cancelled when the device disconnects.
        /// </summary>
        private void TrustWatcher(IntPtr device, CancellationToken ct)
        {
            // Wait for PairDevice to finish before touching the handle.
            // If 3uTools/Apple Devices does the trust, _pairingComplete is already
            // set and this returns instantly.
            try { _pairingComplete.Wait(ct); } catch (OperationCanceledException) { return; }

            // A read without a lockdown session only has the basic fields (no IMEI, battery,
            // storage...). Retry a few times before settling for it, so the user doesn't have
            // to replug to get the full details.
            int incompleteReads = 0;
            DateTime lastPair = DateTime.UtcNow;

            // Poll until trusted, disconnected, or disposed
            while (!ct.IsCancellationRequested && !_disposed)
            {
                Thread.Sleep(1000);
                if (ct.IsCancellationRequested || _disposed) return;

                try
                {
                    if (AMD.AMDeviceConnect(device) != 0) continue;

                    bool trusted = AMD.AMDeviceValidatePairing(device) == 0;
                    AMD.AMDeviceDisconnect(device);
                    if (!trusted)
                    {
                        // A single pair attempt is not enough: it fails while the device is
                        // locked, and on iOS 11+ returns "dialog pending" until Trust is tapped.
                        // Keep asking (this is what 3uTools does), which also re-shows the
                        // Trust prompt after an unlock.
                        if (DateTime.UtcNow - lastPair > TimeSpan.FromSeconds(2))
                        {
                            // Let the Apple service replace a stale admin-owned pair record.
                            LockdownAccess.EnsureServiceCanWrite();
                            PairDevice(device);
                            lastPair = DateTime.UtcNow;
                        }
                        continue;
                    }

                    // Trusted — read all fields now
                    DeviceInfo? di = ReadAllDeviceFields(device);
                    if (di == null || string.IsNullOrEmpty(di.SerialNumber)) continue;
                    if (!di.FullRead && ++incompleteReads < 6) continue;

                    _uiCtx!.Post(_ =>
                    {
                        // Remove the watcher entry since we're done
                        _trustWatchers.Remove(device);

                        _handleToSerial[device]     = di.SerialNumber;
                        _connected[di.SerialNumber] = di;
                        DeviceConnected?.Invoke(this, di);
                    }, null);

                    return; // done
                }
                catch { }
            }
        }

        private DeviceInfo? ReadAllDeviceFields(IntPtr device)
        {
            try
            {
                // Retry AMDeviceConnect — after pairing the lockdown daemon on the
                // device needs a moment to accept new connections.
                bool connected = false;
                for (int i = 0; i < 3; i++)
                {
                    if (AMD.AMDeviceConnect(device) == 0) { connected = true; break; }
                    Thread.Sleep(300);
                }
                if (!connected) return null;

                var info = new DeviceInfo();

                // Basic fields — readable before a full lockdown session on most devices
                info.DeviceName   = ReadKey(device, null, "DeviceName")     ?? "Unknown Device";
                info.SerialNumber = ReadKey(device, null, "SerialNumber")   ?? "";
                info.UDID         = ReadKey(device, null, "UniqueDeviceID") ?? "";
                info.ProductType  = ReadKey(device, null, "ProductType")    ?? "";
                info.iOSVersion   = ReadKey(device, null, "ProductVersion") ?? "";
                info.ModelName    = LookupModelName(info.ProductType);

                // Privileged fields — need a valid pairing + open lockdown session
                bool sessionOk = AMD.AMDeviceValidatePairing(device) == 0 &&
                                 AMD.AMDeviceStartSession(device)    == 0;
                if (sessionOk)
                {
                    info.FullRead = true;

                    // Retry basics — some fields only come back after a session opens
                    if (string.IsNullOrEmpty(info.SerialNumber))
                        info.SerialNumber = ReadKey(device, null, "SerialNumber") ?? "";
                    if (string.IsNullOrEmpty(info.UDID))
                        info.UDID = ReadKey(device, null, "UniqueDeviceID") ?? "";
                    if (string.IsNullOrEmpty(info.ProductType))
                        info.ProductType = ReadKey(device, null, "ProductType") ?? "";
                    if (string.IsNullOrEmpty(info.iOSVersion))
                        info.iOSVersion = ReadKey(device, null, "ProductVersion") ?? "";
                    if (info.DeviceName == "Unknown Device")
                        info.DeviceName = ReadKey(device, null, "DeviceName") ?? "Unknown Device";
                    if (string.IsNullOrEmpty(info.ModelName))
                        info.ModelName = LookupModelName(info.ProductType);

                    // Append the build number, e.g. "17.4.1 (21E236)"
                    string? build = ReadKey(device, null, "BuildVersion");
                    if (!string.IsNullOrEmpty(build) && !string.IsNullOrEmpty(info.iOSVersion))
                        info.iOSVersion += $" ({build})";

                    // Device color — lockdownd returns a name, a hex string or a
                    // model-specific integer depending on device generation.
                    string? devColor = ReadKey(device, null, "DeviceColor");
                    string? encColor = ReadKey(device, null, "DeviceEnclosureColor");
                    if (devColor != null || encColor != null)
                        info.ColorRaw = $"device={devColor ?? "?"}, enclosure={encColor ?? "?"}";
                    var (colorName, colorHex) =
                        DeviceColorResolver.Resolve(info.ProductType, devColor, encColor);
                    if (!string.IsNullOrEmpty(colorName)) info.ColorName = colorName;
                    if (!string.IsNullOrEmpty(colorHex))  info.ColorHex  = colorHex;

                    string? imei = ReadKey(device, null,
                        "InternationalMobileEquipmentIdentity");
                    if (!string.IsNullOrEmpty(imei)) info.IMEI = imei;

                    string? imei2 = ReadKey(device, null,
                        "InternationalMobileEquipmentIdentity2");
                    if (!string.IsNullOrEmpty(imei2)) info.IMEI2 = imei2;

                    string? batt = ReadKey(device,
                        "com.apple.mobile.battery", "BatteryCurrentCapacity");
                    if (!string.IsNullOrEmpty(batt))
                        info.BatteryLevel = batt + "%";

                    // Battery health varies by iOS version; try diagnostics first.
                    // The relay can hand back nothing/garbage right after connect; retry before giving up.
                    string? health = null;
                    for (int attempt = 0; attempt < 3 && string.IsNullOrEmpty(health); attempt++)
                    {
                        if (attempt > 0) Thread.Sleep(700);
                        health = DiagnosticsRelayClient.ReadBatteryHealth(device);
                    }
                    if (string.IsNullOrEmpty(health))
                    {
                        string? lockdownHealth =
                            ReadKey(device, "com.apple.mobile.battery", "BatteryMaximumCapacity") ??
                            ReadKey(device, "com.apple.mobile.battery", "MaximumCapacityPercent")  ??
                            ReadKey(device, "com.apple.mobile.battery", "BatteryHealthPercent")    ??
                            ReadKey(device, null,                        "BatteryMaximumCapacity");

                        // Only trust a sane percentage
                        if (double.TryParse(lockdownHealth, System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out double lp) &&
                            lp >= 30 && lp <= 110)
                            health = Math.Min(100, Math.Round(lp)) + "%";
                    }
                    if (!string.IsNullOrEmpty(health))
                        info.BatteryHealth = health;

                    string? charging = ReadKey(device,
                        "com.apple.mobile.battery", "BatteryIsCharging");
                    info.IsCharging = charging == "true" || charging == "1";

                    // Storage — read raw byte count and snap to nearest standard size
                    string? diskBytes = ReadKey(device, "com.apple.disk_usage", "TotalDiskCapacity")
                                     ?? ReadKey(device, null, "TotalDiskCapacity");
                    if (long.TryParse(diskBytes, out long rawBytes) && rawBytes > 0)
                        info.StorageGB = NormalizeStorageGB(rawBytes);

                    AMD.AMDeviceStopSession(device);
                }

                AMD.AMDeviceDisconnect(device);

                return (!string.IsNullOrEmpty(info.SerialNumber) ||
                        !string.IsNullOrEmpty(info.UDID)) ? info : null;
            }
            catch (Exception ex)
            {
                _lastReadException = ex.Message;
                try { AMD.AMDeviceDisconnect(device); } catch { /* ignore */ }
                return null;
            }
        }

        // ── Key reading ───────────────────────────────────────────────────

        private static string? ReadKey(IntPtr device, string? domain, string key)
        {
            IntPtr domainRef = domain != null ? CF.ToCFString(domain) : IntPtr.Zero;
            IntPtr keyRef    = CF.ToCFString(key);
            IntPtr valRef    = AMD.AMDeviceCopyValue(device, domainRef, keyRef);
            CF.CFRelease(keyRef);
            if (domainRef != IntPtr.Zero) CF.CFRelease(domainRef);
            if (valRef == IntPtr.Zero) return null;
            string? result = CF.CFValueToString(valRef);
            CF.CFRelease(valRef);
            return result;
        }

        // ── Storage normalization ─────────────────────────────────────────

        private static int NormalizeStorageGB(long bytes)
        {
            // Apple uses marketing gigabytes (1 GB = 1,000,000,000 bytes)
            double gb = bytes / 1_000_000_000.0;
            int[] sizes = { 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048 };
            int best = sizes[0];
            double minDiff = double.MaxValue;
            foreach (int s in sizes)
            {
                double diff = Math.Abs(gb - s);
                if (diff < minDiff) { minDiff = diff; best = s; }
            }
            return best;
        }

        // ── Model name lookup ─────────────────────────────────────────────

        private static string LookupModelName(string productType)
            => ModelNames.TryGetValue(productType, out string? name)
               ? name
               // Fallback: marketing names shipped in apple_device_colors.json,
               // which covers devices newer than this built-in table.
               : DeviceColorResolver.LookupProductName(productType) ?? productType;

        private static readonly Dictionary<string, string> ModelNames =
            new(StringComparer.OrdinalIgnoreCase)
        {
            // ── iPhone 16 (2024) ──────────────────────────────────────────
            ["iPhone17,1"] = "iPhone 16 Pro",
            ["iPhone17,2"] = "iPhone 16 Pro Max",
            ["iPhone17,3"] = "iPhone 16",
            ["iPhone17,4"] = "iPhone 16 Plus",
            // ── iPhone 15 (2023) ──────────────────────────────────────────
            ["iPhone16,1"] = "iPhone 15 Pro",
            ["iPhone16,2"] = "iPhone 15 Pro Max",
            ["iPhone15,4"] = "iPhone 15",
            ["iPhone15,5"] = "iPhone 15 Plus",
            // ── iPhone 14 (2022) ──────────────────────────────────────────
            ["iPhone15,2"] = "iPhone 14 Pro",
            ["iPhone15,3"] = "iPhone 14 Pro Max",
            ["iPhone14,7"] = "iPhone 14",
            ["iPhone14,8"] = "iPhone 14 Plus",
            // ── iPhone SE 3rd gen (2022) ──────────────────────────────────
            ["iPhone14,6"] = "iPhone SE (3rd generation)",
            // ── iPhone 13 (2021) ──────────────────────────────────────────
            ["iPhone14,2"] = "iPhone 13 Pro",
            ["iPhone14,3"] = "iPhone 13 Pro Max",
            ["iPhone14,4"] = "iPhone 13 mini",
            ["iPhone14,5"] = "iPhone 13",
            // ── iPhone 12 (2020) ──────────────────────────────────────────
            ["iPhone13,1"] = "iPhone 12 mini",
            ["iPhone13,2"] = "iPhone 12",
            ["iPhone13,3"] = "iPhone 12 Pro",
            ["iPhone13,4"] = "iPhone 12 Pro Max",
            // ── iPhone SE 2nd gen (2020) ──────────────────────────────────
            ["iPhone12,8"] = "iPhone SE (2nd generation)",
            // ── iPhone 11 (2019) ──────────────────────────────────────────
            ["iPhone12,1"] = "iPhone 11",
            ["iPhone12,3"] = "iPhone 11 Pro",
            ["iPhone12,5"] = "iPhone 11 Pro Max",
            // ── iPhone XS / XR (2018) ─────────────────────────────────────
            ["iPhone11,2"] = "iPhone XS",
            ["iPhone11,4"] = "iPhone XS Max",
            ["iPhone11,6"] = "iPhone XS Max",
            ["iPhone11,8"] = "iPhone XR",
            // ── iPhone X (2017) ───────────────────────────────────────────
            ["iPhone10,3"] = "iPhone X",
            ["iPhone10,6"] = "iPhone X",
            // ── iPhone 8 (2017) ───────────────────────────────────────────
            ["iPhone10,1"] = "iPhone 8",
            ["iPhone10,4"] = "iPhone 8",
            ["iPhone10,2"] = "iPhone 8 Plus",
            ["iPhone10,5"] = "iPhone 8 Plus",
            // ── iPhone 7 (2016) ───────────────────────────────────────────
            ["iPhone9,1"]  = "iPhone 7",
            ["iPhone9,3"]  = "iPhone 7",
            ["iPhone9,2"]  = "iPhone 7 Plus",
            ["iPhone9,4"]  = "iPhone 7 Plus",
            // ── iPhone SE 1st gen (2016) ──────────────────────────────────
            ["iPhone8,4"]  = "iPhone SE (1st generation)",
            // ── iPhone 6s (2015) ──────────────────────────────────────────
            ["iPhone8,1"]  = "iPhone 6s",
            ["iPhone8,2"]  = "iPhone 6s Plus",
            // ── iPhone 6 (2014) ───────────────────────────────────────────
            ["iPhone7,2"]  = "iPhone 6",
            ["iPhone7,1"]  = "iPhone 6 Plus",
            // ── iPhone 5s (2013) ──────────────────────────────────────────
            ["iPhone6,1"]  = "iPhone 5s",
            ["iPhone6,2"]  = "iPhone 5s",
            // ── iPhone 5c (2013) ──────────────────────────────────────────
            ["iPhone5,3"]  = "iPhone 5c",
            ["iPhone5,4"]  = "iPhone 5c",
            // ── iPhone 5 (2012) ───────────────────────────────────────────
            ["iPhone5,1"]  = "iPhone 5",
            ["iPhone5,2"]  = "iPhone 5",

            // ── iPad Pro M4 (2024) ────────────────────────────────────────
            ["iPad16,3"]   = "iPad Pro 11-inch (M4)",
            ["iPad16,4"]   = "iPad Pro 11-inch (M4)",
            ["iPad16,5"]   = "iPad Pro 13-inch (M4)",
            ["iPad16,6"]   = "iPad Pro 13-inch (M4)",
            // ── iPad Air M2 (2024) ────────────────────────────────────────
            ["iPad14,8"]   = "iPad Air 13-inch (M2)",
            ["iPad14,9"]   = "iPad Air 13-inch (M2)",
            ["iPad14,10"]  = "iPad Air 11-inch (M2)",
            ["iPad14,11"]  = "iPad Air 11-inch (M2)",
            // ── iPad mini 7 (2024) ────────────────────────────────────────
            ["iPad16,1"]   = "iPad mini (7th generation)",
            ["iPad16,2"]   = "iPad mini (7th generation)",
            // ── iPad Pro M2 (2022) ────────────────────────────────────────
            ["iPad14,3"]   = "iPad Pro 11-inch (4th generation)",
            ["iPad14,4"]   = "iPad Pro 11-inch (4th generation)",
            ["iPad14,5"]   = "iPad Pro 12.9-inch (6th generation)",
            ["iPad14,6"]   = "iPad Pro 12.9-inch (6th generation)",
            // ── iPad 10th gen (2022) ──────────────────────────────────────
            ["iPad13,18"]  = "iPad (10th generation)",
            ["iPad13,19"]  = "iPad (10th generation)",
            // ── iPad Air M1 (2022) ────────────────────────────────────────
            ["iPad13,16"]  = "iPad Air (5th generation)",
            ["iPad13,17"]  = "iPad Air (5th generation)",
            // ── iPad mini 6 (2021) ────────────────────────────────────────
            ["iPad14,1"]   = "iPad mini (6th generation)",
            ["iPad14,2"]   = "iPad mini (6th generation)",
            // ── iPad Pro M1 (2021) ────────────────────────────────────────
            ["iPad13,4"]   = "iPad Pro 11-inch (3rd generation)",
            ["iPad13,5"]   = "iPad Pro 11-inch (3rd generation)",
            ["iPad13,6"]   = "iPad Pro 11-inch (3rd generation)",
            ["iPad13,7"]   = "iPad Pro 11-inch (3rd generation)",
            ["iPad13,8"]   = "iPad Pro 12.9-inch (5th generation)",
            ["iPad13,9"]   = "iPad Pro 12.9-inch (5th generation)",
            ["iPad13,10"]  = "iPad Pro 12.9-inch (5th generation)",
            ["iPad13,11"]  = "iPad Pro 12.9-inch (5th generation)",
            // ── iPad 9th gen (2021) ───────────────────────────────────────
            ["iPad12,1"]   = "iPad (9th generation)",
            ["iPad12,2"]   = "iPad (9th generation)",
            // ── iPad Air 4th gen (2020) ───────────────────────────────────
            ["iPad13,1"]   = "iPad Air (4th generation)",
            ["iPad13,2"]   = "iPad Air (4th generation)",
            // ── iPad Pro 2020 ─────────────────────────────────────────────
            ["iPad8,9"]    = "iPad Pro 11-inch (2nd generation)",
            ["iPad8,10"]   = "iPad Pro 11-inch (2nd generation)",
            ["iPad8,11"]   = "iPad Pro 12.9-inch (4th generation)",
            ["iPad8,12"]   = "iPad Pro 12.9-inch (4th generation)",
            // ── iPad 8th gen (2020) ───────────────────────────────────────
            ["iPad11,6"]   = "iPad (8th generation)",
            ["iPad11,7"]   = "iPad (8th generation)",
            // ── iPad mini 5 / iPad Air 3 (2019) ──────────────────────────
            ["iPad11,1"]   = "iPad mini (5th generation)",
            ["iPad11,2"]   = "iPad mini (5th generation)",
            ["iPad11,3"]   = "iPad Air (3rd generation)",
            ["iPad11,4"]   = "iPad Air (3rd generation)",
            // ── iPad Pro 2018 ─────────────────────────────────────────────
            ["iPad8,1"]    = "iPad Pro 11-inch (1st generation)",
            ["iPad8,2"]    = "iPad Pro 11-inch (1st generation)",
            ["iPad8,3"]    = "iPad Pro 11-inch (1st generation)",
            ["iPad8,4"]    = "iPad Pro 11-inch (1st generation)",
            ["iPad8,5"]    = "iPad Pro 12.9-inch (3rd generation)",
            ["iPad8,6"]    = "iPad Pro 12.9-inch (3rd generation)",
            ["iPad8,7"]    = "iPad Pro 12.9-inch (3rd generation)",
            ["iPad8,8"]    = "iPad Pro 12.9-inch (3rd generation)",
            // ── iPad 7th gen (2019) ───────────────────────────────────────
            ["iPad7,11"]   = "iPad (7th generation)",
            ["iPad7,12"]   = "iPad (7th generation)",
            // ── iPad 6th gen (2018) ───────────────────────────────────────
            ["iPad7,5"]    = "iPad (6th generation)",
            ["iPad7,6"]    = "iPad (6th generation)",
            // ── iPad Pro 10.5-inch / 12.9-inch 2nd gen (2017) ────────────
            ["iPad7,3"]    = "iPad Pro 10.5-inch",
            ["iPad7,4"]    = "iPad Pro 10.5-inch",
            ["iPad7,1"]    = "iPad Pro 12.9-inch (2nd generation)",
            ["iPad7,2"]    = "iPad Pro 12.9-inch (2nd generation)",
            // ── iPod touch 7th gen (2019) ─────────────────────────────────
            ["iPod9,1"]    = "iPod touch (7th generation)",
            // ── iPod touch 6th gen (2015) ─────────────────────────────────
            ["iPod7,1"]    = "iPod touch (6th generation)",
            // ── iPod touch 5th gen (2012) ─────────────────────────────────
            ["iPod5,1"]    = "iPod touch (5th generation)",
        };

        // ── Erase ─────────────────────────────────────────────────────────

        /// <summary>
        /// Sends "Erase All Content and Settings" to the device with this serial.
        /// Must be called on the UI thread. Returns null on success, or an error message.
        /// </summary>
        public System.Threading.Tasks.Task<string?> EraseDeviceAsync(string serial)
        {
            IntPtr device = _handleToSerial
                .FirstOrDefault(kv => string.Equals(kv.Value, serial, StringComparison.OrdinalIgnoreCase)).Key;
            if (device == IntPtr.Zero)
                return System.Threading.Tasks.Task.FromResult<string?>("The device is no longer connected.");

            var tcs  = new System.Threading.Tasks.TaskCompletionSource<string?>();
            int sent = 0;
            new Thread(() =>
            {
                try { CF.CFRunLoopGetCurrent(); } catch { }
                try   { tcs.TrySetResult(EraseClient.Erase(device, () => Interlocked.Exchange(ref sent, 1))); }
                catch (Exception ex) { tcs.TrySetResult(ex.Message); }
            })
            { IsBackground = true, Name = "iDeviceInfo-Erase" }.Start();

            // The device reboots as soon as it accepts the command, which can leave the
            // connection hanging; once the request has been sent, a timeout means it started.
            return System.Threading.Tasks.Task.WhenAny(tcs.Task, System.Threading.Tasks.Task.Delay(30000))
                .ContinueWith(t => t.Result == tcs.Task ? tcs.Task.Result
                                 : Volatile.Read(ref sent) == 1 ? null
                                 : "The device did not respond.",
                              System.Threading.Tasks.TaskScheduler.Default);
        }

        // ── Debug dump ────────────────────────────────────────────────────

        public void DumpWithAmdState()
        {
            string lastMsgName = _lastCallbackMsg switch
            {
                AMD.MSG_CONNECTED    => "MSG_CONNECTED",
                AMD.MSG_DISCONNECTED => "MSG_DISCONNECTED",
                AMD.MSG_PAIRED       => "MSG_PAIRED",
                0                    => "(none yet)",
                _                    => $"unknown(0x{_lastCallbackMsg:X})"
            };

            var lines = new List<string>
            {
                $"iDeviceInfo Debug Dump — {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"AMD subscription active:    {_amdSubscription != IntPtr.Zero}",
                $"AMD thread alive:           {_amdThread?.IsAlive}",
                $"AMD thread ID:              {_amdThreadId}",
                $"Using CF RunLoop:           {_usingCFRunLoop}",
                $"CF RunLoop ptr:             0x{_amdRunLoop:X}",
                $"Callback fired count:       {_callbackFireCount}",
                $"Last callback message:      {lastMsgName}",
                $"Last read exception:        {_lastReadException ?? "(none)"}",
                $"Tracked connected devices:  {_connected.Count}",
                $"Callback-reported UDIDs:    {string.Join(", ", _seenUdids.Keys)}",
                $"usbmux USB devices:         {(UsbmuxClient.ListUsbDeviceUdids() is { } mux ? (mux.Count == 0 ? "(none)" : string.Join(", ", mux)) : "(service unreachable)")}",
                $"Health resubscribes:        {_healthResubCount}",
                $"Last AMDevicePair result:   0x{_lastPairResult:X8}",
                $"Pair records unlocked:      {LockdownAccess.FixedCount}",
                $"Pending trust watchers:     {_trustWatchers.Count}",
                ""
            };

            if (_connected.Count == 0)
            {
                lines.Add("No devices currently tracked.");
                lines.Add("(If a device is plugged in, disconnect and reconnect it.)");
            }
            else
            {
                int i = 1;
                foreach (var (_, info) in _connected)
                {
                    lines.Add($"── Device {i++} ───────────────────────────────────────────────");
                    lines.Add($"   DeviceName:    {info.DeviceName}");
                    lines.Add($"   Model:         {info.FullModelName}");
                    lines.Add($"   ProductType:   {info.ProductType}");
                    lines.Add($"   Color:         {(string.IsNullOrEmpty(info.ColorName) ? "(unresolved)" : info.ColorName)}" +
                              $"{(string.IsNullOrEmpty(info.ColorHex) ? "" : " " + info.ColorHex)}");
                    lines.Add($"   ColorRaw:      {(string.IsNullOrEmpty(info.ColorRaw) ? "(keys returned nothing)" : info.ColorRaw)}");
                    lines.Add($"   ColorProbe:    {DeviceColorResolver.LastProbeDebug}");
                    lines.Add($"   StorageGB:     {(info.StorageGB > 0 ? info.StorageGB + "GB" : "N/A")}");
                    lines.Add($"   iOSVersion:    {info.iOSVersion}");
                    lines.Add($"   SerialNumber:  {info.SerialNumber}");
                    lines.Add($"   IMEI:          {info.IMEI}");
                    lines.Add($"   IMEI2:         {info.IMEI2}");
                    lines.Add($"   BatteryLevel:  {info.BatteryLevel}");
                    lines.Add($"   BatteryHealth: {info.BatteryHealth}");
                    lines.Add($"   IsCharging:    {info.IsCharging}");
                    lines.Add($"   UDID:          {info.UDID}");
                    lines.Add("");
                }
            }

            try
            {
                string path = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    "iDeviceInfo_debug.txt");
                System.IO.File.WriteAllLines(path, lines, Encoding.UTF8);
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{path}\"")
                    { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not save debug file:\n{ex.Message}",
                    "iDeviceInfo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ── IDisposable ───────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            // Unsubscribe AMD
            if (_amdSubscription != IntPtr.Zero)
            {
                try { AMD.AMDeviceNotificationUnsubscribe(_amdSubscription); } catch { }
                _amdSubscription = IntPtr.Zero;
            }

            // Stop the CF RunLoop (primary pump)
            if (_amdRunLoop != IntPtr.Zero)
            {
                try { CF.CFRunLoopStop(_amdRunLoop); } catch { }
                _amdRunLoop = IntPtr.Zero;
            }

            // Fallback: stop Win32 message loop on the AMD thread
            if (_amdThreadId != 0)
            {
                try { PostThreadMessage(_amdThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
        }
    }
}
