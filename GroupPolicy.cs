// Group Policy for a Windows that is not running - what gpedit.msc does, from the rescue USB, and on Windows Home
// too (Home has the policy definitions but no editor).
//
//  - The settings and their texts come from that Windows' own PolicyDefinitions folder (*.admx + <language>\*.adml),
//    so the list is exactly what gpedit would show for that version.
//  - A setting is stored the way gpedit stores it: in the local Group Policy object
//    (Windows\System32\GroupPolicy\Machine|User\Registry.pol, version bumped in gpt.ini, the registry extension
//    listed), so it shows up in gpedit later and Windows keeps applying it.
//  - Computer settings are also written straight into the offline registry, so they work from the very next start
//    even before Group Policy runs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace DriveCloner
{
    // ---- Registry.pol ----------------------------------------------------------------------------------------------

    internal sealed class PolEntry
    {
        public string Key = "", Value = "";
        public int Type;
        public byte[] Data = new byte[0];

        public RegVal AsRegVal(string name) { return new RegVal { Name = name ?? Value, Type = Type, Data = (byte[])Data.Clone() }; }
        public static PolEntry From(string key, RegVal v) { return new PolEntry { Key = key, Value = v.Name, Type = v.Type, Data = (byte[])v.Data.Clone() }; }
        public bool Is(string key, string value)
        {
            return string.Equals(Key, key, StringComparison.OrdinalIgnoreCase) && string.Equals(Value, value, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class PolFile
    {
        private const uint Signature = 0x67655250;   // "PReg"

        public static List<PolEntry> Read(byte[] b)
        {
            List<PolEntry> l = new List<PolEntry>();
            if (b == null || b.Length < 8 || BitConverter.ToUInt32(b, 0) != Signature) return l;
            int i = 8;
            while (i + 2 <= b.Length)
            {
                if (Ch(b, i) != '[') break;
                i += 2;
                string key = Str(b, ref i); Expect(b, ref i, ';');
                string val = Str(b, ref i); Expect(b, ref i, ';');
                int type = BitConverter.ToInt32(b, i); i += 4; Expect(b, ref i, ';');
                int size = BitConverter.ToInt32(b, i); i += 4; Expect(b, ref i, ';');
                if (size < 0 || i + size > b.Length) break;
                byte[] d = new byte[size];
                Buffer.BlockCopy(b, i, d, 0, size); i += size;
                Expect(b, ref i, ']');
                l.Add(new PolEntry { Key = key, Value = val, Type = type, Data = d });
            }
            return l;
        }

        private static char Ch(byte[] b, int i) { return (char)(b[i] | b[i + 1] << 8); }
        private static void Expect(byte[] b, ref int i, char c)
        {
            if (i + 2 > b.Length || Ch(b, i) != c) throw new InvalidDataException("Registry.pol is damaged.");
            i += 2;
        }
        private static string Str(byte[] b, ref int i)
        {
            StringBuilder sb = new StringBuilder();
            while (i + 2 <= b.Length)
            {
                char c = Ch(b, i); i += 2;
                if (c == '\0') break;
                sb.Append(c);
            }
            return sb.ToString();
        }

        public static byte[] Write(List<PolEntry> entries)
        {
            using (MemoryStream ms = new MemoryStream())
            using (BinaryWriter w = new BinaryWriter(ms))
            {
                w.Write(Signature); w.Write(1);
                foreach (PolEntry e in entries)
                {
                    W(w, "["); W(w, e.Key + "\0"); W(w, ";"); W(w, e.Value + "\0"); W(w, ";");
                    w.Write(e.Type); W(w, ";"); w.Write(e.Data.Length); W(w, ";"); w.Write(e.Data); W(w, "]");
                }
                w.Flush();
                return ms.ToArray();
            }
        }

        private static void W(BinaryWriter w, string s) { w.Write(Encoding.Unicode.GetBytes(s)); }
    }

    // ---- policy definitions (ADMX / ADML) --------------------------------------------------------------------------

    internal sealed class PolValue
    {
        public bool Delete;
        public uint? Dec;
        public ulong? LongDec;
        public string Str;

        public RegVal ToRegVal(string name, bool expandable)
        {
            if (Dec != null) return RegVal.Dword(name, Dec.Value);
            if (LongDec != null) return RegVal.Qword(name, LongDec.Value);
            return expandable ? RegVal.Expand(name, Str ?? "") : RegVal.Str(name, Str ?? "");
        }

        public bool Matches(PolEntry e)
        {
            if (e == null || Delete) return false;
            RegVal v = e.AsRegVal(null);
            if (Dec != null) { uint? d = v.AsDword(); uint p; if (d == null && v.IsText && uint.TryParse(v.AsString(), out p)) d = p; return d == Dec; }
            if (LongDec != null) return v.AsQword() == LongDec;
            return v.IsText && string.Equals(v.AsString(), Str ?? "", StringComparison.Ordinal);
        }
    }

    internal sealed class PolListItem { public string Key, ValueName; public PolValue Value; }

    internal sealed class AdmxEnumItem { public string Display; public PolValue Value; public List<PolListItem> ValueList; }

    internal sealed class AdmxElement
    {
        public string Kind, Id, Key, ValueName, ValuePrefix;
        public bool Required, StoreAsText, Expandable, Additive, ExplicitValue, Soft;
        public ulong Min, Max = uint.MaxValue;
        public int MaxLength = 1023;
        public PolValue TrueValue, FalseValue;
        public List<PolListItem> TrueList, FalseList;
        public List<AdmxEnumItem> Items = new List<AdmxEnumItem>();
        // From the presentation (ADML):
        public string Label, Default;
        public bool DefaultChecked;
        public int DefaultItem;
    }

    internal sealed class AdmxPolicy
    {
        public string Id, Name, Display, Explain = "", Class = "Machine", Key = "", ValueName, Category, SupportedOn = "", File;
        public PolValue EnabledValue, DisabledValue;
        public List<PolListItem> EnabledList, DisabledList;
        public readonly List<AdmxElement> Elements = new List<AdmxElement>();
        public readonly List<string> PresentationText = new List<string>();   // plain <text> lines, in order, with "\u0001<id>" for elements
        public bool ForMachine { get { return Class == "Machine" || Class == "Both"; } }
        public bool ForUser { get { return Class == "User" || Class == "Both"; } }
    }

    internal sealed class AdmxCategory
    {
        public string Id, Display, Parent;
        public readonly List<AdmxCategory> Kids = new List<AdmxCategory>();
        public readonly List<AdmxPolicy> Policies = new List<AdmxPolicy>();
    }

    internal sealed class AdmxSet
    {
        public readonly Dictionary<string, AdmxCategory> Categories = new Dictionary<string, AdmxCategory>(StringComparer.OrdinalIgnoreCase);
        public readonly List<AdmxPolicy> Policies = new List<AdmxPolicy>();
        public readonly List<AdmxCategory> Roots = new List<AdmxCategory>();
        public string Language = "";
        public int Files, Failed;

        // Categories (and their sub-categories) that hold at least one policy for that side.
        public bool Has(AdmxCategory c, bool user)
        {
            foreach (AdmxPolicy p in c.Policies) if (user ? p.ForUser : p.ForMachine) return true;
            foreach (AdmxCategory k in c.Kids) if (Has(k, user)) return true;
            return false;
        }
    }

    internal static class Admx
    {
        public static string Folder(string root) { return Path.Combine(root, @"Windows\PolicyDefinitions"); }

        public static AdmxSet Load(string dir, Action<string> status)
        {
            AdmxSet set = new AdmxSet();
            if (!Directory.Exists(dir)) return set;
            string lang = PickLanguage(dir);
            set.Language = lang ?? "";
            Dictionary<string, string> supported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<KeyValuePair<AdmxPolicy, string>> pendingSupported = new List<KeyValuePair<AdmxPolicy, string>>();
            string[] files = Directory.GetFiles(dir, "*.admx");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (string f in files)
            {
                set.Files++;
                if (status != null && set.Files % 20 == 0) status("Reading policy definitions... " + set.Files + " of " + files.Length);
                try { LoadOne(f, lang == null ? null : Path.Combine(Path.Combine(dir, lang), Path.GetFileNameWithoutExtension(f) + ".adml"), set, supported, pendingSupported); }
                catch (Exception) { set.Failed++; }
            }
            foreach (KeyValuePair<AdmxPolicy, string> p in pendingSupported)
            {
                string s;
                if (supported.TryGetValue(p.Value, out s)) p.Key.SupportedOn = s;
            }
            // Tree.
            foreach (AdmxCategory c in set.Categories.Values)
            {
                AdmxCategory parent;
                if (c.Parent != null && set.Categories.TryGetValue(c.Parent, out parent) && parent != c) parent.Kids.Add(c);
                else set.Roots.Add(c);
            }
            foreach (AdmxPolicy p in set.Policies)
            {
                AdmxCategory c;
                if (p.Category != null && set.Categories.TryGetValue(p.Category, out c)) c.Policies.Add(p);
            }
            Comparison<AdmxCategory> byName = delegate(AdmxCategory a, AdmxCategory b) { return string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase); };
            set.Roots.Sort(byName);
            foreach (AdmxCategory c in set.Categories.Values)
            {
                c.Kids.Sort(byName);
                c.Policies.Sort(delegate(AdmxPolicy a, AdmxPolicy b) { return string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase); });
            }
            return set;
        }

        private static string PickLanguage(string dir)
        {
            List<string> have = new List<string>();
            foreach (string d in Directory.GetDirectories(dir))
                if (Directory.GetFiles(d, "*.adml").Length > 0) have.Add(Path.GetFileName(d));
            foreach (string want in new[] { CultureInfo.CurrentUICulture.Name, "en-US" })
                foreach (string h in have) if (string.Equals(h, want, StringComparison.OrdinalIgnoreCase)) return h;
            foreach (string h in have) if (h.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return h;
            return have.Count > 0 ? have[0] : null;
        }

        private static XmlDocument Xml(string file)
        {
            XmlDocument d = new XmlDocument();
            d.XmlResolver = null;
            using (XmlReader r = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null }))
                d.Load(r);
            return d;
        }

        private static IEnumerable<XmlElement> Kids(XmlNode n, string name)
        {
            if (n == null) yield break;
            foreach (XmlNode c in n.ChildNodes)
            {
                XmlElement e = c as XmlElement;
                if (e != null && (name == null || e.LocalName == name)) yield return e;
            }
        }

        private static XmlElement Kid(XmlNode n, string name) { foreach (XmlElement e in Kids(n, name)) return e; return null; }
        private static string A(XmlElement e, string name) { if (e == null) return null; string v = e.GetAttribute(name); return v.Length == 0 ? null : v; }

        private static void LoadOne(string admx, string adml, AdmxSet set, Dictionary<string, string> supported, List<KeyValuePair<AdmxPolicy, string>> pendingSupported)
        {
            XmlElement root = Xml(admx).DocumentElement;
            Dictionary<string, string> strings = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, XmlElement> presentations = new Dictionary<string, XmlElement>(StringComparer.Ordinal);
            if (adml != null && File.Exists(adml))
            {
                XmlElement res = Kid(Xml(adml).DocumentElement, "resources");
                foreach (XmlElement s in Kids(Kid(res, "stringTable"), "string")) strings[s.GetAttribute("id")] = s.InnerText;
                foreach (XmlElement p in Kids(Kid(res, "presentationTable"), "presentation")) presentations[p.GetAttribute("id")] = p;
            }
            Func<string, string> Text = delegate(string r)
            {
                if (r == null) return null;
                if (r.StartsWith("$(string.") && r.EndsWith(")"))
                {
                    string s;
                    return strings.TryGetValue(r.Substring(9, r.Length - 10), out s) ? s : r.Substring(9, r.Length - 10);
                }
                return r;
            };

            // Namespaces: our own prefix, and the prefixes of the files we refer to.
            XmlElement ns = Kid(root, "policyNamespaces");
            string own = "";
            Dictionary<string, string> prefixes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (XmlElement t in Kids(ns, "target")) { own = t.GetAttribute("namespace"); prefixes[t.GetAttribute("prefix")] = own; }
            foreach (XmlElement u in Kids(ns, "using")) prefixes[u.GetAttribute("prefix")] = u.GetAttribute("namespace");
            Func<string, string> Ref = delegate(string r)
            {
                if (r == null) return null;
                int c = r.IndexOf(':');
                if (c < 0) return own + ":" + r;
                string n;
                return (prefixes.TryGetValue(r.Substring(0, c), out n) ? n : r.Substring(0, c)) + ":" + r.Substring(c + 1);
            };

            foreach (XmlElement d in Kids(Kid(Kid(root, "supportedOn"), "definitions"), "definition"))
                supported[own + ":" + d.GetAttribute("name")] = Text(A(d, "displayName"));

            foreach (XmlElement c in Kids(Kid(root, "categories"), "category"))
            {
                AdmxCategory cat = new AdmxCategory { Id = own + ":" + c.GetAttribute("name"), Display = Text(A(c, "displayName")) ?? c.GetAttribute("name") };
                XmlElement pc = Kid(c, "parentCategory");
                if (pc != null) cat.Parent = Ref(pc.GetAttribute("ref"));
                set.Categories[cat.Id] = cat;
            }

            foreach (XmlElement pe in Kids(Kid(root, "policies"), "policy"))
            {
                AdmxPolicy p = new AdmxPolicy
                {
                    Name = pe.GetAttribute("name"),
                    Display = Text(A(pe, "displayName")) ?? pe.GetAttribute("name"),
                    Explain = Text(A(pe, "explainText")) ?? "",
                    Class = A(pe, "class") ?? "Machine",
                    Key = A(pe, "key") ?? "",
                    ValueName = A(pe, "valueName"),
                    File = Path.GetFileName(admx)
                };
                p.Id = own + ":" + p.Name;
                XmlElement pc = Kid(pe, "parentCategory");
                if (pc != null) p.Category = Ref(pc.GetAttribute("ref"));
                XmlElement so = Kid(pe, "supportedOn");
                if (so != null) pendingSupported.Add(new KeyValuePair<AdmxPolicy, string>(p, Ref(so.GetAttribute("ref"))));
                p.EnabledValue = Value(Kid(pe, "enabledValue"));
                p.DisabledValue = Value(Kid(pe, "disabledValue"));
                p.EnabledList = List(Kid(pe, "enabledList"), p.Key);
                p.DisabledList = List(Kid(pe, "disabledList"), p.Key);
                foreach (XmlElement el in Kids(Kid(pe, "elements"), null)) p.Elements.Add(Element(el, p.Key, Text));

                // Presentation: labels and defaults for the elements, plus the plain text lines between them.
                string pres = A(pe, "presentation");
                XmlElement pr;
                if (pres != null && pres.StartsWith("$(presentation.") && presentations.TryGetValue(pres.Substring(15, pres.Length - 16), out pr))
                {
                    foreach (XmlElement x in Kids(pr, null))
                    {
                        string refId = A(x, "refId");
                        if (refId == null) { if (x.LocalName == "text") p.PresentationText.Add(x.InnerText.Trim()); continue; }
                        AdmxElement target = null;
                        foreach (AdmxElement e in p.Elements) if (e.Id == refId) target = e;
                        if (target == null) continue;
                        p.PresentationText.Add("\u0001" + refId);
                        XmlElement lbl = Kid(x, "label");
                        target.Label = (lbl != null ? lbl.InnerText : x.InnerText).Trim();
                        string dv = A(x, "defaultValue");
                        if (dv == null) { XmlElement dve = Kid(x, "default"); if (dve != null) dv = dve.InnerText; }
                        if (dv != null) target.Default = dv;
                        target.DefaultChecked = A(x, "defaultChecked") == "true";
                        int di;
                        if (int.TryParse(A(x, "defaultItem"), out di)) target.DefaultItem = di;
                    }
                }
                foreach (AdmxElement e in p.Elements) if (e.Label == null) e.Label = e.Id;
                set.Policies.Add(p);
            }
        }

        private static PolValue Value(XmlElement holder)
        {
            if (holder == null) return null;
            foreach (XmlElement v in Kids(holder, null))
            {
                switch (v.LocalName)
                {
                    case "delete": return new PolValue { Delete = true };
                    case "decimal": { uint d; uint.TryParse(v.GetAttribute("value"), out d); return new PolValue { Dec = d }; }
                    case "longDecimal": { ulong d; ulong.TryParse(v.GetAttribute("value"), out d); return new PolValue { LongDec = d }; }
                    case "string": return new PolValue { Str = v.InnerText };
                }
            }
            return null;
        }

        private static List<PolListItem> List(XmlElement holder, string defKey)
        {
            if (holder == null) return null;
            string key = A(holder, "defaultKey") ?? defKey;
            List<PolListItem> l = new List<PolListItem>();
            foreach (XmlElement it in Kids(holder, "item"))
                l.Add(new PolListItem { Key = A(it, "key") ?? key, ValueName = A(it, "valueName") ?? "", Value = Value(Kid(it, "value")) ?? new PolValue { Delete = true } });
            return l.Count > 0 ? l : null;
        }

        private static AdmxElement Element(XmlElement el, string defKey, Func<string, string> text)
        {
            AdmxElement e = new AdmxElement
            {
                Kind = el.LocalName,
                Id = el.GetAttribute("id"),
                Key = A(el, "key") ?? defKey,
                ValueName = A(el, "valueName"),
                ValuePrefix = el.HasAttribute("valuePrefix") ? el.GetAttribute("valuePrefix") : null,
                Required = A(el, "required") == "true",
                StoreAsText = A(el, "storeAsText") == "true",
                Expandable = A(el, "expandable") == "true",
                Additive = A(el, "additive") == "true",
                ExplicitValue = A(el, "explicitValue") == "true",
                Soft = A(el, "soft") == "true"
            };
            ulong n;
            if (ulong.TryParse(A(el, "minValue"), out n)) e.Min = n;
            if (ulong.TryParse(A(el, "maxValue"), out n)) e.Max = n;
            int ml;
            if (int.TryParse(A(el, "maxLength"), out ml)) e.MaxLength = ml;
            if (e.Kind == "boolean")
            {
                e.TrueValue = Value(Kid(el, "trueValue"));
                e.FalseValue = Value(Kid(el, "falseValue"));
                e.TrueList = List(Kid(el, "trueList"), e.Key);
                e.FalseList = List(Kid(el, "falseList"), e.Key);
            }
            if (e.Kind == "enum")
                foreach (XmlElement it in Kids(el, "item"))
                    e.Items.Add(new AdmxEnumItem { Display = text(A(it, "displayName")) ?? "", Value = Value(Kid(it, "value")), ValueList = List(Kid(it, "valueList"), e.Key) });
            return e;
        }
    }

    internal enum PolicyState { NotConfigured, Enabled, Disabled }

    // ---- the local Group Policy object of an offline Windows ------------------------------------------------------

    internal sealed class OfflineGpo
    {
        private const string RegistryCse = "{35378EAC-683F-11D2-A89A-00C04FBBCFA2}";
        private const string MachineTool = "{D02B1F72-3407-48AE-BA88-E8213C6761F1}", UserTool = "{D02B1F73-3407-48AE-BA88-E8213C6761F1}";
        private readonly OfflineWindows w;
        public List<PolEntry> Machine, User;

        public OfflineGpo(OfflineWindows win) { w = win; Reload(); }

        public string Folder { get { return Path.Combine(w.Root, @"Windows\System32\GroupPolicy"); } }
        public string PolPath(bool user) { return Path.Combine(Folder, (user ? "User" : "Machine") + "\\Registry.pol"); }

        public void Reload()
        {
            Machine = ReadPol(false);
            User = ReadPol(true);
        }

        private List<PolEntry> ReadPol(bool user)
        {
            if (w.Store is MemStore) return user ? (User ?? new List<PolEntry>()) : (Machine ?? new List<PolEntry>());
            string p = PolPath(user);
            try { return File.Exists(p) ? PolFile.Read(File.ReadAllBytes(p)) : new List<PolEntry>(); }
            catch (Exception) { return new List<PolEntry>(); }
        }

        private static PolEntry Find(List<PolEntry> l, string key, string value)
        {
            foreach (PolEntry e in l) if (e.Is(key, value)) return e;
            return null;
        }

        private static bool Deleted(List<PolEntry> l, string key, string value) { return Find(l, key, "**del." + value) != null; }

        private static bool ListMatches(List<PolEntry> l, List<PolListItem> items)
        {
            if (items == null || items.Count == 0) return false;
            foreach (PolListItem i in items)
            {
                if (i.Value.Delete) { if (!Deleted(l, i.Key, i.ValueName)) return false; }
                else if (!i.Value.Matches(Find(l, i.Key, i.ValueName))) return false;
            }
            return true;
        }

        public PolicyState State(AdmxPolicy p, bool user)
        {
            List<PolEntry> l = user ? User : Machine;
            if (p.ValueName != null)
            {
                PolEntry e = Find(l, p.Key, p.ValueName);
                if (p.DisabledValue != null)
                {
                    if (p.DisabledValue.Delete ? Deleted(l, p.Key, p.ValueName) : p.DisabledValue.Matches(e)) return PolicyState.Disabled;
                }
                else if (Deleted(l, p.Key, p.ValueName) || (p.EnabledValue == null && new PolValue { Dec = 0 }.Matches(e))) return PolicyState.Disabled;
                if (p.EnabledValue != null)
                {
                    if (p.EnabledValue.Delete ? Deleted(l, p.Key, p.ValueName) : p.EnabledValue.Matches(e)) return PolicyState.Enabled;
                }
                else if (new PolValue { Dec = 1 }.Matches(e)) return PolicyState.Enabled;
            }
            if (ListMatches(l, p.DisabledList)) return PolicyState.Disabled;
            if (ListMatches(l, p.EnabledList)) return PolicyState.Enabled;
            if (p.Elements.Count > 0)
            {
                int present = 0, deleted = 0;
                foreach (AdmxElement el in p.Elements)
                {
                    if (el.Kind == "list")
                    {
                        foreach (PolEntry e in l)
                            if (string.Equals(e.Key, el.Key, StringComparison.OrdinalIgnoreCase))
                            { if (e.Value.StartsWith("**delvals")) deleted++; else if (!e.Value.StartsWith("**")) present++; }
                        continue;
                    }
                    if (el.ValueName == null) continue;
                    if (Find(l, el.Key, el.ValueName) != null) present++;
                    else if (Deleted(l, el.Key, el.ValueName)) deleted++;
                }
                if (present > 0) return PolicyState.Enabled;
                if (deleted > 0) return PolicyState.Disabled;
            }
            return PolicyState.NotConfigured;
        }

        // The element values currently stored, for the policy's dialog (null where nothing is stored).
        // bool / uint / ulong / string / string[] (multiText) / int (enum index) / List<string[]> (list: name, value).
        public Dictionary<string, object> Current(AdmxPolicy p, bool user)
        {
            List<PolEntry> l = user ? User : Machine;
            Dictionary<string, object> d = new Dictionary<string, object>();
            foreach (AdmxElement el in p.Elements)
            {
                if (el.Kind == "list")
                {
                    List<string[]> rows = new List<string[]>();
                    foreach (PolEntry e in l)
                        if (string.Equals(e.Key, el.Key, StringComparison.OrdinalIgnoreCase) && !e.Value.StartsWith("**"))
                            rows.Add(new[] { e.Value, e.AsRegVal(null).AsString() ?? "" });
                    if (rows.Count > 0) d[el.Id] = rows;
                    continue;
                }
                if (el.Kind == "boolean")
                {
                    if (el.ValueName != null)
                    {
                        PolEntry e = Find(l, el.Key, el.ValueName);
                        if (el.TrueValue != null ? el.TrueValue.Matches(e) : new PolValue { Dec = 1 }.Matches(e)) d[el.Id] = true;
                        else if (e != null || Deleted(l, el.Key, el.ValueName)) d[el.Id] = false;
                    }
                    else if (ListMatches(l, el.TrueList)) d[el.Id] = true;
                    else if (ListMatches(l, el.FalseList)) d[el.Id] = false;
                    continue;
                }
                PolEntry pe = el.ValueName == null ? null : Find(l, el.Key, el.ValueName);
                if (pe == null) continue;
                RegVal v = pe.AsRegVal(null);
                switch (el.Kind)
                {
                    case "decimal":
                        { uint? x = v.AsDword(); uint t; if (x == null && v.IsText && uint.TryParse(v.AsString(), out t)) x = t; if (x != null) d[el.Id] = x.Value; break; }
                    case "longDecimal":
                        { ulong? x = v.AsQword(); ulong t; if (x == null && v.IsText && ulong.TryParse(v.AsString(), out t)) x = t; if (x != null) d[el.Id] = x.Value; break; }
                    case "text": d[el.Id] = v.AsString() ?? ""; break;
                    case "multiText": d[el.Id] = v.AsMulti() ?? new string[0]; break;
                    case "enum":
                        for (int i = 0; i < el.Items.Count; i++)
                            if (el.Items[i].Value != null && el.Items[i].Value.Matches(pe)) { d[el.Id] = i; break; }
                        break;
                }
            }
            return d;
        }

        // Every (key, value) the policy can write, so "Not configured" and a re-apply clear what was there.
        private static void Touched(AdmxPolicy p, List<string[]> vals, List<string> listKeys)
        {
            Action<string, string> add = delegate(string k, string v) { if (v != null) vals.Add(new[] { k, v }); };
            add(p.Key, p.ValueName);
            foreach (List<PolListItem> l in new[] { p.EnabledList, p.DisabledList })
                if (l != null) foreach (PolListItem i in l) add(i.Key, i.ValueName);
            foreach (AdmxElement el in p.Elements)
            {
                if (el.Kind == "list") { listKeys.Add(el.Key); continue; }
                add(el.Key, el.ValueName);
                foreach (List<PolListItem> l in new[] { el.TrueList, el.FalseList })
                    if (l != null) foreach (PolListItem i in l) add(i.Key, i.ValueName);
                foreach (AdmxEnumItem it in el.Items)
                    if (it.ValueList != null) foreach (PolListItem i in it.ValueList) add(i.Key, i.ValueName);
            }
        }

        // Sets a policy the way gpedit would. values: as from Current() (missing ones take the element's default).
        public void Apply(AdmxPolicy p, bool user, PolicyState state, Dictionary<string, object> values)
        {
            List<PolEntry> l = new List<PolEntry>(user ? User : Machine);
            List<string[]> vals = new List<string[]>();
            List<string> listKeys = new List<string>();
            Touched(p, vals, listKeys);
            l.RemoveAll(delegate(PolEntry e)
            {
                foreach (string[] kv in vals)
                    if (string.Equals(e.Key, kv[0], StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(e.Value, kv[1], StringComparison.OrdinalIgnoreCase) || string.Equals(e.Value, "**del." + kv[1], StringComparison.OrdinalIgnoreCase)))
                        return true;
                foreach (string k in listKeys) if (string.Equals(e.Key, k, StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            });

            List<PolEntry> add = new List<PolEntry>();
            if (state == PolicyState.Enabled) Enabled(p, values ?? new Dictionary<string, object>(), add);
            else if (state == PolicyState.Disabled) Disabled(p, add);
            l.AddRange(add);

            string label = p.Display + ": " + (state == PolicyState.NotConfigured ? "Not configured" : state.ToString());
            w.Batch(label, (user ? "User" : "Computer") + " policy", delegate
            {
                if (!(w.Store is MemStore))
                {
                    w.WriteFile(PolPath(user), PolFile.Write(l), "Registry.pol");
                    BumpGptIni(user);
                }
                if (!user) ToRegistry(vals, listKeys, add);
            });
            if (user) User = l; else Machine = l;
        }

        private static void Write(List<PolEntry> add, string key, string name, PolValue v, bool expandable)
        {
            if (v == null) return;
            if (v.Delete) add.Add(new PolEntry { Key = key, Value = "**del." + name, Type = RegVal.SZ, Data = Encoding.Unicode.GetBytes(" \0") });
            else add.Add(PolEntry.From(key, v.ToRegVal(name, expandable)));
        }

        private static void WriteList(List<PolEntry> add, List<PolListItem> items)
        {
            if (items != null) foreach (PolListItem i in items) Write(add, i.Key, i.ValueName, i.Value, false);
        }

        private static void Enabled(AdmxPolicy p, Dictionary<string, object> values, List<PolEntry> add)
        {
            if (p.ValueName != null) Write(add, p.Key, p.ValueName, p.EnabledValue ?? new PolValue { Dec = 1 }, false);
            WriteList(add, p.EnabledList);
            foreach (AdmxElement el in p.Elements)
            {
                object v;
                values.TryGetValue(el.Id, out v);
                switch (el.Kind)
                {
                    case "boolean":
                    {
                        bool on = v is bool ? (bool)v : el.DefaultChecked;
                        if (el.ValueName != null) Write(add, el.Key, el.ValueName, on ? el.TrueValue ?? new PolValue { Dec = 1 } : el.FalseValue ?? new PolValue { Dec = 0 }, false);
                        WriteList(add, on ? el.TrueList : el.FalseList);
                        break;
                    }
                    case "decimal":
                    {
                        uint n = v is uint ? (uint)v : ParseU(el.Default, (uint)el.Min);
                        Write(add, el.Key, el.ValueName, el.StoreAsText ? new PolValue { Str = n.ToString(CultureInfo.InvariantCulture) } : new PolValue { Dec = n }, false);
                        break;
                    }
                    case "longDecimal":
                    {
                        ulong n = v is ulong ? (ulong)v : (ulong)ParseU(el.Default, (uint)el.Min);
                        Write(add, el.Key, el.ValueName, el.StoreAsText ? new PolValue { Str = n.ToString(CultureInfo.InvariantCulture) } : new PolValue { LongDec = n }, false);
                        break;
                    }
                    case "text":
                    {
                        string s = v as string ?? el.Default ?? "";
                        if (s.Length == 0 && !el.Required) break;
                        Write(add, el.Key, el.ValueName, new PolValue { Str = s }, el.Expandable);
                        break;
                    }
                    case "multiText":
                    {
                        string[] lines = v as string[] ?? new string[0];
                        add.Add(PolEntry.From(el.Key, RegVal.Multi(el.ValueName, lines)));
                        break;
                    }
                    case "enum":
                    {
                        int i = v is int ? (int)v : el.DefaultItem;
                        if (i < 0 || i >= el.Items.Count) break;
                        if (el.ValueName != null) Write(add, el.Key, el.ValueName, el.Items[i].Value, false);
                        WriteList(add, el.Items[i].ValueList);
                        break;
                    }
                    case "list":
                    {
                        List<string[]> rows = v as List<string[]> ?? new List<string[]>();
                        if (!el.Additive) add.Add(new PolEntry { Key = el.Key, Value = "**delvals.", Type = RegVal.SZ, Data = Encoding.Unicode.GetBytes(" \0") });
                        int n = 0;
                        foreach (string[] r in rows)
                        {
                            if (string.IsNullOrEmpty(r[1]) && string.IsNullOrEmpty(r[0])) continue;
                            n++;
                            string name = el.ExplicitValue ? r[0] : el.ValuePrefix != null ? el.ValuePrefix + n.ToString(CultureInfo.InvariantCulture) : r[1];
                            add.Add(PolEntry.From(el.Key, el.Expandable ? RegVal.Expand(name, r[1]) : RegVal.Str(name, r[1])));
                        }
                        break;
                    }
                }
            }
        }

        private static uint ParseU(string s, uint def) { uint n; return uint.TryParse(s, out n) ? n : def; }

        private static void Disabled(AdmxPolicy p, List<PolEntry> add)
        {
            if (p.ValueName != null) Write(add, p.Key, p.ValueName, p.DisabledValue ?? new PolValue { Delete = true }, false);
            WriteList(add, p.DisabledList);
            if (p.DisabledValue == null && p.DisabledList == null)
                foreach (AdmxElement el in p.Elements)
                {
                    if (el.Kind == "list") add.Add(new PolEntry { Key = el.Key, Value = "**delvals.", Type = RegVal.SZ, Data = Encoding.Unicode.GetBytes(" \0") });
                    else if (el.ValueName != null) Write(add, el.Key, el.ValueName, new PolValue { Delete = true }, false);
                }
        }

        // Computer policies straight into the offline registry (HKLM\SOFTWARE and HKLM\SYSTEM\CurrentControlSet).
        private void ToRegistry(List<string[]> vals, List<string> listKeys, List<PolEntry> add)
        {
            foreach (string[] kv in vals)
            {
                HiveInfo h; string path;
                if (MachineKey(kv[0], out h, out path)) w.DeleteValue(h, path, kv[1]);
            }
            foreach (string k in listKeys)
            {
                HiveInfo h; string path;
                if (MachineKey(k, out h, out path) && w.KeyExists(h, path))
                    foreach (RegVal v in w.Values(h, path)) w.DeleteValue(h, path, v.Name);
            }
            foreach (PolEntry e in add)
            {
                HiveInfo h; string path;
                if (!MachineKey(e.Key, out h, out path) || e.Value.StartsWith("**")) continue;
                w.Set(h, path, e.AsRegVal(null));
            }
        }

        private bool MachineKey(string key, out HiveInfo h, out string path)
        {
            return w.Resolve("HKLM\\" + key, null, out h, out path);
        }

        // gpt.ini: version up (machine = low 16 bits, user = high 16 bits) and the registry extension listed.
        private void BumpGptIni(bool user)
        {
            string ini = Path.Combine(Folder, "gpt.ini");
            List<string> lines = File.Exists(ini) ? new List<string>(File.ReadAllLines(ini)) : new List<string>();
            if (lines.Count == 0) lines.Add("[General]");
            int general = lines.FindIndex(delegate(string s) { return s.Trim().Equals("[General]", StringComparison.OrdinalIgnoreCase); });
            if (general < 0) { lines.Insert(0, "[General]"); general = 0; }
            uint version = 0;
            string extKey = user ? "gPCUserExtensionNames" : "gPCMachineExtensionNames";
            string tool = user ? UserTool : MachineTool;
            bool haveVer = false, haveExt = false, haveFunc = false;
            for (int i = general + 1; i < lines.Count && !lines[i].TrimStart().StartsWith("["); i++)
            {
                int eq = lines[i].IndexOf('=');
                if (eq < 0) continue;
                string k = lines[i].Substring(0, eq).Trim(), v = lines[i].Substring(eq + 1).Trim();
                if (k.Equals("Version", StringComparison.OrdinalIgnoreCase))
                {
                    uint.TryParse(v, out version);
                    uint mach = version & 0xFFFF, usr = version >> 16;
                    if (user) usr = (usr + 1) & 0xFFFF; else mach = (mach + 1) & 0xFFFF;
                    if (mach == 0 && !user) mach = 1;
                    lines[i] = "Version=" + ((usr << 16) | mach).ToString(CultureInfo.InvariantCulture);
                    haveVer = true;
                }
                else if (k.Equals(extKey, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = extKey + "=" + AddExtension(v, RegistryCse, tool);
                    haveExt = true;
                }
                else if (k.Equals("gPCFunctionalityVersion", StringComparison.OrdinalIgnoreCase)) haveFunc = true;
            }
            int at = general + 1;
            if (!haveFunc) lines.Insert(at++, "gPCFunctionalityVersion=2");
            if (!haveExt) lines.Insert(at++, extKey + "=[" + RegistryCse + tool + "]");
            if (!haveVer) lines.Insert(at, "Version=" + (user ? 65536u : 1u).ToString(CultureInfo.InvariantCulture));
            w.WriteFile(ini, Encoding.ASCII.GetBytes(string.Join("\r\n", lines.ToArray()) + "\r\n"), "gpt.ini");
        }

        // "[{cse}{tool}][{cse2}{tool2}]": adds ours if missing, keeps the groups sorted by GUID as Windows does.
        public static string AddExtension(string names, string cse, string tool)
        {
            List<string> groups = new List<string>();
            foreach (string g in (names ?? "").Split(new[] { '[', ']' }, StringSplitOptions.RemoveEmptyEntries)) if (g.Trim().Length > 0) groups.Add(g.Trim());
            int idx = groups.FindIndex(delegate(string g) { return g.StartsWith(cse, StringComparison.OrdinalIgnoreCase); });
            if (idx < 0) groups.Add(cse + tool);
            else if (groups[idx].IndexOf(tool, StringComparison.OrdinalIgnoreCase) < 0) groups[idx] = groups[idx] + tool;
            groups.Sort(StringComparer.OrdinalIgnoreCase);
            StringBuilder sb = new StringBuilder();
            foreach (string g in groups) sb.Append('[').Append(g).Append(']');
            return sb.ToString();
        }
    }
}
