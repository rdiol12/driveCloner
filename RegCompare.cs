// Compare a saved copy of the registry (DriveCloner-RegBackup) with the registry as it is now: every value and key
// that was added, removed or changed since, and putting single differences back. The saved hive file is loaded next
// to the live one (read only, then unloaded); what is needed to put a difference back is kept in memory.
using System;
using System.Collections.Generic;
using System.IO;

namespace DriveCloner
{
    internal sealed class RegDiff
    {
        public HiveInfo Hive;
        public string Path = "";
        public string Value;            // null: the whole key
        public string Kind = "";        // added, removed, changed
        public RegVal Old, Now;
        public RegTree OldKey;          // a removed key, to put back (null if it was too big)

        public string Where { get { return Value == null ? Path : Path + " › " + (Value.Length == 0 ? "(Default)" : Value); } }
        public string What
        {
            get
            {
                if (Value == null) return Kind == "added" ? "Key added" : Kind == "removed" ? "Key removed" : "Key changed";
                return Kind == "added" ? "Value added" : Kind == "removed" ? "Value removed" : "Value changed";
            }
        }
        public string Detail
        {
            get
            {
                if (Value == null) return "";
                if (Kind == "added") return Now.Display();
                if (Kind == "removed") return "was " + Old.Display();
                return Old.Display() + "  →  " + Now.Display();
            }
        }
        public bool CanPutBack { get { return Value != null || Kind == "added" || OldKey != null; } }
    }

    internal static class RegCompare
    {
        public const int MaxDiffs = 5000, MaxKeyCopy = 5000;
        private static int session;

        // The differences between backup b and now, for the hives b holds. progress(keys looked at); stop() ends early.
        public static List<RegDiff> Compare(OfflineWindows w, RegBackup b, Action<int> progress, Func<bool> stop)
        {
            List<RegDiff> l = new List<RegDiff>();
            int[] seen = { 0 };
            foreach (string[] item in b.Items)
            {
                if (item[0] != "hive" || item[2].Length == 0) continue;
                HiveInfo h = HiveFor(w, item[1]);
                if (h == null) continue;
                string mount = "DC_CMP" + System.Threading.Interlocked.Increment(ref session) + "_" + h.Kind;
                w.Store.Mount(mount, System.IO.Path.Combine(b.Dir, item[2]));
                try { Diff(w.Store, mount, w.Key(h, ""), "", h, l, seen, progress, stop); }
                finally { w.Store.Unmount(mount); }
            }
            return l;
        }

        // The hive of this Windows that the backup line "Windows\System32\config\SOFTWARE" was saved from.
        public static HiveInfo HiveFor(OfflineWindows w, string rel)
        {
            string want = rel.Replace('/', '\\').TrimStart('\\');
            foreach (HiveInfo h in w.Hives)
            {
                string f = h.File.Replace('/', '\\');
                string root = w.Root.Replace('/', '\\');
                if (f.StartsWith(root, StringComparison.OrdinalIgnoreCase)) f = f.Substring(root.Length);
                if (string.Equals(f.TrimStart('\\'), want, StringComparison.OrdinalIgnoreCase)) return h;
            }
            return null;
        }

        private static void Diff(RegStore s, string oldRoot, string nowRoot, string path, HiveInfo h, List<RegDiff> l, int[] seen, Action<int> progress, Func<bool> stop)
        {
            if (l.Count >= MaxDiffs || (stop != null && stop())) return;
            if (++seen[0] % 1000 == 0 && progress != null) progress(seen[0]);
            string ok = RegStore.Join(oldRoot, path), nk = RegStore.Join(nowRoot, path);

            Dictionary<string, RegVal> now = new Dictionary<string, RegVal>(StringComparer.OrdinalIgnoreCase);
            foreach (RegVal v in s.Values(nk)) now[v.Name] = v;
            foreach (RegVal v in s.Values(ok))
            {
                RegVal n;
                if (!now.TryGetValue(v.Name, out n)) l.Add(new RegDiff { Hive = h, Path = path, Value = v.Name, Kind = "removed", Old = v });
                else
                {
                    if (!v.SameAs(n)) l.Add(new RegDiff { Hive = h, Path = path, Value = v.Name, Kind = "changed", Old = v, Now = n });
                    now.Remove(v.Name);
                }
            }
            foreach (RegVal n in now.Values) l.Add(new RegDiff { Hive = h, Path = path, Value = n.Name, Kind = "added", Now = n });

            HashSet<string> nowKids = new HashSet<string>(s.SubKeys(nk), StringComparer.OrdinalIgnoreCase);
            foreach (string k in s.SubKeys(ok))
            {
                string p = path.Length == 0 ? k : path + "\\" + k;
                if (nowKids.Remove(k)) { Diff(s, oldRoot, nowRoot, p, h, l, seen, progress, stop); continue; }
                RegDiff d = new RegDiff { Hive = h, Path = p, Kind = "removed" };
                string full = RegStore.Join(oldRoot, p);
                if (Count(s, full, MaxKeyCopy) < MaxKeyCopy) d.OldKey = s.Snapshot(full);
                l.Add(d);
            }
            foreach (string k in nowKids) l.Add(new RegDiff { Hive = h, Path = path.Length == 0 ? k : path + "\\" + k, Kind = "added" });
        }

        private static int Count(RegStore s, string key, int limit)
        {
            int n = 1;
            foreach (string k in s.SubKeys(key)) { n += Count(s, RegStore.Join(key, k), limit - n); if (n >= limit) break; }
            return n;
        }

        // Undo one difference: the old value back, an added one removed, a removed key restored, an added key deleted.
        public static void PutBack(OfflineWindows w, RegDiff d)
        {
            string where = w.ShortPath(d.Hive, d.Path);
            w.Batch("Put back: " + d.What.ToLowerInvariant() + " " + (d.Value == null ? RegStore.Leaf(d.Path) : (d.Value.Length == 0 ? "(Default)" : d.Value)), where, delegate
            {
                if (d.Value != null)
                {
                    if (d.Kind == "added") w.DeleteValue(d.Hive, d.Path, d.Value);
                    else w.Set(d.Hive, d.Path, d.Old.Clone());
                }
                else if (d.Kind == "added") w.DeleteKey(d.Hive, d.Path);
                else if (d.OldKey != null) Restore(w, d.Hive, d.Path, d.OldKey);
                else throw new InvalidOperationException("This key was too big to keep in memory; put the whole saved copy back instead.");
            });
        }

        private static void Restore(OfflineWindows w, HiveInfo h, string path, RegTree t)
        {
            w.CreateKey(h, path);
            foreach (RegVal v in t.Values) w.Set(h, path, v.Clone());
            foreach (RegTree k in t.Kids) Restore(w, h, path + "\\" + k.Name, k);
        }
    }
}
