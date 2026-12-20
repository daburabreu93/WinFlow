using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace MacBar.Services;

public class WifiNetworkInfo
{
    public string Ssid { get; set; } = "";
    public int SignalPercent { get; set; }
    public string Authentication { get; set; } = "";
    public bool IsSecured => !Authentication.Contains("Open", StringComparison.OrdinalIgnoreCase) &&
                             !Authentication.Contains("Abierta", StringComparison.OrdinalIgnoreCase);
    public bool IsConnected { get; set; }
    public bool IsSavedProfile { get; set; }
}

public class NetworkSnapshot
{
    public bool IsConnected { get; set; }
    public bool IsWifi { get; set; }
    public string ActiveName { get; set; } = "Sin conexión";
    public string LocalIp { get; set; } = "—";
    public int ActiveSignalPercent { get; set; }
    public List<WifiNetworkInfo> NearbyNetworks { get; set; } = [];
}

public static class NetworkWifiService
{
    public static Task<NetworkSnapshot> ScanAsync()
    {
        return Task.Run(() =>
        {
            var snap = new NetworkSnapshot();

            // 1. Local IP & active interface
            try
            {
                var upIfaces = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .ToList();

                var wifi = upIfaces.FirstOrDefault(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
                var eth = upIfaces.FirstOrDefault(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet);
                var primary = wifi ?? eth ?? upIfaces.FirstOrDefault();

                if (primary is not null)
                {
                    snap.IsConnected = true;
                    snap.IsWifi = primary.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                    snap.ActiveName = primary.Name;
                    var ip = primary.GetIPProperties().UnicastAddresses
                        .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                    if (ip is not null)
                        snap.LocalIp = ip.Address.ToString();
                }
            }
            catch { }

            // 2. Current connected Wi-Fi SSID & signal
            string connectedSsid = "";
            string ifaceOut = RunNetsh("wlan show interfaces");
            if (!string.IsNullOrEmpty(ifaceOut))
            {
                foreach (string rawLine in ifaceOut.Split('\n'))
                {
                    string line = rawLine.Trim();
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string key = line[..colon].Trim();
                    string val = line[(colon + 1)..].Trim();

                    if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase))
                    {
                        connectedSsid = val;
                    }
                    else if ((key.Contains("Signal", StringComparison.OrdinalIgnoreCase) ||
                              key.Contains("Se", StringComparison.OrdinalIgnoreCase)) &&
                             val.EndsWith('%'))
                    {
                        if (int.TryParse(val.TrimEnd('%'), out int sig))
                            snap.ActiveSignalPercent = sig;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(connectedSsid))
            {
                snap.IsConnected = true;
                snap.IsWifi = true;
                snap.ActiveName = connectedSsid;
            }

            // 3. Saved Wi-Fi profiles
            var savedProfiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string profilesOut = RunNetsh("wlan show profiles");
            foreach (string rawLine in profilesOut.Split('\n'))
            {
                int colon = rawLine.IndexOf(':');
                if (colon > 0 && (rawLine.Contains("Perfil", StringComparison.OrdinalIgnoreCase) ||
                                  rawLine.Contains("Profile", StringComparison.OrdinalIgnoreCase)))
                {
                    string prof = rawLine[(colon + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(prof))
                        savedProfiles.Add(prof);
                }
            }

            // 4. Nearby visible Wi-Fi networks
            string netOut = RunNetsh("wlan show networks mode=bssid");
            var bySsid = new Dictionary<string, WifiNetworkInfo>(StringComparer.OrdinalIgnoreCase);
            WifiNetworkInfo? current = null;

            foreach (string rawLine in netOut.Split('\n'))
            {
                string line = rawLine.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string key = line[..colon].Trim();
                string val = line[(colon + 1)..].Trim();

                if (Regex.IsMatch(key, @"^SSID\s+\d+$", RegexOptions.IgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        if (!bySsid.TryGetValue(val, out current))
                        {
                            current = new WifiNetworkInfo
                            {
                                Ssid = val,
                                IsConnected = val.Equals(connectedSsid, StringComparison.OrdinalIgnoreCase),
                                IsSavedProfile = savedProfiles.Contains(val)
                            };
                            bySsid[val] = current;
                        }
                    }
                    else
                    {
                        current = null;
                    }
                }
                else if (current is not null)
                {
                    if (key.Contains("Autentic", StringComparison.OrdinalIgnoreCase) ||
                        key.Contains("Authenticat", StringComparison.OrdinalIgnoreCase))
                    {
                        current.Authentication = val;
                    }
                    else if (val.EndsWith('%') && int.TryParse(val.TrimEnd('%'), out int sig))
                    {
                        if (sig > current.SignalPercent)
                            current.SignalPercent = sig;
                    }
                }
            }

            // Ensure currently connected SSID appears at the top even if scan was cached
            if (!string.IsNullOrWhiteSpace(connectedSsid) && !bySsid.ContainsKey(connectedSsid))
            {
                bySsid[connectedSsid] = new WifiNetworkInfo
                {
                    Ssid = connectedSsid,
                    SignalPercent = snap.ActiveSignalPercent,
                    IsConnected = true,
                    IsSavedProfile = true
                };
            }

            snap.NearbyNetworks = bySsid.Values
                .OrderByDescending(n => n.IsConnected)
                .ThenByDescending(n => n.IsSavedProfile)
                .ThenByDescending(n => n.SignalPercent)
                .ToList();

            return snap;
        });
    }

    public static Task<bool> ConnectSavedAsync(string ssid)
    {
        return Task.Run(() =>
        {
            string escaped = ssid.Replace("\"", "\\\"");
            string output = RunNetsh($"wlan connect name=\"{escaped}\" ssid=\"{escaped}\"");
            return !output.Contains("error", StringComparison.OrdinalIgnoreCase) &&
                   !output.Contains("no se encuentra", StringComparison.OrdinalIgnoreCase) &&
                   !output.Contains("not found", StringComparison.OrdinalIgnoreCase);
        });
    }

    public static Task<bool> ConnectWithPasswordAsync(string ssid, string password)
    {
        return Task.Run(() =>
        {
            string tempXml = Path.Combine(Path.GetTempPath(), $"winflow_wifi_{Guid.NewGuid():N}.xml");
            try
            {
                string safeSsid = SecurityElement.Escape(ssid) ?? ssid;
                string safePass = SecurityElement.Escape(password) ?? password;
                string xml = $"""
                    <?xml version="1.0"?>
                    <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
                      <name>{safeSsid}</name>
                      <SSIDConfig><SSID><name>{safeSsid}</name></SSID></SSIDConfig>
                      <connectionType>ESS</connectionType>
                      <connectionMode>auto</connectionMode>
                      <MSM>
                        <security>
                          <authEncryption>
                            <authentication>WPA2PSK</authentication>
                            <encryption>AES</encryption>
                            <useOneX>false</useOneX>
                          </authEncryption>
                          <sharedKey>
                            <keyType>passPhrase</keyType>
                            <protected>false</protected>
                            <keyMaterial>{safePass}</keyMaterial>
                          </sharedKey>
                        </security>
                      </MSM>
                    </WLANProfile>
                    """;

                File.WriteAllText(tempXml, xml, Encoding.UTF8);
                RunNetsh($"wlan add profile filename=\"{tempXml}\" user=current");
                string escaped = ssid.Replace("\"", "\\\"");
                string res = RunNetsh($"wlan connect name=\"{escaped}\" ssid=\"{escaped}\"");
                return !res.Contains("error", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
            finally
            {
                try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
            }
        });
    }

    public static Task DisconnectAsync()
    {
        return Task.Run(() => RunNetsh("wlan disconnect"));
    }

    private static string RunNetsh(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var proc = Process.Start(psi);
            if (proc is null) return "";
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return output;
        }
        catch
        {
            return "";
        }
    }
}
