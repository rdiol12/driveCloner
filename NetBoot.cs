using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace DriveCloner
{
    // One PC that asked to network boot.
    internal sealed class NetClient
    {
        public string Mac = "", Arch = "", Ip = "", Stage = "";
        public int Percent = -1;
        public DateTime Seen;
    }

    // Network boot (PXE) of the rescue ISO, so a PC on the same network can start it with no USB stick.
    //
    // The booting is done by proven free tools: iPXE (GPL) and wimboot (GPL), both Microsoft-signed through iPXE's own
    // shim, so it works with Secure Boot on. This PC only points PCs at them: it answers PXE requests as a "proxyDHCP"
    // server - the router keeps handing out addresses; this server never gives one out and ignores everything that is
    // not a PXE boot request (the same design as pixiecore and dnsmasq's proxy mode) - and serves iPXE over TFTP and the
    // rescue image (wimboot, BCD, boot.sdi, boot.wim from the ISO) over HTTP, which is much faster than TFTP.
    //
    //   PC firmware --DHCP--> router (address) + this PC (boot file: iPXE)  --TFTP--> iPXE
    //   iPXE        --DHCP--> router + this PC (http://this-pc/boot.ipxe)   --HTTP--> wimboot + boot.wim -> WinPE
    internal static class NetBoot
    {
        public const string IpxeUrl = "https://github.com/ipxe/ipxe/releases/latest/download/ipxeboot.tar.gz";
        public const string WimbootUrl = "https://github.com/ipxe/wimboot/releases/latest/download/wimboot";
        public const string FirewallRule = "DriveCloner network boot";

        public static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"DriveCloner\NetBoot"); }
        }
        public static string TftpRoot { get { return Path.Combine(Folder, "tftp"); } }
        public static string HttpRoot { get { return Path.Combine(Folder, "http"); } }

        public static bool HasLoaders()
        {
            return File.Exists(Path.Combine(TftpRoot, @"x86_64-sb\snponly-shim.efi")) && File.Exists(Path.Combine(TftpRoot, @"x86_64\undionly.kpxe")) &&
                   File.Exists(Path.Combine(HttpRoot, "wimboot"));
        }

        // Downloads iPXE's official signed build (about 12 MB) and wimboot.
        public static void EnsureLoaders(Action<string> status, Func<bool> cancel)
        {
            if (HasLoaders()) return;
            Directory.CreateDirectory(TftpRoot); Directory.CreateDirectory(HttpRoot);
            string tgz = Path.Combine(Folder, "ipxeboot.tar.gz");
            try
            {
                status("Downloading iPXE (signed for Secure Boot)...");
                ToolStore.Download(IpxeUrl, tgz, null, cancel);
                status("Unpacking iPXE...");
                ExtractTarGz(tgz, TftpRoot, "ipxeboot/");
                status("Downloading wimboot...");
                ToolStore.Download(WimbootUrl, Path.Combine(HttpRoot, "wimboot"), null, cancel);
                File.WriteAllText(Path.Combine(Folder, "SOURCES.txt"),
                    "iPXE (https://ipxe.org, GNU GPL v2) from " + IpxeUrl + "\r\nwimboot (https://ipxe.org/wimboot, GNU GPL v2) from " + WimbootUrl +
                    "\r\nBoth downloaded unmodified by DriveCloner. Source code: https://github.com/ipxe/ipxe and https://github.com/ipxe/wimboot\r\n");
            }
            finally { try { File.Delete(tgz); } catch (Exception) { } }
            if (!HasLoaders()) throw new IOException("the iPXE download did not have the expected files.");
        }

        // A minimal reader for the ustar archive iPXE ships: plain files, folders and symbolic links (which become copies,
        // because the TFTP server serves files by name). strip is a leading folder to drop.
        public static void ExtractTarGz(string tgz, string dest, string strip)
        {
            List<KeyValuePair<string, string>> links = new List<KeyValuePair<string, string>>();
            using (FileStream fs = File.OpenRead(tgz))
            using (GZipStream gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                byte[] h = new byte[512];
                while (ReadFull(gz, h, 512))
                {
                    if (h[0] == 0) break;
                    string name = Field(h, 0, 100), prefix = Field(h, 345, 155);
                    if (prefix.Length > 0) name = prefix + "/" + name;
                    long size = Convert.ToInt64(Field(h, 124, 12).Trim().Length == 0 ? "0" : Field(h, 124, 12).Trim(), 8);
                    char type = (char)h[156];
                    string link = Field(h, 157, 100);
                    if (name.StartsWith("./")) name = name.Substring(2);
                    if (strip != null && name.StartsWith(strip)) name = name.Substring(strip.Length);
                    string rel = name.Replace('/', '\\').Trim('\\');
                    bool safe = rel.Length > 0 && rel.IndexOf("..", StringComparison.Ordinal) < 0 && !Path.IsPathRooted(rel);
                    string full = safe ? Path.Combine(dest, rel) : null;
                    if (type == '5') { if (safe) Directory.CreateDirectory(full); }
                    else if (type == '2') { if (safe) links.Add(new KeyValuePair<string, string>(rel, link)); }
                    else if (type == '0' || type == '\0')
                    {
                        Stream outS = safe ? (Stream)new FileStream(EnsureDir(full), FileMode.Create, FileAccess.Write) : Stream.Null;
                        using (outS) Copy(gz, outS, size);
                    }
                    else Copy(gz, Stream.Null, size);
                    long pad = (512 - size % 512) % 512;
                    if (type != '5' && type != '2' && pad > 0) Copy(gz, Stream.Null, pad);
                }
            }
            // Links may point at links; a few passes settle them.
            for (int pass = 0; pass < 4 && links.Count > 0; pass++)
            {
                List<KeyValuePair<string, string>> left = new List<KeyValuePair<string, string>>();
                foreach (KeyValuePair<string, string> l in links)
                {
                    string target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.Combine(dest, l.Key)), l.Value.Replace('/', '\\')));
                    if (!target.StartsWith(Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(target)) File.Copy(target, EnsureDir(Path.Combine(dest, l.Key)), true);
                    else if (Directory.Exists(target)) ToolStore.CopyFolder(target, Path.Combine(dest, l.Key));
                    else left.Add(l);
                }
                links = left;
            }
        }

        private static string EnsureDir(string file) { Directory.CreateDirectory(Path.GetDirectoryName(file)); return file; }

        private static string Field(byte[] h, int at, int len)
        {
            int n = 0;
            while (n < len && h[at + n] != 0) n++;
            return Encoding.ASCII.GetString(h, at, n);
        }

        private static bool ReadFull(Stream s, byte[] buf, int len)
        {
            int got = 0;
            while (got < len) { int n = s.Read(buf, got, len - got); if (n <= 0) return false; got += n; }
            return true;
        }

        private static void Copy(Stream from, Stream to, long len)
        {
            byte[] buf = new byte[65536];
            while (len > 0)
            {
                int n = from.Read(buf, 0, (int)Math.Min(buf.Length, len));
                if (n <= 0) throw new IOException("The iPXE archive is cut short.");
                to.Write(buf, 0, n);
                len -= n;
            }
        }

        // ---- the rescue image ---------------------------------------------------------------------------------------

        public static string ImageInfoFile { get { return Path.Combine(HttpRoot, "image.txt"); } }

        // "C:\...\DriveClonerPE.iso|<size>|<date>|<amd64 or arm64>" for the image now served, or null.
        public static string[] PreparedImage()
        {
            try
            {
                if (!File.Exists(Path.Combine(HttpRoot, "boot.wim")) || !File.Exists(ImageInfoFile)) return null;
                string[] p = File.ReadAllText(ImageInfoFile).Trim().Split('|');
                return p.Length >= 4 ? p : null;
            }
            catch (Exception) { return null; }
        }

        // Copies BCD, boot.sdi and boot.wim out of a rescue ISO (ours, a Win10XPE build, or any WinPE ISO).
        public static void PrepareImage(string iso, Action<string> status, Func<bool> cancel)
        {
            FileInfo fi = new FileInfo(iso);
            Directory.CreateDirectory(HttpRoot);
            status("Opening " + fi.Name + "...");
            string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string q = iso.Replace("'", "''");
            StringBuilder o = new StringBuilder();
            ToolStore.Run(ps, "-NoProfile -ExecutionPolicy Bypass -Command \"$i = Mount-DiskImage -ImagePath '" + q + "' -PassThru; " +
                              "($i | Get-Volume).DriveLetter\"", cancel, delegate(string l) { lock (o) o.AppendLine(l); });
            string letter = null;
            foreach (string l in o.ToString().Split('\n'))
                if (l.Trim().Length == 1 && char.IsLetter(l.Trim()[0])) letter = l.Trim() + ":\\";
            if (letter == null) throw new IOException("Windows could not open the ISO: " + o.ToString().Trim().Replace("\r\n", " "));
            try
            {
                string wim = Path.Combine(letter, @"sources\boot.wim"), bcd = Path.Combine(letter, @"boot\BCD"), sdi = Path.Combine(letter, @"boot\boot.sdi");
                if (!File.Exists(wim) || !File.Exists(bcd) || !File.Exists(sdi))
                    throw new IOException("That ISO has no \\sources\\boot.wim, \\boot\\BCD and \\boot\\boot.sdi - it is not a WinPE rescue ISO.");
                string arch = File.Exists(Path.Combine(letter, @"efi\boot\bootaa64.efi")) && !File.Exists(Path.Combine(letter, @"efi\boot\bootx64.efi")) ? "arm64" : "amd64";
                File.Delete(ImageInfoFile);
                CopyWithProgress(bcd, Path.Combine(HttpRoot, "BCD"), null, cancel);
                CopyWithProgress(sdi, Path.Combine(HttpRoot, "boot.sdi"), null, cancel);
                CopyWithProgress(wim, Path.Combine(HttpRoot, "boot.wim"), status, cancel);
                File.WriteAllText(ImageInfoFile, iso + "|" + fi.Length.ToString(CultureInfo.InvariantCulture) + "|" +
                                  fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "|" + arch);
            }
            finally
            {
                ToolStore.Run(ps, "-NoProfile -ExecutionPolicy Bypass -Command \"Dismount-DiskImage -ImagePath '" + q + "' | Out-Null\"", null, null);
            }
        }

        private static void CopyWithProgress(string src, string dst, Action<string> status, Func<bool> cancel)
        {
            using (FileStream a = File.OpenRead(src))
            using (FileStream b = new FileStream(dst, FileMode.Create, FileAccess.Write))
            {
                byte[] buf = new byte[1 << 20];
                long done = 0; int n;
                while ((n = a.Read(buf, 0, buf.Length)) > 0)
                {
                    if (cancel != null && cancel()) throw new OperationCanceledException();
                    b.Write(buf, 0, n); done += n;
                    if (status != null) status("Copying the rescue image... " + (done * 100 / Math.Max(1, a.Length)) + "%");
                }
            }
        }

        // ---- Windows Firewall --------------------------------------------------------------------------------------

        public static void OpenFirewall(string exe)
        {
            CloseFirewall();
            ToolStore.Run(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                "advfirewall firewall add rule name=\"" + FirewallRule + "\" dir=in action=allow program=\"" + exe + "\" enable=yes profile=any", null, null);
        }

        public static void CloseFirewall()
        {
            try { ToolStore.Run(Path.Combine(Environment.SystemDirectory, "netsh.exe"), "advfirewall firewall delete rule name=\"" + FirewallRule + "\"", null, null); }
            catch (Exception) { }
        }
    }

    // The three small servers: proxyDHCP (UDP 67 and 4011), TFTP (UDP 69) and HTTP.
    internal sealed class NetBootServer : IDisposable
    {
        public readonly IPAddress Ip;
        public int HttpPort { get; private set; }
        public string ImageArch = "amd64";
        public Action<string> Log;
        public Action<NetClient> Changed;
        private readonly Dictionary<string, NetClient> clients = new Dictionary<string, NetClient>();
        private UdpClient dhcp, pxe, tftp;
        private TcpListener http;
        private volatile bool stopping;

        internal static bool BindAny = false;   // tests on Linux, which only gives broadcasts to sockets bound to 0.0.0.0

        public NetBootServer(IPAddress ip) { Ip = ip; }

        public void Start()
        {
            try { dhcp = Bind(67); }
            catch (SocketException ex) { throw new IOException("UDP port 67 is in use on this PC (" + ex.Message + "). Turn off Internet Connection Sharing or any other DHCP / PXE server and try again."); }
            try { pxe = Bind(4011); tftp = Bind(69); }
            catch (SocketException ex) { Dispose(); throw new IOException("A network-boot port (4011 or 69) is in use on this PC: " + ex.Message + ". Close any other PXE or TFTP server."); }
            foreach (int port in new int[] { 80, 8080, 8642 })
            {
                try { http = new TcpListener(Ip, port); http.Start(); HttpPort = port; break; }
                catch (SocketException) { http = null; }
            }
            if (http == null) { Dispose(); throw new IOException("No free port for the HTTP server (tried 80, 8080, 8642)."); }
            Spawn(delegate { DhcpLoop(dhcp, false); });
            Spawn(delegate { DhcpLoop(pxe, true); });
            Spawn(TftpLoop);
            Spawn(HttpLoop);
        }

        private UdpClient Bind(int port)
        {
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.EnableBroadcast = true;
            s.Bind(new IPEndPoint(BindAny ? IPAddress.Any : Ip, port));   // Windows still delivers this interface's broadcasts to it
            UdpClient u = new UdpClient(); u.Client = s;
            return u;
        }

        private static void Spawn(ThreadStart t) { Thread th = new Thread(t); th.IsBackground = true; th.Start(); }

        public void Dispose()
        {
            stopping = true;
            foreach (UdpClient u in new UdpClient[] { dhcp, pxe, tftp }) if (u != null) try { u.Close(); } catch (Exception) { }
            if (http != null) try { http.Stop(); } catch (Exception) { }
        }

        private void Say(string s) { if (Log != null) Log(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + s); }

        private NetClient Client(string mac)
        {
            lock (clients)
            {
                NetClient c;
                if (!clients.TryGetValue(mac, out c)) { c = new NetClient(); c.Mac = mac; clients[mac] = c; }
                c.Seen = DateTime.Now;
                return c;
            }
        }

        private NetClient ClientByIp(string ip)
        {
            lock (clients)
            {
                foreach (NetClient c in clients.Values) if (c.Ip == ip) return c;
                // Legacy BIOS clients never tell us their address before they ask for a file: take the newest unknown one.
                NetClient newest = null;
                foreach (NetClient c in clients.Values) if (c.Ip.Length == 0 && (newest == null || c.Seen > newest.Seen)) newest = c;
                if (newest != null) newest.Ip = ip;
                return newest;
            }
        }

        private void Update(NetClient c, string stage, int percent)
        {
            if (c == null) return;
            c.Stage = stage; c.Percent = percent; c.Seen = DateTime.Now;
            if (Changed != null) Changed(c);
        }

        // ---- proxyDHCP ---------------------------------------------------------------------------------------------

        private void DhcpLoop(UdpClient u, bool port4011)
        {
            while (!stopping)
            {
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] p;
                try { p = u.Receive(ref from); }
                catch (Exception) { if (stopping) return; continue; }
                try { HandleDhcp(u, p, from, port4011); }
                catch (Exception ex) { Say("Bad PXE request from " + from.Address + ": " + ex.Message); }
            }
        }

        private static Dictionary<byte, byte[]> Options(byte[] p)
        {
            Dictionary<byte, byte[]> o = new Dictionary<byte, byte[]>();
            if (p.Length < 240 || p[236] != 99 || p[237] != 130 || p[238] != 83 || p[239] != 99) return o;
            int i = 240;
            while (i < p.Length)
            {
                byte code = p[i++];
                if (code == 0) continue;
                if (code == 255 || i >= p.Length) break;
                int len = p[i++];
                if (i + len > p.Length) break;
                byte[] v = new byte[len]; Array.Copy(p, i, v, 0, len);
                o[code] = v;
                i += len;
            }
            return o;
        }

        private void HandleDhcp(UdpClient u, byte[] p, IPEndPoint from, bool port4011)
        {
            if (p.Length < 240 || p[0] != 1) return;   // only BOOTREQUESTs
            Dictionary<byte, byte[]> o = Options(p);
            byte[] v;
            // Only PXE clients. Ordinary DHCP (phones, laptops) is the router's business and is never answered.
            if (!o.TryGetValue(60, out v) || !Encoding.ASCII.GetString(v).StartsWith("PXEClient", StringComparison.Ordinal)) return;
            if (!o.TryGetValue(53, out v) || v.Length < 1) return;
            int type = v[0];
            if (!port4011 && type != 1) return;   // on 67, answer DISCOVER only; REQUESTs there are for the router
            if (port4011 && type != 3) return;

            int arch = 0;
            if (o.TryGetValue(93, out v) && v.Length >= 2) arch = (v[0] << 8) | v[1];
            else
            {
                string vc = Encoding.ASCII.GetString(o[60]);
                int a = vc.IndexOf("Arch:", StringComparison.Ordinal);
                if (a >= 0 && vc.Length >= a + 10) int.TryParse(vc.Substring(a + 5, 5), out arch);
            }
            bool ipxe = (o.TryGetValue(77, out v) && Encoding.ASCII.GetString(v).IndexOf("iPXE", StringComparison.Ordinal) >= 0) || o.ContainsKey(175);
            string mac = BitConverter.ToString(p, 28, Math.Min(6, (int)p[2]));
            NetClient c = Client(mac);
            c.Arch = ArchName(arch);
            if (from.Address != null && !from.Address.Equals(IPAddress.Any) && !from.Address.Equals(IPAddress.None)) c.Ip = from.Address.ToString();

            string file;
            if (ipxe) file = "http://" + Ip + ":" + HttpPort + "/boot.ipxe";
            else
            {
                file = BootFile(arch);
                if (file == null)
                {
                    Update(c, "Can't boot this PC type (" + c.Arch + ") from a " + ImageArch + " image", -1);
                    return;
                }
            }

            byte[] r = new byte[548];
            r[0] = 2; r[1] = p[1]; r[2] = p[2];
            Array.Copy(p, 4, r, 4, 4);       // xid
            Array.Copy(p, 10, r, 10, 2);     // flags
            Array.Copy(p, 12, r, 12, 4);     // ciaddr
            Array.Copy(Ip.GetAddressBytes(), 0, r, 20, 4);   // siaddr: the TFTP server
            Array.Copy(p, 24, r, 24, 4);     // giaddr
            Array.Copy(p, 28, r, 28, 16);    // chaddr
            byte[] fn = Encoding.ASCII.GetBytes(file);
            if (fn.Length < 128) Array.Copy(fn, 0, r, 108, fn.Length);
            r[236] = 99; r[237] = 130; r[238] = 83; r[239] = 99;
            int at = 240;
            Action<byte, byte[]> put = delegate(byte code, byte[] val) { r[at++] = code; r[at++] = (byte)val.Length; Array.Copy(val, 0, r, at, val.Length); at += val.Length; };
            put(53, new byte[] { (byte)(port4011 ? 5 : 2) });   // ACK on 4011, OFFER on 67
            put(54, Ip.GetAddressBytes());
            put(60, Encoding.ASCII.GetBytes("PXEClient"));
            if (o.TryGetValue(97, out v)) put(97, v);         // UEFI firmware insists on getting its GUID back
            if (!ipxe) put(43, new byte[] { 6, 1, 8, 255 });  // PXE discovery control: just use the boot file named here
            if (fn.Length >= 128 || ipxe) put(67, fn);
            r[at++] = 255;

            IPEndPoint to;
            if (port4011) to = from;
            else if (!new IPAddress(new byte[] { p[24], p[25], p[26], p[27] }).Equals(IPAddress.Any)) to = new IPEndPoint(new IPAddress(new byte[] { p[24], p[25], p[26], p[27] }), 67);
            else to = new IPEndPoint(IPAddress.Broadcast, 68);
            u.Send(r, Math.Max(at, 300), to);
            if (ipxe) { Update(c, "iPXE started, fetching the boot script", -1); Say(mac + " (" + c.Arch + ") iPXE is running - sent " + file); }
            else { Update(c, "Asked to network boot", -1); Say(mac + " (" + c.Arch + ") asked to network boot - sent " + file); }
        }

        private static string ArchName(int arch)
        {
            switch (arch)
            {
                case 0: return "BIOS / Legacy";
                case 6: return "UEFI 32-bit";
                case 7: case 9: return "UEFI 64-bit";
                case 11: return "UEFI ARM64";
                default: return "type " + arch;
            }
        }

        // The first program a PC loads, by firmware type. On UEFI it is iPXE's Microsoft-signed shim, which then loads
        // the signed snponly.efi next to it - so Secure Boot can stay on.
        private string BootFile(int arch)
        {
            bool arm = ImageArch == "arm64";
            if (arch == 0 && !arm) return "x86_64/undionly.kpxe";
            if ((arch == 7 || arch == 9) && !arm) return "x86_64-sb/snponly-shim.efi";
            if (arch == 11 && arm) return "arm64-sb/snponly-shim.efi";
            return null;
        }

        // ---- TFTP (read only, RFC 1350 + blksize/tsize options) -------------------------------------------------------

        private void TftpLoop()
        {
            while (!stopping)
            {
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                byte[] p;
                try { p = tftp.Receive(ref from); }
                catch (Exception) { if (stopping) return; continue; }
                if (p.Length < 4 || p[0] != 0 || p[1] != 1) continue;   // read requests only
                IPEndPoint peer = from;
                byte[] req = p;
                Spawn(delegate { try { TftpSend(req, peer); } catch (Exception ex) { Say("TFTP to " + peer.Address + ": " + ex.Message); } });
            }
        }

        private void TftpSend(byte[] req, IPEndPoint peer)
        {
            List<string> parts = new List<string>();
            int s = 2;
            for (int i = 2; i < req.Length; i++) if (req[i] == 0) { parts.Add(Encoding.ASCII.GetString(req, s, i - s)); s = i + 1; }
            if (parts.Count < 2) return;
            string name = parts[0].Replace('\\', '/').TrimStart('/');
            int blk = 512; bool wantSize = false;
            Dictionary<string, string> ack = new Dictionary<string, string>();
            for (int i = 2; i + 1 < parts.Count; i += 2)
            {
                string k = parts[i].ToLowerInvariant();
                if (k == "blksize") { int b; if (int.TryParse(parts[i + 1], out b)) { blk = Math.Max(8, Math.Min(b, 1468)); ack["blksize"] = blk.ToString(CultureInfo.InvariantCulture); } }
                else if (k == "tsize") wantSize = true;
                else if (k == "timeout") ack["timeout"] = parts[i + 1];
            }
            using (UdpClient u = new UdpClient(new IPEndPoint(Ip, 0)))
            {
                u.Client.ReceiveTimeout = 1000;
                string root = Path.GetFullPath(NetBoot.TftpRoot);
                string full = name.IndexOf("..", StringComparison.Ordinal) >= 0 ? null : Path.GetFullPath(Path.Combine(root, name.Replace('/', '\\')));
                if (full == null || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                {
                    byte[] msg = Encoding.ASCII.GetBytes("File not found");
                    byte[] e = new byte[5 + msg.Length]; e[1] = 5; e[3] = 1; Array.Copy(msg, 0, e, 4, msg.Length);
                    u.Send(e, e.Length, peer);
                    Say("TFTP " + peer.Address + " asked for " + name + " - not found");
                    return;
                }
                byte[] data = File.ReadAllBytes(full);
                if (wantSize) ack["tsize"] = data.Length.ToString(CultureInfo.InvariantCulture);
                NetClient c = ClientByIp(peer.Address.ToString());
                if (ack.Count > 0)
                {
                    List<byte> oack = new List<byte> { 0, 6 };
                    foreach (KeyValuePair<string, string> kv in ack)
                    {
                        oack.AddRange(Encoding.ASCII.GetBytes(kv.Key)); oack.Add(0);
                        oack.AddRange(Encoding.ASCII.GetBytes(kv.Value)); oack.Add(0);
                    }
                    if (!SendWait(u, oack.ToArray(), peer, 0)) return;   // firmware often asks for the size only, then hangs up
                }
                else blk = 512;
                Update(c, "Loading " + Path.GetFileName(name) + " (TFTP)", -1);
                int blocks = data.Length / blk + 1;
                for (int n = 1; n <= blocks; n++)
                {
                    if (stopping) return;
                    int off = (n - 1) * blk, len = Math.Min(blk, data.Length - off);
                    byte[] pkt = new byte[4 + len];
                    pkt[1] = 3; pkt[2] = (byte)((n >> 8) & 255); pkt[3] = (byte)(n & 255);
                    Array.Copy(data, off, pkt, 4, len);
                    if (!SendWait(u, pkt, peer, n & 0xFFFF)) { Say("TFTP " + name + " to " + peer.Address + " stopped at block " + n); return; }
                }
                Say("TFTP sent " + name + " to " + peer.Address + " (" + ToolStore.Size(data.Length) + ")");
            }
        }

        // Sends pkt and waits for the ACK of block; resends up to 5 times. False when the client gave up or erred.
        private bool SendWait(UdpClient u, byte[] pkt, IPEndPoint peer, int block)
        {
            for (int tries = 0; tries < 5 && !stopping; tries++)
            {
                u.Send(pkt, pkt.Length, peer);
                DateTime until = DateTime.UtcNow.AddSeconds(1);
                while (DateTime.UtcNow < until)
                {
                    IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] a;
                    try { a = u.Receive(ref from); }
                    catch (SocketException) { break; }
                    if (!from.Equals(peer) || a.Length < 4) continue;
                    if (a[1] == 5) return false;
                    if (a[1] == 4 && ((a[2] << 8) | a[3]) == block) return true;
                }
            }
            return false;
        }

        // ---- HTTP (GET/HEAD of the few files iPXE asks for) --------------------------------------------------------

        private void HttpLoop()
        {
            while (!stopping)
            {
                TcpClient tc;
                try { tc = http.AcceptTcpClient(); }
                catch (Exception) { if (stopping) return; continue; }
                TcpClient conn = tc;
                Spawn(delegate { try { Serve(conn); } catch (Exception) { } finally { try { conn.Close(); } catch (Exception) { } } });
            }
        }

        public string Script()
        {
            string b = "http://" + Ip + ":" + HttpPort + "/";
            return "#!ipxe\n" +
                   "echo DriveCloner rescue: loading over the network from " + Ip + "...\n" +
                   "kernel " + b + "wimboot gui\n" +
                   "initrd " + b + "BCD BCD\n" +
                   "initrd " + b + "boot.sdi boot.sdi\n" +
                   "initrd " + b + "boot.wim boot.wim\n" +
                   "boot || shell\n";
        }

        private void Serve(TcpClient tc)
        {
            tc.ReceiveTimeout = 30000; tc.SendTimeout = 60000;
            NetworkStream ns = tc.GetStream();
            StringBuilder head = new StringBuilder();
            int ch;
            while ((ch = ns.ReadByte()) >= 0 && head.Length < 8192)
            {
                head.Append((char)ch);
                if (head.Length >= 4 && head.ToString(head.Length - 4, 4) == "\r\n\r\n") break;
            }
            string[] first = head.ToString().Split('\r')[0].Split(' ');
            if (first.Length < 2) return;
            bool headOnly = first[0] == "HEAD";
            string name = Uri.UnescapeDataString(first[1].Split('?')[0]).TrimStart('/');
            string peer = ((IPEndPoint)tc.Client.RemoteEndPoint).Address.ToString();
            NetClient c = ClientByIp(peer);
            byte[] body = null; string file = null;
            if (name == "boot.ipxe") body = Encoding.ASCII.GetBytes(Script());
            else if (name == "wimboot" || name == "BCD" || name == "boot.sdi" || name == "boot.wim") file = Path.Combine(NetBoot.HttpRoot, name);
            if (body == null && (file == null || !File.Exists(file)))
            {
                byte[] nf = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                ns.Write(nf, 0, nf.Length);
                Say("HTTP " + peer + " asked for " + name + " - not found");
                return;
            }
            long len = body != null ? body.Length : new FileInfo(file).Length;
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: " +
                                               len.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\n\r\n");
            ns.Write(h, 0, h.Length);
            if (headOnly) return;
            if (body != null) { ns.Write(body, 0, body.Length); Update(c, "Got the boot script", -1); return; }
            bool big = name == "boot.wim";
            DateTime start = DateTime.UtcNow, last = DateTime.MinValue;
            using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            {
                byte[] buf = new byte[256 * 1024];
                long done = 0; int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0 && !stopping)
                {
                    ns.Write(buf, 0, n); done += n;
                    if (big && (DateTime.UtcNow - last).TotalMilliseconds > 500)
                    {
                        Update(c, "Loading the rescue image", (int)(done * 100 / Math.Max(1, len)));
                        last = DateTime.UtcNow;
                    }
                }
            }
            if (big)
            {
                double secs = Math.Max(0.1, (DateTime.UtcNow - start).TotalSeconds);
                Update(c, "Image sent - starting the rescue environment", 100);
                Say("Sent boot.wim to " + peer + " (" + ToolStore.Size(len) + " in " + secs.ToString("0") + " s)");
            }
        }
    }
}
