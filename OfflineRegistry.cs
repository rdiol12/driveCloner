// Editing the registry of a Windows that is not running (from the rescue USB): its hive files are loaded under
// HKLM\DC_OFF_* with RegLoadKey, read and written through REG_OPTION_BACKUP_RESTORE handles (SeBackup / SeRestore
// ignore the keys' ACLs, as regedit's "Load Hive" does not), and unloaded again when the window closes.
//
// Safety: before the first write to a hive, the whole hive is saved (RegSaveKeyEx) into
// <Windows drive>\DriveCloner-RegBackup\<date-time>\, and every change goes into a journal that can be undone,
// change by change, while the window is open. The saved hives can be put back later from the "Changes" page.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DriveCloner
{
    // One registry value: its name ("" = the key's default value), type (REG_*) and raw bytes.
    internal sealed class RegVal
    {
        public const int NONE = 0, SZ = 1, EXPAND_SZ = 2, BINARY = 3, DWORD = 4, DWORD_BE = 5, LINK = 6, MULTI_SZ = 7, QWORD = 11;
        public string Name = "";
        public int Type;
        public byte[] Data = new byte[0];

        public static RegVal Str(string name, string s) { return Text(name, s, SZ); }
        public static RegVal Expand(string name, string s) { return Text(name, s, EXPAND_SZ); }
        public static RegVal Text(string name, string s, int type)
        {
            return new RegVal { Name = name, Type = type, Data = Encoding.Unicode.GetBytes((s ?? "") + "\0") };
        }
        public static RegVal Dword(string name, uint v) { return new RegVal { Name = name, Type = DWORD, Data = BitConverter.GetBytes(v) }; }
        public static RegVal Qword(string name, ulong v) { return new RegVal { Name = name, Type = QWORD, Data = BitConverter.GetBytes(v) }; }
        public static RegVal Bin(string name, byte[] b) { return new RegVal { Name = name, Type = BINARY, Data = b ?? new byte[0] }; }
        public static RegVal Multi(string name, IList<string> lines)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string l in lines) if (l.Length > 0) sb.Append(l).Append('\0');
            sb.Append('\0');
            return new RegVal { Name = name, Type = MULTI_SZ, Data = Encoding.Unicode.GetBytes(sb.ToString()) };
        }

        public bool IsText { get { return Type == SZ || Type == EXPAND_SZ || Type == LINK; } }

        public string AsString()
        {
            if (!IsText && Type != MULTI_SZ) return null;
            string s = Encoding.Unicode.GetString(Data, 0, Data.Length & ~1);
            int z = s.IndexOf('\0');
            return z >= 0 ? s.Substring(0, z) : s;
        }

        public uint? AsDword()
        {
            if (Type == DWORD && Data.Length >= 4) return BitConverter.ToUInt32(Data, 0);
            if (Type == DWORD_BE && Data.Length >= 4) return (uint)(Data[0] << 24 | Data[1] << 16 | Data[2] << 8 | Data[3]);
            return null;
        }

        public ulong? AsQword() { return Type == QWORD && Data.Length >= 8 ? (ulong?)BitConverter.ToUInt64(Data, 0) : null; }

        public string[] AsMulti()
        {
            if (Type != MULTI_SZ) return null;
            string s = Encoding.Unicode.GetString(Data, 0, Data.Length & ~1);
            List<string> l = new List<string>(s.Split('\0'));
            while (l.Count > 0 && l[l.Count - 1].Length == 0) l.RemoveAt(l.Count - 1);
            return l.ToArray();
        }

        public static string TypeName(int t)
        {
            switch (t)
            {
                case NONE: return "REG_NONE";
                case SZ: return "REG_SZ";
                case EXPAND_SZ: return "REG_EXPAND_SZ";
                case BINARY: return "REG_BINARY";
                case DWORD: return "REG_DWORD";
                case DWORD_BE: return "REG_DWORD_BIG_ENDIAN";
                case LINK: return "REG_LINK";
                case MULTI_SZ: return "REG_MULTI_SZ";
                case 8: return "REG_RESOURCE_LIST";
                case 9: return "REG_FULL_RESOURCE_DESCRIPTOR";
                case 10: return "REG_RESOURCE_REQUIREMENTS_LIST";
                case QWORD: return "REG_QWORD";
                default: return "0x" + t.ToString("x", CultureInfo.InvariantCulture);
            }
        }

        // What regedit shows in its Data column.
        public string Display()
        {
            if (IsText) return AsString();
            if (Type == MULTI_SZ) return string.Join(" ", AsMulti());
            uint? d = AsDword();
            if (d != null) return "0x" + d.Value.ToString("x8", CultureInfo.InvariantCulture) + " (" + d.Value.ToString(CultureInfo.InvariantCulture) + ")";
            ulong? q = AsQword();
            if (q != null) return "0x" + q.Value.ToString("x16", CultureInfo.InvariantCulture) + " (" + q.Value.ToString(CultureInfo.InvariantCulture) + ")";
            if (Data.Length == 0) return Type == NONE || Type == BINARY ? "(zero-length binary value)" : "";
            return Hex(Data, 64);
        }

        public static string Hex(byte[] b, int max)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < b.Length && i < max; i++) { if (i > 0) sb.Append(' '); sb.Append(b[i].ToString("x2", CultureInfo.InvariantCulture)); }
            if (b.Length > max) sb.Append(" ...");
            return sb.ToString();
        }

        public bool SameAs(RegVal o)
        {
            if (o == null || o.Type != Type || o.Data.Length != Data.Length) return false;
            for (int i = 0; i < Data.Length; i++) if (Data[i] != o.Data[i]) return false;
            return true;
        }

        public RegVal Clone(string newName) { return new RegVal { Name = newName ?? Name, Type = Type, Data = (byte[])Data.Clone() }; }
        public RegVal Clone() { return Clone(null); }
    }

    // A key with everything under it, kept in memory (undo of a key delete).
    internal sealed class RegTree
    {
        public string Name;
        public List<RegVal> Values = new List<RegVal>();
        public List<RegTree> Kids = new List<RegTree>();
    }

    // Where keys live. Paths are "<mount>\<path below the hive root>". Native = the real registry (Windows);
    // MemStore = an in-memory registry for previews and tests.
    internal abstract class RegStore
    {
        public abstract void Mount(string mount, string hiveFile);
        public abstract bool Unmount(string mount);
        public abstract void Save(string mount, string file);
        public abstract bool KeyExists(string key);
        public abstract List<string> SubKeys(string key);
        public abstract List<RegVal> Values(string key);
        public abstract RegVal Get(string key, string name);
        public abstract void Set(string key, RegVal v);
        public abstract bool DeleteValue(string key, string name);
        public abstract void CreateKey(string key);
        public abstract void DeleteKey(string key);
        public abstract void RenameKey(string key, string newName);

        public static string Join(string a, string b)
        {
            if (string.IsNullOrEmpty(b)) return a;
            if (string.IsNullOrEmpty(a)) return b;
            return a + "\\" + b;
        }

        public static string Parent(string key) { int i = key.LastIndexOf('\\'); return i < 0 ? "" : key.Substring(0, i); }
        public static string Leaf(string key) { int i = key.LastIndexOf('\\'); return i < 0 ? key : key.Substring(i + 1); }

        public RegTree Snapshot(string key)
        {
            RegTree t = new RegTree { Name = Leaf(key) };
            foreach (RegVal v in Values(key)) t.Values.Add(v.Clone());
            foreach (string s in SubKeys(key)) t.Kids.Add(Snapshot(Join(key, s)));
            return t;
        }

        public void Restore(string key, RegTree t)
        {
            CreateKey(key);
            foreach (RegVal v in t.Values) Set(key, v);
            foreach (RegTree k in t.Kids) Restore(Join(key, k.Name), k);
        }
    }

    internal sealed class NativeStore : RegStore
    {
        private static readonly IntPtr HKLM = new IntPtr(unchecked((int)0x80000002));
        private const int KEY_READ = 0x20019, KEY_ALL_ACCESS = 0xF003F, REG_OPTION_BACKUP_RESTORE = 0x4;
        private static bool privileges;

        public NativeStore() { EnablePrivileges(); }

        public override void Mount(string mount, string hiveFile)
        {
            RegUnLoadKeyW(HKLM, mount);   // left over from a crash
            int rc = RegLoadKeyW(HKLM, mount, hiveFile);
            if (rc == 32) throw new IOException(hiveFile + " is in use (error 32). Is that Windows running, or is its registry open in regedit?");
            if (rc != 0) throw new IOException("Could not open the registry file " + hiveFile + " (error " + rc + ").");
        }

        public override bool Unmount(string mount)
        {
            for (int i = 0; i < 8; i++)
            {
                int rc = RegUnLoadKeyW(HKLM, mount);
                if (rc == 0 || rc == 2) return true;
                GC.Collect(); GC.WaitForPendingFinalizers();
                System.Threading.Thread.Sleep(300);
            }
            return false;
        }

        public override void Save(string mount, string file)
        {
            IntPtr h = Open(mount, false);
            if (h == IntPtr.Zero) throw new IOException("Could not open " + mount + " to back it up.");
            try
            {
                if (File.Exists(file)) File.Delete(file);
                int rc = RegSaveKeyExW(h, file, IntPtr.Zero, 2);
                if (rc != 0) throw new IOException("Could not back up the registry to " + file + " (error " + rc + ").");
            }
            finally { RegCloseKey(h); }
        }

        // Read handles: BACKUP_RESTORE first (ignores the ACL), then a plain open. Write handles likewise.
        private static IntPtr Open(string key, bool write)
        {
            IntPtr h;
            int sam = write ? KEY_ALL_ACCESS : KEY_READ;
            if (RegOpenKeyExW(HKLM, key, REG_OPTION_BACKUP_RESTORE, sam, out h) == 0) return h;
            if (RegOpenKeyExW(HKLM, key, 0, sam, out h) == 0) return h;
            if (write)
            {
                int disp;
                if (RegCreateKeyExW(HKLM, key, 0, null, REG_OPTION_BACKUP_RESTORE, sam, IntPtr.Zero, out h, out disp) == 0) return h;
            }
            return IntPtr.Zero;
        }

        private static IntPtr Create(string key)
        {
            IntPtr h; int disp;
            int rc = RegCreateKeyExW(HKLM, key, 0, null, REG_OPTION_BACKUP_RESTORE, KEY_ALL_ACCESS, IntPtr.Zero, out h, out disp);
            if (rc != 0) rc = RegCreateKeyExW(HKLM, key, 0, null, 0, KEY_ALL_ACCESS, IntPtr.Zero, out h, out disp);
            if (rc != 0) throw new IOException("Could not create or open the key " + Shown(key) + " (error " + rc + ").");
            return h;
        }

        private static string Shown(string key) { return key; }

        public override bool KeyExists(string key)
        {
            IntPtr h = Open(key, false);
            if (h == IntPtr.Zero) return false;
            RegCloseKey(h);
            return true;
        }

        public override List<string> SubKeys(string key)
        {
            List<string> l = new List<string>();
            IntPtr h = Open(key, false);
            if (h == IntPtr.Zero) return l;
            try
            {
                int subs, maxSub, vals, maxName, maxData;
                Info(h, out subs, out maxSub, out vals, out maxName, out maxData);
                StringBuilder sb = new StringBuilder(Math.Max(maxSub, 255) + 2);
                for (int i = 0; ; i++)
                {
                    int len = sb.Capacity;
                    int rc = RegEnumKeyExW(h, i, sb, ref len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (rc != 0) break;
                    l.Add(sb.ToString(0, len));
                }
            }
            finally { RegCloseKey(h); }
            l.Sort(StringComparer.OrdinalIgnoreCase);
            return l;
        }

        private static void Info(IntPtr h, out int subs, out int maxSub, out int vals, out int maxName, out int maxData)
        {
            int cls = 0, maxCls, sd; long t;
            if (RegQueryInfoKeyW(h, null, ref cls, IntPtr.Zero, out subs, out maxSub, out maxCls, out vals, out maxName, out maxData, out sd, out t) != 0)
            { subs = vals = 0; maxSub = maxName = 255; maxData = 4096; }
        }

        public override List<RegVal> Values(string key)
        {
            List<RegVal> l = new List<RegVal>();
            IntPtr h = Open(key, false);
            if (h == IntPtr.Zero) return l;
            try
            {
                int subs, maxSub, vals, maxName, maxData;
                Info(h, out subs, out maxSub, out vals, out maxName, out maxData);
                StringBuilder sb = new StringBuilder(Math.Max(maxName, 255) + 2);
                byte[] data = new byte[Math.Max(maxData, 16) + 4];
                for (int i = 0; ; i++)
                {
                    int nlen = sb.Capacity, dlen = data.Length, type;
                    int rc = RegEnumValueW(h, i, sb, ref nlen, IntPtr.Zero, out type, data, ref dlen);
                    if (rc == 234) { data = new byte[dlen + 16]; i--; continue; }   // ERROR_MORE_DATA
                    if (rc != 0) break;
                    byte[] d = new byte[dlen];
                    Buffer.BlockCopy(data, 0, d, 0, dlen);
                    l.Add(new RegVal { Name = sb.ToString(0, nlen), Type = type, Data = d });
                }
            }
            finally { RegCloseKey(h); }
            return l;
        }

        public override RegVal Get(string key, string name)
        {
            IntPtr h = Open(key, false);
            if (h == IntPtr.Zero) return null;
            try
            {
                int type, len = 0;
                int rc = RegQueryValueExW(h, name, IntPtr.Zero, out type, null, ref len);
                if (rc != 0) return null;
                byte[] d = new byte[len];
                if (RegQueryValueExW(h, name, IntPtr.Zero, out type, d, ref len) != 0) return null;
                if (len != d.Length) Array.Resize(ref d, len);
                return new RegVal { Name = name ?? "", Type = type, Data = d };
            }
            finally { RegCloseKey(h); }
        }

        public override void Set(string key, RegVal v)
        {
            IntPtr h = Create(key);
            try
            {
                int rc = RegSetValueExW(h, v.Name, 0, v.Type, v.Data, v.Data.Length);
                if (rc != 0) throw new IOException("Could not write \"" + v.Name + "\" (error " + rc + ").");
            }
            finally { RegCloseKey(h); }
        }

        public override bool DeleteValue(string key, string name)
        {
            IntPtr h = Open(key, true);
            if (h == IntPtr.Zero) return false;
            try { return RegDeleteValueW(h, name) == 0; }
            finally { RegCloseKey(h); }
        }

        public override void CreateKey(string key) { RegCloseKey(Create(key)); }

        public override void DeleteKey(string key)
        {
            foreach (string s in SubKeys(key)) DeleteKey(Join(key, s));
            IntPtr h = Open(key, true);
            if (h == IntPtr.Zero) return;
            try
            {
                int st = NtDeleteKey(h);
                if (st != 0) throw new IOException("Could not delete the key " + Leaf(key) + " (NTSTATUS 0x" + st.ToString("x8") + ").");
            }
            finally { RegCloseKey(h); }
        }

        public override void RenameKey(string key, string newName)
        {
            IntPtr h = Open(key, true);
            if (h == IntPtr.Zero) throw new IOException("Could not open the key to rename it.");
            try
            {
                int rc = RegRenameKey(h, null, newName);
                if (rc != 0) throw new IOException("Could not rename the key (error " + rc + ").");
            }
            finally { RegCloseKey(h); }
        }

        private static void EnablePrivileges()
        {
            if (privileges) return;
            privileges = true;
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) return;   // ADJUST_PRIVILEGES | QUERY
            try
            {
                foreach (string p in new[] { "SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege" })
                {
                    long luid;
                    if (!LookupPrivilegeValueW(null, p, out luid)) continue;
                    TokenPriv tp = new TokenPriv { Count = 1, Luid = luid, Attr = 2 };
                    AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
            finally { CloseHandle(token); }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct TokenPriv { public int Count; public long Luid; public int Attr; }
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(string host, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPriv state, int len, IntPtr prev, IntPtr retLen);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegLoadKeyW(IntPtr hKey, string subKey, string file);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegUnLoadKeyW(IntPtr hKey, string subKey);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegSaveKeyExW(IntPtr hKey, string file, IntPtr sec, int flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegOpenKeyExW(IntPtr hKey, string subKey, int options, int sam, out IntPtr result);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegCreateKeyExW(IntPtr hKey, string subKey, int reserved, string cls, int options, int sam, IntPtr sec, out IntPtr result, out int disposition);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegQueryInfoKeyW(IntPtr hKey, StringBuilder cls, ref int clsLen, IntPtr reserved, out int subKeys, out int maxSubKeyLen, out int maxClassLen, out int values, out int maxValueNameLen, out int maxValueLen, out int sdLen, out long lastWrite);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegEnumKeyExW(IntPtr hKey, int index, StringBuilder name, ref int nameLen, IntPtr reserved, IntPtr cls, IntPtr clsLen, IntPtr lastWrite);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegEnumValueW(IntPtr hKey, int index, StringBuilder name, ref int nameLen, IntPtr reserved, out int type, byte[] data, ref int dataLen);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegQueryValueExW(IntPtr hKey, string name, IntPtr reserved, out int type, byte[] data, ref int dataLen);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegSetValueExW(IntPtr hKey, string name, int reserved, int type, byte[] data, int len);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegDeleteValueW(IntPtr hKey, string name);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern int RegRenameKey(IntPtr hKey, string subKey, string newName);
        [DllImport("advapi32.dll")] private static extern int RegCloseKey(IntPtr hKey);
        [DllImport("ntdll.dll")] private static extern int NtDeleteKey(IntPtr hKey);
    }

    // An in-memory registry with the same behaviour (previews, screenshots, tests on any OS).
    internal sealed class MemStore : RegStore
    {
        private sealed class Node
        {
            public string Name;
            public readonly SortedDictionary<string, Node> Kids = new SortedDictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            public readonly List<RegVal> Vals = new List<RegVal>();
        }
        private readonly Node root = new Node { Name = "" };
        private readonly Dictionary<string, Node> seeds = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

        // Made-up hive contents (previews, tests): "file" is the end of the hive's path, e.g. @"config\SYSTEM" or
        // @"Users\ron\NTUSER.DAT"; Mount attaches it.
        public void Seed(string file, string path, RegVal v)
        {
            Node n;
            if (!seeds.TryGetValue(file, out n)) { n = new Node { Name = "" }; seeds[file] = n; }
            Node k = n;
            if (!string.IsNullOrEmpty(path))
                foreach (string part in path.Split('\\'))
                {
                    Node c;
                    if (!k.Kids.TryGetValue(part, out c)) { c = new Node { Name = part }; k.Kids[part] = c; }
                    k = c;
                }
            if (v != null) k.Vals.Add(v);
        }

        private Node Find(string key, bool create)
        {
            Node n = root;
            if (string.IsNullOrEmpty(key)) return n;
            foreach (string part in key.Split('\\'))
            {
                Node k;
                if (!n.Kids.TryGetValue(part, out k))
                {
                    if (!create) return null;
                    k = new Node { Name = part };
                    n.Kids[part] = k;
                }
                n = k;
            }
            return n;
        }

        public override void Mount(string mount, string hiveFile)
        {
            string f = (hiveFile ?? "").Replace('/', '\\');
            foreach (KeyValuePair<string, Node> s in seeds)
                if (f.EndsWith(s.Key, StringComparison.OrdinalIgnoreCase)) { s.Value.Name = mount; root.Kids[mount] = s.Value; return; }
            Find(mount, true);
        }
        public override bool Unmount(string mount) { return true; }
        public override void Save(string mount, string file) { }
        public override bool KeyExists(string key) { return Find(key, false) != null; }
        public override List<string> SubKeys(string key)
        {
            Node n = Find(key, false);
            List<string> l = new List<string>();
            if (n != null) foreach (Node k in n.Kids.Values) l.Add(k.Name);
            return l;
        }
        public override List<RegVal> Values(string key)
        {
            Node n = Find(key, false);
            List<RegVal> l = new List<RegVal>();
            if (n != null) foreach (RegVal v in n.Vals) l.Add(v.Clone());
            return l;
        }
        public override RegVal Get(string key, string name)
        {
            Node n = Find(key, false);
            if (n == null) return null;
            foreach (RegVal v in n.Vals) if (string.Equals(v.Name, name ?? "", StringComparison.OrdinalIgnoreCase)) return v.Clone();
            return null;
        }
        public override void Set(string key, RegVal v)
        {
            Node n = Find(key, true);
            for (int i = 0; i < n.Vals.Count; i++)
                if (string.Equals(n.Vals[i].Name, v.Name, StringComparison.OrdinalIgnoreCase)) { n.Vals[i] = v.Clone(); return; }
            n.Vals.Add(v.Clone());
        }
        public override bool DeleteValue(string key, string name)
        {
            Node n = Find(key, false);
            if (n == null) return false;
            return n.Vals.RemoveAll(delegate(RegVal v) { return string.Equals(v.Name, name ?? "", StringComparison.OrdinalIgnoreCase); }) > 0;
        }
        public override void CreateKey(string key) { Find(key, true); }
        public override void DeleteKey(string key)
        {
            Node p = Find(Parent(key), false);
            if (p != null) p.Kids.Remove(Leaf(key));
        }
        public override void RenameKey(string key, string newName)
        {
            Node p = Find(Parent(key), false);
            Node n = Find(key, false);
            if (p == null || n == null) throw new IOException("No such key.");
            if (p.Kids.ContainsKey(newName)) throw new IOException("A key with that name already exists.");
            p.Kids.Remove(n.Name);
            n.Name = newName;
            p.Kids[newName] = n;
        }
    }

    internal enum HiveKind { System, Software, Default, User, UserClasses, DefaultUser }

    internal sealed class HiveInfo
    {
        public HiveKind Kind;
        public string Label, File, Mount, RealRoot, UserName;
        public bool Loaded, BackedUp;
        public bool IsUser { get { return Kind == HiveKind.User || Kind == HiveKind.DefaultUser; } }
        public string Short
        {
            get
            {
                switch (Kind)
                {
                    case HiveKind.System: return "HKLM\\SYSTEM";
                    case HiveKind.Software: return "HKLM\\SOFTWARE";
                    case HiveKind.Default: return "HKU\\.DEFAULT";
                    case HiveKind.UserClasses: return "HKCU\\Software\\Classes (" + UserName + ")";
                    case HiveKind.DefaultUser: return "HKCU (new accounts)";
                    default: return "HKCU (" + UserName + ")";
                }
            }
        }
    }

    // One step of the journal: what changed, and how to put it back.
    internal sealed class RegChange
    {
        public DateTime Time = DateTime.Now;
        public string What, Where;
        public readonly List<Action> Undo = new List<Action>();
        public int Steps;
    }

    internal sealed class RegBackup
    {
        // A name a person understands for a saved file: "Computer policies" rather than "Registry.pol" twice.
        static string Friendly(string rel)
        {
            string f = Path.GetFileName(rel), low = rel.ToLowerInvariant().Replace('/', '\\');
            if (f.Equals("Registry.pol", StringComparison.OrdinalIgnoreCase))
                return low.Contains("\\user\\") ? "User policies" : "Computer policies";
            if (f.Equals("gpt.ini", StringComparison.OrdinalIgnoreCase)) return "Policy version";
            if (f.Equals("NTUSER.DAT", StringComparison.OrdinalIgnoreCase) || f.Equals("UsrClass.dat", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = low.Split('\\');
                int u = Array.IndexOf(parts, "users");
                string who = u >= 0 && u + 1 < parts.Length ? rel.Replace('/', '\\').Split('\\')[u + 1] : "user";
                return f.Equals("NTUSER.DAT", StringComparison.OrdinalIgnoreCase) ? who + " (user)" : who + " (file types)";
            }
            return f;
        }

        public string Dir, Root;
        public DateTime Time;
        public readonly List<string[]> Items = new List<string[]>();   // {"hive"|"file", relative original path, backup file name or ""}
        public string Describe()
        {
            List<string> names = new List<string>();
            foreach (string[] i in Items)
            {
                string n = Friendly(i[1]);
                if (!names.Contains(n)) names.Add(n);
            }
            return string.Join(", ", names.ToArray());
        }
    }

    // A Windows that is not running, opened for editing.
    internal sealed class OfflineWindows : IDisposable
    {
        public const string BackupFolder = "DriveCloner-RegBackup";
        public readonly string Root;
        public readonly RegStore Store;
        public readonly List<HiveInfo> Hives = new List<HiveInfo>();
        public readonly List<RegChange> Changes = new List<RegChange>();
        public string ProductName = "Windows", DisplayVersion = "", Build = "", Edition = "";
        public int ControlSet = 1;
        public string BackupDir;
        public event Action ChangesChanged;
        private RegChange batch;
        private readonly HashSet<string> backedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static int session;

        private OfflineWindows(string root, RegStore store)
        {
            Root = root.EndsWith("\\") ? root : root + "\\";
            Store = store;
        }

        public string Ccs { get { return "ControlSet" + ControlSet.ToString("000", CultureInfo.InvariantCulture); } }

        public static OfflineWindows Open(string root, RegStore store)
        {
            OfflineWindows w = new OfflineWindows(root, store ?? new NativeStore());
            string cfg = Path.Combine(w.Root, @"Windows\System32\config");
            bool fake = store is MemStore;
            if (!fake && !System.IO.File.Exists(Path.Combine(cfg, "SYSTEM")))
                throw new FileNotFoundException("No Windows registry on " + w.Root + " (if the drive is BitLocker-locked, unlock it first).");
            int n = System.Threading.Interlocked.Increment(ref session);
            string tag = "DC_OFF" + n.ToString(CultureInfo.InvariantCulture) + "_";
            w.Add(HiveKind.System, "SYSTEM", Path.Combine(cfg, "SYSTEM"), tag + "SYSTEM", "HKEY_LOCAL_MACHINE\\SYSTEM", null);
            w.Add(HiveKind.Software, "SOFTWARE", Path.Combine(cfg, "SOFTWARE"), tag + "SOFTWARE", "HKEY_LOCAL_MACHINE\\SOFTWARE", null);
            w.Add(HiveKind.Default, ".DEFAULT", Path.Combine(cfg, "DEFAULT"), tag + "DEFAULT", "HKEY_USERS\\.DEFAULT", null);
            try
            {
                RegVal sel = w.Get(w.Hive(HiveKind.System), "Select", "Current");
                if (sel != null && sel.AsDword() != null && sel.AsDword().Value > 0) w.ControlSet = (int)sel.AsDword().Value;
                HiveInfo sw = w.Hive(HiveKind.Software);
                string cv = @"Microsoft\Windows NT\CurrentVersion";
                RegVal pn = w.Get(sw, cv, "ProductName"), dv = w.Get(sw, cv, "DisplayVersion"), cb = w.Get(sw, cv, "CurrentBuild"),
                       ed = w.Get(sw, cv, "EditionID");
                if (pn != null) w.ProductName = pn.AsString();
                if (dv != null) w.DisplayVersion = dv.AsString();
                if (cb != null) w.Build = cb.AsString();
                if (ed != null) w.Edition = ed.AsString();
                // Windows 11 still says "Windows 10" in ProductName; the build number tells.
                int build;
                if (w.ProductName.StartsWith("Windows 10") && int.TryParse(w.Build, out build) && build >= 22000)
                    w.ProductName = "Windows 11" + w.ProductName.Substring(10);
                w.FindUsers(tag);
            }
            catch (Exception)
            {
                w.Dispose();
                throw;
            }
            return w;
        }

        private HiveInfo Add(HiveKind kind, string label, string file, string mount, string real, string user)
        {
            HiveInfo h = new HiveInfo { Kind = kind, Label = label, File = file, Mount = mount, RealRoot = real, UserName = user };
            Hives.Add(h);
            return h;
        }

        // Real accounts (S-1-5-21-...) from the ProfileList, plus the profile new accounts are copied from.
        private void FindUsers(string tag)
        {
            HiveInfo sw = Hive(HiveKind.Software);
            string pl = @"Microsoft\Windows NT\CurrentVersion\ProfileList";
            int i = 0;
            foreach (string sid in SubKeys(sw, pl))
            {
                if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) || sid.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) continue;
                RegVal p = Get(sw, pl + "\\" + sid, "ProfileImagePath");
                string dir = p == null ? null : MapPath(p.AsString());
                if (dir == null) continue;
                string nt = Path.Combine(dir, "NTUSER.DAT");
                if (!(Store is MemStore) && !System.IO.File.Exists(nt)) continue;
                string name = RegStore.Leaf(dir.Replace('/', '\\').TrimEnd('\\'));
                i++;
                Add(HiveKind.User, name, nt, tag + "U" + i, "HKEY_CURRENT_USER", name);
                string cls = Path.Combine(dir, @"AppData\Local\Microsoft\Windows\UsrClass.dat");
                if (Store is MemStore || System.IO.File.Exists(cls))
                    Add(HiveKind.UserClasses, name + " \u00B7 Classes", cls, tag + "C" + i, "HKEY_CURRENT_USER\\Software\\Classes", name);
            }
            string def = Path.Combine(Root, @"Users\Default\NTUSER.DAT");
            if (Store is MemStore || System.IO.File.Exists(def))
                Add(HiveKind.DefaultUser, "Default user", def, tag + "DU", "HKEY_CURRENT_USER", "Default user");
        }

        // "C:\Users\ron" or "%SystemDrive%\Users\ron" as it is on this Windows' drive.
        public string MapPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return null;
            p = Environment.ExpandEnvironmentVariables(
                p.Replace("%SystemDrive%", "C:").Replace("%systemdrive%", "C:")
                 .Replace("%SystemRoot%", "C:\\Windows").Replace("%systemroot%", "C:\\Windows").Replace("%windir%", "C:\\Windows"));
            if (p.StartsWith("\\SystemRoot\\", StringComparison.OrdinalIgnoreCase)) p = "C:\\Windows\\" + p.Substring(12);
            if (p.StartsWith("\\??\\")) p = p.Substring(4);
            if (p.StartsWith("system32\\", StringComparison.OrdinalIgnoreCase)) p = "C:\\Windows\\" + p;
            if (p.Length >= 3 && p[1] == ':' && p[2] == '\\') return Root + p.Substring(3);
            return null;
        }

        public HiveInfo Hive(HiveKind k) { foreach (HiveInfo h in Hives) if (h.Kind == k) return h; return null; }

        public List<HiveInfo> Users
        {
            get { List<HiveInfo> l = new List<HiveInfo>(); foreach (HiveInfo h in Hives) if (h.IsUser) l.Add(h); return l; }
        }

        public HiveInfo ClassesOf(HiveInfo user)
        {
            foreach (HiveInfo h in Hives) if (h.Kind == HiveKind.UserClasses && h.UserName == user.UserName) return h;
            return null;
        }

        public void Ensure(HiveInfo h)
        {
            if (h.Loaded) return;
            Store.Mount(h.Mount, h.File);
            h.Loaded = true;
        }

        public string Key(HiveInfo h, string path) { Ensure(h); return RegStore.Join(h.Mount, path); }

        public string RealPath(HiveInfo h, string path) { return RegStore.Join(h.RealRoot, path); }
        public string ShortPath(HiveInfo h, string path) { return RegStore.Join(h.Short, path); }

        // ---- reading ----
        public RegVal Get(HiveInfo h, string path, string name) { return Store.Get(Key(h, path), name); }
        public List<string> SubKeys(HiveInfo h, string path) { return Store.SubKeys(Key(h, path)); }
        public List<RegVal> Values(HiveInfo h, string path) { return Store.Values(Key(h, path)); }
        public bool KeyExists(HiveInfo h, string path) { return Store.KeyExists(Key(h, path)); }

        public uint? Dword(HiveInfo h, string path, string name)
        {
            RegVal v = Get(h, path, name);
            if (v == null) return null;
            uint? d = v.AsDword();
            uint parsed;
            if (d == null && v.IsText && uint.TryParse(v.AsString(), out parsed)) d = parsed;
            return d;
        }

        public string String(HiveInfo h, string path, string name)
        {
            RegVal v = Get(h, path, name);
            return v == null ? null : v.AsString();
        }

        // ---- writing (journaled) ----

        // Groups the writes in `work` into one change. A failure undoes what the group had done and rethrows.
        public void Batch(string what, string where, Action work)
        {
            if (batch != null) { work(); return; }
            RegChange c = new RegChange { What = what, Where = where };
            batch = c;
            try { work(); }
            catch (Exception)
            {
                batch = null;
                RunUndo(c);
                throw;
            }
            batch = null;
            if (c.Steps > 0)
            {
                Changes.Add(c);
                if (ChangesChanged != null) ChangesChanged();
            }
        }

        private void Record(Action undo, string what, string where)
        {
            if (batch != null) { batch.Undo.Add(undo); batch.Steps++; return; }
            RegChange c = new RegChange { What = what, Where = where };
            c.Undo.Add(undo); c.Steps = 1;
            Changes.Add(c);
            if (ChangesChanged != null) ChangesChanged();
        }

        private string TopMissing(string key)
        {
            string top = null;
            for (string k = key; k.Length > 0 && !Store.KeyExists(k); k = RegStore.Parent(k)) top = k;
            return top;
        }

        public void Set(HiveInfo h, string path, RegVal v)
        {
            string key = Key(h, path);
            RegVal before = Store.Get(key, v.Name);
            if (v.SameAs(before)) return;
            BackUp(h);
            string created = before == null ? TopMissing(key) : null;
            Store.Set(key, v);
            RegStore s = Store;
            RegVal old = before;
            Record(delegate
            {
                if (created != null) s.DeleteKey(created);
                else if (old == null) s.DeleteValue(key, v.Name);
                else s.Set(key, old);
            }, "Set " + (v.Name.Length == 0 ? "(Default)" : v.Name), ShortPath(h, path));
        }

        public void DeleteValue(HiveInfo h, string path, string name)
        {
            string key = Key(h, path);
            RegVal before = Store.Get(key, name);
            if (before == null) return;
            BackUp(h);
            Store.DeleteValue(key, name);
            RegStore s = Store;
            Record(delegate { s.Set(key, before); }, "Delete " + (name.Length == 0 ? "(Default)" : name), ShortPath(h, path));
        }

        public void CreateKey(HiveInfo h, string path)
        {
            string key = Key(h, path);
            string created = TopMissing(key);
            if (created == null) return;
            BackUp(h);
            Store.CreateKey(key);
            RegStore s = Store;
            Record(delegate { s.DeleteKey(created); }, "New key " + RegStore.Leaf(path), ShortPath(h, path));
        }

        public void DeleteKey(HiveInfo h, string path)
        {
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("The top of a hive can't be deleted.");
            string key = Key(h, path);
            if (!Store.KeyExists(key)) return;
            BackUp(h);
            RegTree snap = Store.Snapshot(key);
            Store.DeleteKey(key);
            RegStore s = Store;
            Record(delegate { s.Restore(key, snap); }, "Delete key " + RegStore.Leaf(path), ShortPath(h, path));
        }

        public void RenameKey(HiveInfo h, string path, string newName)
        {
            string key = Key(h, path);
            BackUp(h);
            Store.RenameKey(key, newName);
            RegStore s = Store;
            string renamed = RegStore.Join(RegStore.Parent(key), newName), oldName = RegStore.Leaf(key);
            Record(delegate { s.RenameKey(renamed, oldName); }, "Rename key " + oldName + " to " + newName, ShortPath(h, RegStore.Parent(path)));
        }

        public void RenameValue(HiveInfo h, string path, string oldName, string newName)
        {
            RegVal v = Get(h, path, oldName);
            if (v == null) return;
            if (Get(h, path, newName) != null) throw new IOException("A value named \"" + newName + "\" already exists.");
            Batch("Rename " + oldName + " to " + newName, ShortPath(h, path), delegate
            {
                Set(h, path, v.Clone(newName));
                DeleteValue(h, path, oldName);
            });
        }

        // A file of this Windows (Group Policy's Registry.pol, gpt.ini): backed up once, journaled.
        public void WriteFile(string path, byte[] data, string what)
        {
            byte[] before = System.IO.File.Exists(path) ? System.IO.File.ReadAllBytes(path) : null;
            BackUpFile(path, before);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            System.IO.File.WriteAllBytes(path, data);
            Record(delegate
            {
                if (before == null) System.IO.File.Delete(path);
                else System.IO.File.WriteAllBytes(path, before);
            }, what, path);
        }

        public bool CanUndo { get { return Changes.Count > 0; } }

        public RegChange UndoLast()
        {
            if (Changes.Count == 0) return null;
            RegChange c = Changes[Changes.Count - 1];
            RunUndo(c);
            Changes.RemoveAt(Changes.Count - 1);
            if (ChangesChanged != null) ChangesChanged();
            return c;
        }

        private static void RunUndo(RegChange c)
        {
            for (int i = c.Undo.Count - 1; i >= 0; i--) c.Undo[i]();
        }

        public int UndoAll()
        {
            int n = 0;
            while (Changes.Count > 0) { UndoLast(); n++; }
            return n;
        }

        // ---- backups ----

        private string EnsureBackupDir()
        {
            if (BackupDir != null) return BackupDir;
            string d = Path.Combine(Root, BackupFolder + "\\" + DateTime.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture));
            if (!(Store is MemStore)) Directory.CreateDirectory(d);
            BackupDir = d;
            return d;
        }

        private void Manifest(string kind, string original, string saved)
        {
            if (Store is MemStore) return;
            string rel = original.StartsWith(Root, StringComparison.OrdinalIgnoreCase) ? original.Substring(Root.Length) : original;
            System.IO.File.AppendAllText(Path.Combine(EnsureBackupDir(), "backup.txt"), kind + "|" + rel + "|" + saved + "\r\n", Encoding.UTF8);
        }

        private void BackUp(HiveInfo h)
        {
            if (h.BackedUp) return;
            string dir = EnsureBackupDir();
            string name = h.Kind == HiveKind.User || h.Kind == HiveKind.UserClasses
                ? h.Kind.ToString() + "-" + Safe(h.UserName) + ".hiv" : h.Label.TrimStart('.') + ".hiv";
            if (h.Kind == HiveKind.DefaultUser) name = "DefaultUser.hiv";
            Store.Save(h.Mount, Path.Combine(dir, name));
            Manifest("hive", h.File, name);
            h.BackedUp = true;
        }

        private void BackUpFile(string path, byte[] before)
        {
            if (!backedFiles.Add(path) || Store is MemStore) return;
            string dir = EnsureBackupDir();
            string name = "";
            if (before != null)
            {
                name = "file" + backedFiles.Count + "-" + Path.GetFileName(path);
                System.IO.File.WriteAllBytes(Path.Combine(dir, name), before);
            }
            Manifest("file", path, name);
        }

        private static string Safe(string s)
        {
            StringBuilder sb = new StringBuilder();
            foreach (char c in s ?? "") sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }

        public static List<RegBackup> Backups(string root)
        {
            List<RegBackup> l = new List<RegBackup>();
            string d = Path.Combine(root, BackupFolder);
            if (!Directory.Exists(d)) return l;
            foreach (string dir in Directory.GetDirectories(d))
            {
                string m = Path.Combine(dir, "backup.txt");
                if (!System.IO.File.Exists(m)) continue;
                DateTime t;
                if (!DateTime.TryParseExact(Path.GetFileName(dir), "yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                    t = Directory.GetCreationTime(dir);
                RegBackup b = new RegBackup { Dir = dir, Root = root, Time = t };
                foreach (string line in System.IO.File.ReadAllLines(m))
                {
                    string[] p = line.Split('|');
                    if (p.Length == 3) b.Items.Add(p);
                }
                if (b.Items.Count > 0) l.Add(b);
            }
            l.Sort(delegate(RegBackup a, RegBackup b2) { return b2.Time.CompareTo(a.Time); });
            return l;
        }

        // Puts a backup back. The Windows' hives must not be loaded (close the session first). The hive's transaction
        // logs are moved aside, so Windows does not replay newer changes onto the restored file.
        public static void RestoreBackup(RegBackup b, Action<string> log)
        {
            string root = b.Root.EndsWith("\\") ? b.Root : b.Root + "\\";
            foreach (string[] i in b.Items)
            {
                string target = Path.Combine(root, i[1]);
                if (i[0] == "file")
                {
                    if (i[2].Length == 0) { if (System.IO.File.Exists(target)) System.IO.File.Delete(target); }
                    else System.IO.File.Copy(Path.Combine(b.Dir, i[2]), target, true);
                    log("Put back " + i[1]);
                    continue;
                }
                foreach (string ext in new[] { ".LOG1", ".LOG2", ".LOG" })
                {
                    string lg = target + ext;
                    if (!System.IO.File.Exists(lg)) continue;
                    string aside = lg + ".dcold";
                    if (System.IO.File.Exists(aside)) System.IO.File.Delete(aside);
                    System.IO.File.SetAttributes(lg, FileAttributes.Normal);
                    System.IO.File.Move(lg, aside);
                }
                System.IO.File.SetAttributes(target, FileAttributes.Normal);
                System.IO.File.Copy(Path.Combine(b.Dir, i[2]), target, true);
                log("Put back " + i[1]);
            }
        }

        // ---- addresses ----

        // "HKLM\SOFTWARE\x", "HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\x", "HKCU\...", "Computer\..." -> hive + path.
        public bool Resolve(string typed, HiveInfo user, out HiveInfo hive, out string path)
        {
            hive = null; path = "";
            string s = (typed ?? "").Trim().Trim('[', ']').Trim('\\');
            if (s.StartsWith("Computer\\", StringComparison.OrdinalIgnoreCase)) s = s.Substring(9);
            string[] parts = s.Split(new[] { '\\' }, 2);
            string head = parts[0].ToUpperInvariant(), rest = parts.Length > 1 ? parts[1] : "";
            if (head == "HKEY_LOCAL_MACHINE") head = "HKLM";
            if (head == "HKEY_CURRENT_USER") head = "HKCU";
            if (head == "HKEY_USERS") head = "HKU";
            if (head == "HKEY_CLASSES_ROOT") head = "HKCR";
            Func<string, string, string> after = delegate(string str, string prefix)
            {
                if (str.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return "";
                return str.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase) ? str.Substring(prefix.Length + 1) : null;
            };
            string r;
            if (head == "HKLM")
            {
                if ((r = after(rest, "SOFTWARE")) != null) { hive = Hive(HiveKind.Software); path = r; }
                else if ((r = after(rest, "SYSTEM")) != null)
                {
                    hive = Hive(HiveKind.System);
                    string c = after(r, "CurrentControlSet");
                    path = c != null ? RegStore.Join(Ccs, c) : r;
                }
            }
            else if (head == "HKCR") { hive = Hive(HiveKind.Software); path = RegStore.Join("Classes", rest); }
            else if (head == "HKCU" && user != null)
            {
                HiveInfo cls = ClassesOf(user);
                if (cls != null && (r = after(rest, "Software\\Classes")) != null) { hive = cls; path = r; }
                else { hive = user; path = rest; }
            }
            else if (head == "HKU")
            {
                if ((r = after(rest, ".DEFAULT")) != null) { hive = Hive(HiveKind.Default); path = r; }
            }
            else
            {
                // A hive by its label ("ron\Software\...", "SOFTWARE\...").
                foreach (HiveInfo h in Hives)
                    if ((r = after(s, h.Label)) != null) { hive = h; path = r; break; }
            }
            return hive != null;
        }

        public void Dispose()
        {
            foreach (HiveInfo h in Hives)
            {
                if (!h.Loaded) continue;
                if (Store.Unmount(h.Mount)) h.Loaded = false;
            }
        }
    }
}
