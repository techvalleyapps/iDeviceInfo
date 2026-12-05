using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace iDeviceInfo
{
    /// <summary>
    /// Asks the Apple Mobile Device Service (usbmuxd, 127.0.0.1:27015) directly which
    /// devices it currently sees. Used as a ground truth to notice when the
    /// MobileDevice.dll notification subscription has silently stopped delivering events.
    /// </summary>
    internal static class UsbmuxClient
    {
        private const int Port = 27015;

        /// <summary>
        /// Returns the normalized UDIDs of USB-connected devices, or null if the
        /// service could not be queried.
        /// </summary>
        public static List<string>? ListUsbDeviceUdids()
        {
            try
            {
                using var client = new TcpClient();
                if (!client.ConnectAsync("127.0.0.1", Port).Wait(1500) || !client.Connected)
                    return null;
                client.ReceiveTimeout = 3000;
                client.SendTimeout    = 3000;
                var stream = client.GetStream();

                string request =
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" " +
                    "\"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">" +
                    "<plist version=\"1.0\"><dict>" +
                    "<key>MessageType</key><string>ListDevices</string>" +
                    "<key>ClientVersionString</key><string>iDeviceInfo</string>" +
                    "<key>ProgName</key><string>iDeviceInfo</string>" +
                    "<key>kLibUSBMuxVersion</key><integer>3</integer>" +
                    "</dict></plist>";
                byte[] body = Encoding.UTF8.GetBytes(request);

                // usbmux header (little-endian): length, version=1 (plist), type=8 (plist msg), tag
                byte[] header = new byte[16];
                BitConverter.GetBytes(16 + body.Length).CopyTo(header, 0);
                BitConverter.GetBytes(1).CopyTo(header, 4);
                BitConverter.GetBytes(8).CopyTo(header, 8);
                BitConverter.GetBytes(1).CopyTo(header, 12);
                stream.Write(header, 0, header.Length);
                stream.Write(body, 0, body.Length);

                byte[] respHeader = ReadExact(stream, 16);
                int length = BitConverter.ToInt32(respHeader, 0) - 16;
                if (length <= 0 || length > 4 * 1024 * 1024) return null;
                string xml = Encoding.UTF8.GetString(ReadExact(stream, length));

                var result = new List<string>();
                var doc = XDocument.Parse(xml);
                foreach (var props in PlistDicts(doc, "Properties"))
                {
                    string? type   = PlistString(props, "ConnectionType");
                    string? serial = PlistString(props, "SerialNumber");
                    if (serial != null && string.Equals(type, "USB", StringComparison.OrdinalIgnoreCase))
                        result.Add(NormalizeUdid(serial));
                }
                return result;
            }
            catch
            {
                return null;
            }
        }

        public static string NormalizeUdid(string udid)
            => udid.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();

        private static byte[] ReadExact(NetworkStream stream, int length)
        {
            byte[] buf = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = stream.Read(buf, read, length - read);
                if (n <= 0) throw new SocketException();
                read += n;
            }
            return buf;
        }

        private static IEnumerable<XElement> PlistDicts(XDocument doc, string key)
        {
            foreach (var k in doc.Descendants("key"))
            {
                if (k.Value != key) continue;
                if (k.ElementsAfterSelf().FirstOrDefault() is XElement { Name.LocalName: "dict" } d)
                    yield return d;
            }
        }

        private static string? PlistString(XElement dict, string key)
        {
            foreach (var k in dict.Elements("key"))
            {
                if (k.Value != key) continue;
                var v = k.ElementsAfterSelf().FirstOrDefault();
                return v?.Value;
            }
            return null;
        }
    }
}
