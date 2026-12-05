using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;

namespace iDeviceInfo.Native
{
    /// <summary>
    /// The Apple Mobile Device Service runs as LOCAL SERVICE and saves a new pairing by
    /// writing "&lt;udid&gt;.plist.tmp" and swapping it over "&lt;udid&gt;.plist". Pair records
    /// written by tools running as administrator (e.g. 3uTools) are owned by Administrators
    /// and only readable by everyone else, so the service cannot replace them. After a device
    /// is erased or forgets this PC, re-pairing then never completes and the device stays
    /// "untrusted" until such a tool is opened and pairs it itself.
    ///
    /// This app already runs elevated, so it grants LOCAL SERVICE modify access on the
    /// records, letting the Apple service save new pairings normally.
    /// </summary>
    internal static class LockdownAccess
    {
        private const string LockdownDir = @"C:\ProgramData\Apple\Lockdown";

        private static readonly SecurityIdentifier LocalService =
            new(WellKnownSidType.LocalServiceSid, null);

        private static readonly object Gate = new();
        private static DateTime _lastRun = DateTime.MinValue;

        /// <summary>Total records fixed since start (for the debug dump).</summary>
        public static int FixedCount { get; private set; }

        /// <summary>Grants access on every record that needs it. Throttled; safe to call often.</summary>
        public static void EnsureServiceCanWrite(bool force = false)
        {
            lock (Gate)
            {
                if (!force && DateTime.UtcNow - _lastRun < TimeSpan.FromSeconds(30)) return;
                _lastRun = DateTime.UtcNow;

                if (!Directory.Exists(LockdownDir)) return;

                string[] files;
                try { files = Directory.GetFiles(LockdownDir, "*.plist"); }
                catch { return; }

                foreach (string path in files)
                {
                    try
                    {
                        var file = new FileInfo(path);
                        FileSecurity acl = file.GetAccessControl();
                        bool hasAccess = acl
                            .GetAccessRules(true, true, typeof(SecurityIdentifier))
                            .Cast<FileSystemAccessRule>()
                            .Any(r => r.AccessControlType == AccessControlType.Allow &&
                                      LocalService.Equals(r.IdentityReference) &&
                                      (r.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify);
                        if (hasAccess) continue;

                        acl.AddAccessRule(new FileSystemAccessRule(
                            LocalService, FileSystemRights.Modify, AccessControlType.Allow));
                        file.SetAccessControl(acl);
                        FixedCount++;
                    }
                    catch
                    {
                        // Not elevated or file in use: skip, try again later.
                    }
                }
            }
        }
    }
}
