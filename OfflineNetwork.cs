// The network settings of a Windows that is not running, for the Network page of Registry & policies: the hosts
// file (with entries that block or redirect update and security sites flagged), the proxy of every account and of
// the machine (WinHTTP), and each adapter's fixed IP address and DNS servers. Every change is journaled (undo) and
// the hives / hosts file are backed up first, like the rest of the window.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DriveCloner
{
    internal sealed class HostsEntry
    {
        public int Line;                 // index in the file's lines
        public string Ip = "", Host = "", Note = "";
        public bool Suspicious;
    }

    internal sealed class ProxySetting
    {
        public HiveInfo Hive;            // null: the machine (WinHTTP)
        public string Who = "", Server = "", AutoConfig = "";
        public bool Enabled;
        public bool Set { get { return Enabled || AutoConfig.Length > 0; } }
        public string Text
        {
            get
            {
                if (!Set) return "No proxy";
                List<string> p = new List<string>();
                if (Enabled) p.Add(Server.Length > 0 ? Server : "on");
                if (AutoConfig.Length > 0) p.Add("script " + AutoConfig);
                return string.Join(", ", p.ToArray());
            }
        }
    }

    internal sealed class OfflineAdapter
    {
        public string Guid = "", Name = "", Ip = "", Gateway = "", Dns = "";
        public bool Dhcp = true;
        public bool Changed { get { return !Dhcp || Dns.Length > 0; } }
        public string Text
        {
            get
            {
                string a = Dhcp ? "Automatic address" : "Fixed address " + (Ip.Length > 0 ? Ip : "(none)") + (Gateway.Length > 0 ? ", gateway " + Gateway : "");
                return a + (Dns.Length > 0 ? ", DNS " + Dns : ", automatic DNS");
            }
        }
    }

    internal static class OfflineNetwork
    {
        public const string InetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
        public const string Connections = InetSettings + @"\Connections";
        private const string AdapterClass = @"Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}";

        // What Windows ships.
        public const string DefaultHosts =
            "# Copyright (c) 1993-2009 Microsoft Corp.\r\n#\r\n" +
            "# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.\r\n#\r\n" +
            "# This file contains the mappings of IP addresses to host names. Each\r\n" +
            "# entry should be kept on an individual line. The IP address should\r\n" +
            "# be placed in the first column followed by the corresponding host name.\r\n" +
            "# The IP address and the host name should be separated by at least one\r\n# space.\r\n#\r\n" +
            "# Additionally, comments (such as these) may be inserted on individual\r\n" +
            "# lines or following the machine name denoted by a '#' symbol.\r\n#\r\n" +
            "# For example:\r\n#\r\n" +
            "#      102.54.94.97     rhino.acme.com          # source server\r\n" +
            "#       38.25.63.10     x.acme.com              # x client host\r\n\r\n" +
            "# localhost name resolution is handled within DNS itself.\r\n" +
            "#\t127.0.0.1       localhost\r\n#\t::1             localhost\r\n";

        // Sites malware cuts off so Windows can't update or clean itself.
        private static readonly string[] Guarded =
        {
            "microsoft.com", "windowsupdate", "windows.com", "live.com", "msftncsi", "msedge.net", "bing.com", "office.com",
            "google.", "kaspersky", "eset", "avast", "avg.com", "mcafee", "norton", "symantec", "malwarebytes", "bitdefender",
            "sophos", "trendmicro", "f-secure", "virustotal", "clamav", "emsisoft", "drweb", "pandasecurity", "avira", "github"
        };

        public static string HostsPath(OfflineWindows w) { return w.MapPath(@"C:\Windows\System32\drivers\etc\hosts"); }

        public static string[] HostsLines(OfflineWindows w)
        {
            string f = HostsPath(w);
            if (f == null || !File.Exists(f)) return new string[0];
            return File.ReadAllText(f, Encoding.Default).Replace("\r\n", "\n").Split('\n');
        }

        public static List<HostsEntry> Hosts(OfflineWindows w)
        {
            List<HostsEntry> l = new List<HostsEntry>();
            string[] lines = HostsLines(w);
            for (int i = 0; i < lines.Length; i++)
            {
                string s = lines[i];
                int hash = s.IndexOf('#');
                if (hash >= 0) s = s.Substring(0, hash);
                string[] p = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 2) continue;
                for (int k = 1; k < p.Length; k++)
                {
                    HostsEntry e = new HostsEntry { Line = i, Ip = p[0], Host = p[k] };
                    string host = e.Host.ToLowerInvariant();
                    bool blackhole = e.Ip == "0.0.0.0" || e.Ip == "127.0.0.1" || e.Ip == "::1" || e.Ip == "::";
                    if (host == "localhost") e.Note = "This PC";
                    else
                        foreach (string g in Guarded)
                            if (host.Contains(g))
                            {
                                e.Suspicious = true;
                                e.Note = blackhole ? "Blocked: stops updates or virus scanners" : "Sent to another server";
                                break;
                            }
                    if (e.Note.Length == 0) e.Note = blackhole ? "Blocked" : "Fixed address";
                    l.Add(e);
                }
            }
            return l;
        }

        // Deletes the lines of these entries (a line with several names goes as a whole).
        public static void RemoveHosts(OfflineWindows w, ICollection<HostsEntry> entries)
        {
            string[] lines = HostsLines(w);
            HashSet<int> drop = new HashSet<int>();
            foreach (HostsEntry e in entries) drop.Add(e.Line);
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                if (drop.Contains(i)) continue;
                if (i == lines.Length - 1 && lines[i].Length == 0) break;
                sb.Append(lines[i]).Append("\r\n");
            }
            w.WriteFile(HostsPath(w), Encoding.Default.GetBytes(sb.ToString()), entries.Count == 1 ? "Remove a hosts entry" : "Remove " + entries.Count + " hosts entries");
        }

        public static void ResetHosts(OfflineWindows w)
        {
            w.WriteFile(HostsPath(w), Encoding.ASCII.GetBytes(DefaultHosts), "Reset the hosts file");
        }

        // ---- proxy ----

        public static List<ProxySetting> Proxies(OfflineWindows w)
        {
            List<ProxySetting> l = new List<ProxySetting>();
            foreach (HiveInfo h in w.Hives)
            {
                if (h.Kind != HiveKind.User && h.Kind != HiveKind.DefaultUser) continue;
                ProxySetting p = new ProxySetting { Hive = h, Who = h.Kind == HiveKind.DefaultUser ? "New accounts" : h.UserName };
                try
                {
                    p.Enabled = w.Dword(h, InetSettings, "ProxyEnable") == 1;
                    p.Server = w.String(h, InetSettings, "ProxyServer") ?? "";
                    p.AutoConfig = w.String(h, InetSettings, "AutoConfigURL") ?? "";
                }
                catch (Exception) { continue; }
                l.Add(p);
            }
            HiveInfo sw = w.Hive(HiveKind.Software);
            ProxySetting m = new ProxySetting { Who = "Windows services (WinHTTP)" };
            RegVal win = sw == null ? null : w.Get(sw, @"Microsoft\Windows\CurrentVersion\Internet Settings\Connections", "WinHttpSettings");
            string server;
            if (win != null && WinHttpProxy(win.Data, out server)) { m.Enabled = true; m.Server = server; }
            l.Add(m);
            return l;
        }

        // WINHTTP_PROXY_INFO as netsh stores it: version, counter, flags (bit 2 = proxy), then the proxy string.
        public static bool WinHttpProxy(byte[] b, out string server)
        {
            server = "";
            if (b == null || b.Length < 16) return false;
            int flags = BitConverter.ToInt32(b, 8);
            if ((flags & 2) == 0) return false;
            int len = BitConverter.ToInt32(b, 12);
            if (len > 0 && 16 + len <= b.Length) server = Encoding.ASCII.GetString(b, 16, len);
            return true;
        }

        public static readonly byte[] WinHttpDirect = { 0x18, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

        // No proxy for this account (or the machine): keeps "automatically detect settings" as it was.
        public static void RemoveProxy(OfflineWindows w, ProxySetting p)
        {
            if (p.Hive == null)
            {
                HiveInfo sw = w.Hive(HiveKind.Software);
                w.Set(sw, @"Microsoft\Windows\CurrentVersion\Internet Settings\Connections", RegVal.Bin("WinHttpSettings", (byte[])WinHttpDirect.Clone()));
                return;
            }
            HiveInfo h = p.Hive;
            if (w.Dword(h, InetSettings, "ProxyEnable") != null) w.Set(h, InetSettings, RegVal.Dword("ProxyEnable", 0));
            w.DeleteValue(h, InetSettings, "AutoConfigURL");
            // The same switches in the binary settings Windows reads first: byte 8, 1 direct | 2 proxy | 4 script | 8 detect.
            foreach (string n in new[] { "DefaultConnectionSettings", "SavedLegacySettings" })
            {
                RegVal v = w.Get(h, Connections, n);
                if (v == null || v.Data.Length < 9) continue;
                byte[] d = (byte[])v.Data.Clone();
                byte nf = (byte)((d[8] & 8) | 1);
                if (nf == d[8]) continue;
                d[8] = nf;
                w.Set(h, Connections, RegVal.Bin(n, d));
            }
        }

        // ---- adapters ----

        private static string Tcpip(OfflineWindows w) { return w.Ccs + @"\Services\Tcpip\Parameters"; }

        public static List<OfflineAdapter> Adapters(OfflineWindows w)
        {
            List<OfflineAdapter> l = new List<OfflineAdapter>();
            HiveInfo sys = w.Hive(HiveKind.System);
            string ifs = Tcpip(w) + @"\Interfaces";
            if (!w.KeyExists(sys, ifs)) return l;
            foreach (string g in w.SubKeys(sys, ifs))
            {
                string p = ifs + "\\" + g;
                string name = w.String(sys, w.Ccs + "\\" + AdapterClass + "\\" + g + @"\Connection", "Name");
                if (string.IsNullOrEmpty(name)) continue;   // tunnels and filters, not a network adapter you can see
                OfflineAdapter a = new OfflineAdapter { Guid = g, Name = name };
                a.Dhcp = w.Dword(sys, p, "EnableDHCP") != 0;
                a.Ip = Joined(w.Get(sys, p, "IPAddress"));
                a.Gateway = Joined(w.Get(sys, p, "DefaultGateway"));
                a.Dns = (w.String(sys, p, "NameServer") ?? "").Trim().Replace(",", ", ");
                if (a.Ip == "0.0.0.0") a.Ip = "";
                l.Add(a);
            }
            l.Sort(delegate(OfflineAdapter a, OfflineAdapter b) { return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); });
            return l;
        }

        // DNS servers set for all adapters (Tcpip\Parameters NameServer), or "".
        public static string GlobalDns(OfflineWindows w)
        {
            return (w.String(w.Hive(HiveKind.System), Tcpip(w), "NameServer") ?? "").Trim().Replace(",", ", ");
        }

        private static string Joined(RegVal v)
        {
            if (v == null) return "";
            if (v.Type == RegVal.MULTI_SZ)
            {
                List<string> l = new List<string>();
                foreach (string s in v.AsMulti()) if (s.Trim().Length > 0) l.Add(s.Trim());
                return string.Join(", ", l.ToArray());
            }
            return (v.AsString() ?? "").Trim();
        }

        // Address and DNS from the network again (DHCP), like "Obtain an IP address automatically".
        public static void MakeAutomatic(OfflineWindows w, OfflineAdapter a)
        {
            HiveInfo sys = w.Hive(HiveKind.System);
            string p = Tcpip(w) + @"\Interfaces\" + a.Guid;
            w.Batch(a.Name + ": automatic address and DNS", w.ShortPath(sys, p), delegate
            {
                w.Set(sys, p, RegVal.Dword("EnableDHCP", 1));
                if (w.Get(sys, p, "NameServer") != null) w.Set(sys, p, RegVal.Str("NameServer", ""));
                w.DeleteValue(sys, p, "DefaultGateway");
                w.DeleteValue(sys, p, "DefaultGatewayMetric");
            });
            a.Dhcp = true; a.Dns = ""; a.Gateway = "";
        }

        public static void ClearGlobalDns(OfflineWindows w)
        {
            HiveInfo sys = w.Hive(HiveKind.System);
            if (w.Get(sys, Tcpip(w), "NameServer") != null) w.Set(sys, Tcpip(w), RegVal.Str("NameServer", ""));
        }

        // Everything back to how Windows comes: default hosts file, no proxy anywhere, automatic address and DNS.
        public static void ResetAll(OfflineWindows w)
        {
            w.Batch("Reset network settings", "Network", delegate
            {
                if (Hosts(w).Exists(delegate(HostsEntry e) { return e.Host != "localhost"; })) ResetHosts(w);
                foreach (ProxySetting p in Proxies(w)) if (p.Set) RemoveProxy(w, p);
                foreach (OfflineAdapter a in Adapters(w)) if (a.Changed) MakeAutomatic(w, a);
                ClearGlobalDns(w);
            });
        }
    }
}
