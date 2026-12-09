// .reg files for the offline registry editor: export a key (with the paths Windows itself uses, so the file also
// imports on a running Windows) and import one into the offline Windows (HKLM\SOFTWARE, HKLM\SYSTEM - with
// CurrentControlSet mapped to the right ControlSet00x -, HKCU of a chosen account, HKCR, HKU\.DEFAULT).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DriveCloner
{
    internal static class RegFile
    {
        public const string Header = "Windows Registry Editor Version 5.00";

        public static int Export(OfflineWindows w, HiveInfo h, string path, string file)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Header).Append("\r\n\r\n");
            int keys = 0;
            Write(w, h, path, sb, ref keys);
            File.WriteAllText(file, sb.ToString(), Encoding.Unicode);
            return keys;
        }

        private static void Write(OfflineWindows w, HiveInfo h, string path, StringBuilder sb, ref int keys)
        {
            keys++;
            sb.Append('[').Append(w.RealPath(h, path)).Append("]\r\n");
            foreach (RegVal v in w.Values(h, path)) sb.Append(Line(v)).Append("\r\n");
            sb.Append("\r\n");
            foreach (string s in w.SubKeys(h, path)) Write(w, h, RegStore.Join(path, s), sb, ref keys);
        }

        public static string Line(RegVal v)
        {
            string name = v.Name.Length == 0 ? "@" : "\"" + Escape(v.Name) + "\"";
            if (v.Type == RegVal.SZ) return name + "=\"" + Escape(v.AsString()) + "\"";
            if (v.Type == RegVal.DWORD && v.Data.Length == 4)
                return name + "=dword:" + BitConverter.ToUInt32(v.Data, 0).ToString("x8", CultureInfo.InvariantCulture);
            string prefix = name + "=" + (v.Type == RegVal.BINARY ? "hex:" : "hex(" + v.Type.ToString("x", CultureInfo.InvariantCulture) + "):");
            StringBuilder sb = new StringBuilder(prefix);
            int col = prefix.Length;
            for (int i = 0; i < v.Data.Length; i++)
            {
                string b = v.Data[i].ToString("x2", CultureInfo.InvariantCulture) + (i < v.Data.Length - 1 ? "," : "");
                if (col + b.Length > 77 && i < v.Data.Length) { sb.Append("\\\r\n  "); col = 2; }
                sb.Append(b); col += b.Length;
            }
            return sb.ToString();
        }

        private static string Escape(string s) { return (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\""); }

        public sealed class Result { public int Keys, Values, Deleted, Skipped; public readonly List<string> Problems = new List<string>(); }

        // Everything in one journaled change, so the whole import can be undone at once.
        public static Result Import(OfflineWindows w, string file, HiveInfo user)
        {
            string text = ReadText(file);
            Result r = new Result();
            w.Batch("Imported " + Path.GetFileName(file), file, delegate { Apply(w, text, user, r); });
            return r;
        }

        private static string ReadText(string file)
        {
            byte[] b = File.ReadAllBytes(file);
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
            return Encoding.Default.GetString(b);
        }

        public static void Apply(OfflineWindows w, string text, HiveInfo user, Result r)
        {
            List<string> lines = new List<string>();
            StringBuilder cur = null;
            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string l = raw;
                if (cur != null) { cur.Append(l.TrimStart()); l = null; }
                else cur = new StringBuilder(l);
                string s = cur.ToString();
                if (s.EndsWith("\\") && !s.TrimStart().StartsWith("[") && s.Contains("=")) { cur.Length--; continue; }
                lines.Add(s);
                cur = null;
            }
            if (cur != null) lines.Add(cur.ToString());

            HiveInfo hive = null;
            string path = null;
            bool skip = true;
            foreach (string line0 in lines)
            {
                string line = line0.Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith(Header) || line.StartsWith("REGEDIT4")) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    string k = line.Substring(1, line.Length - 2);
                    bool del = k.StartsWith("-");
                    if (del) k = k.Substring(1);
                    if (!w.Resolve(k, user, out hive, out path))
                    {
                        skip = true; r.Skipped++;
                        if (r.Problems.Count < 10) r.Problems.Add("Not in this Windows' registry, skipped: " + k);
                        continue;
                    }
                    skip = del;
                    if (del) { if (path.Length > 0) { w.DeleteKey(hive, path); r.Deleted++; } continue; }
                    w.CreateKey(hive, path);
                    r.Keys++;
                    continue;
                }
                if (skip || hive == null) continue;
                string name;
                int eq = NameEnd(line, out name);
                if (eq < 0) { if (r.Problems.Count < 10) r.Problems.Add("Could not read: " + line); continue; }
                string data = line.Substring(eq + 1).Trim();
                if (data == "-") { w.DeleteValue(hive, path, name); r.Deleted++; continue; }
                RegVal v = Parse(name, data);
                if (v == null) { if (r.Problems.Count < 10) r.Problems.Add("Could not read: " + line); continue; }
                w.Set(hive, path, v);
                r.Values++;
            }
        }

        // Position of the '=' after the value name ("name" or @); -1 if the line is not a value.
        private static int NameEnd(string line, out string name)
        {
            name = null;
            if (line.StartsWith("@"))
            {
                name = "";
                int e = line.IndexOf('=');
                return e;
            }
            if (!line.StartsWith("\"")) return -1;
            StringBuilder sb = new StringBuilder();
            int i = 1;
            for (; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '\\' && i + 1 < line.Length) { sb.Append(line[++i]); continue; }
                if (c == '"') break;
                sb.Append(c);
            }
            name = sb.ToString();
            int eq = line.IndexOf('=', i + 1);
            return eq;
        }

        public static RegVal Parse(string name, string data)
        {
            if (data.StartsWith("\""))
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 1; i < data.Length; i++)
                {
                    char c = data[i];
                    if (c == '\\' && i + 1 < data.Length) { sb.Append(data[++i]); continue; }
                    if (c == '"') break;
                    sb.Append(c);
                }
                return RegVal.Str(name, sb.ToString());
            }
            if (data.StartsWith("dword:", StringComparison.OrdinalIgnoreCase))
            {
                uint d;
                if (!uint.TryParse(data.Substring(6), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out d)) return null;
                return RegVal.Dword(name, d);
            }
            int type = -1;
            string hex = null;
            if (data.StartsWith("hex:", StringComparison.OrdinalIgnoreCase)) { type = RegVal.BINARY; hex = data.Substring(4); }
            else if (data.StartsWith("hex(", StringComparison.OrdinalIgnoreCase))
            {
                int close = data.IndexOf("):", StringComparison.Ordinal);
                if (close < 0 || !int.TryParse(data.Substring(4, close - 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out type)) return null;
                hex = data.Substring(close + 2);
            }
            if (hex == null) return null;
            List<byte> bytes = new List<byte>();
            foreach (string p in hex.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                byte b;
                if (!byte.TryParse(p.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return null;
                bytes.Add(b);
            }
            return new RegVal { Name = name, Type = type, Data = bytes.ToArray() };
        }
    }
}
