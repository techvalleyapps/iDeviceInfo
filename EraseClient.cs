using System;
using System.Net;
using System.Text;
using System.Xml.Linq;
using iDeviceInfo.Native;

namespace iDeviceInfo
{
    /// <summary>
    /// Erases all content and settings on a paired device through the
    /// com.apple.mobile.MCInstall lockdown service ("EraseDevice" request) —
    /// the same operation as Settings › General › Transfer or Reset › Erase All Content.
    /// </summary>
    internal static class EraseClient
    {
        private const string Service = "com.apple.mobile.MCInstall";

        /// <summary>
        /// Blocking. Returns null on success or an error message.
        /// <paramref name="onSent"/> runs once the request has been handed to the device.
        /// </summary>
        public static string? Erase(IntPtr device, Action onSent)
        {
            if (AMD.AMDeviceConnect(device) != 0)
                return "Could not connect to the device.";

            IntPtr conn = IntPtr.Zero;
            try
            {
                if (AMD.AMDeviceValidatePairing(device) != 0)
                    return "The device is not trusted. Unlock it and tap \"Trust\", then try again.";
                if (AMD.AMDeviceStartSession(device) != 0)
                    return "Could not open a session with the device. Unlock it and try again.";

                IntPtr name = CF.ToCFString(Service);
                int r;
                try { r = AMD.AMDeviceSecureStartService(device, name, IntPtr.Zero, out conn); }
                finally { CF.CFRelease(name); }
                try { AMD.AMDeviceStopSession(device); } catch { }

                if (r != 0 || conn == IntPtr.Zero)
                    return $"The device refused the erase service (error 0x{r:X}).";

                string request =
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
                    "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">" +
                    "<plist version=\"1.0\"><dict>" +
                    "<key>RequestType</key><string>EraseDevice</string>" +
                    "<key>PreserveDataPlan</key><false/>" +
                    "<key>DisallowProximitySetup</key><false/>" +
                    "</dict></plist>";
                byte[] body   = Encoding.UTF8.GetBytes(request);
                byte[] packet = new byte[4 + body.Length];
                Buffer.BlockCopy(BitConverter.GetBytes(IPAddress.HostToNetworkOrder(body.Length)), 0, packet, 0, 4);
                Buffer.BlockCopy(body, 0, packet, 4, body.Length);

                if (AMD.AMDServiceConnectionSend(conn, packet, (UIntPtr)packet.Length) == UIntPtr.Zero)
                    return "Could not send the erase command to the device.";
                onSent();

                // The device usually acknowledges and then reboots; a dropped connection
                // right after sending also means the erase has started.
                byte[] header = DiagnosticsRelayClient.ReceiveExact(conn, 4);
                if (header.Length != 4) return null;
                int len = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header, 0));
                if (len <= 0 || len > 1024 * 1024) return null;
                byte[] resp = DiagnosticsRelayClient.ReceiveExact(conn, len);

                return ParseError(Encoding.UTF8.GetString(resp));
            }
            finally
            {
                if (conn != IntPtr.Zero)
                    try { AMD.AMDServiceConnectionInvalidate(conn); } catch { }
                try { AMD.AMDeviceDisconnect(device); } catch { }
            }
        }

        /// <summary>Returns null for "Acknowledged" or an unreadable reply, else the error text.</summary>
        private static string? ParseError(string xml)
        {
            if (!xml.TrimStart().StartsWith("<", StringComparison.Ordinal)) return null;
            try
            {
                var doc = XDocument.Parse(xml);
                string? status = null, description = null;
                foreach (var k in doc.Descendants("key"))
                {
                    var v = k.ElementsAfterSelf().FirstOrDefault();
                    if (v == null) continue;
                    if (k.Value == "Status") status = v.Value;
                    else if (description == null && (k.Value == "ErrorDescription" ||
                                                      k.Value == "LocalizedDescription" ||
                                                      k.Value == "USEnglishDescription"))
                        description = v.Value;
                }
                if (status == null || status == "Acknowledged") return null;
                return description ?? $"The device rejected the erase ({status}).";
            }
            catch { return null; }
        }
    }
}
