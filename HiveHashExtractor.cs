// HiveHashExtractor - extract local NT password hashes by parsing the SAM and SYSTEM registry
// hive FILES directly (regf/hbin cells), with no RegLoadKey. This bypasses the registry API's
// problems for offline auditing: no elevation needed, dirty hives load fine, and the ACLs on the
// LSA boot-key keys (JD/Skew1/GBG/Data, readable only by SYSTEM via the API) don't apply to raw reads.
//
// For local password-strength auditing on systems you administer. Output is pwdump format.
// Written for C# 5 / .NET Framework 4.x.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DriveCloner
{
    // A local account as seen in an offline SAM.
    internal sealed class SamAccount
    {
        public string Name;
        public uint Rid;
        public bool Disabled;
        public bool BuiltinAdmin;
        public override string ToString()
        {
            return Name + "   (RID " + Rid + ")" + (BuiltinAdmin ? "  [built-in admin]" : "") + (Disabled ? "  [DISABLED]" : "  [enabled]");
        }
    }

    internal static class HiveHashExtractor
    {
        public static List<string> Extract(string samPath, string systemPath)
        {
            Hive system = new Hive(File.ReadAllBytes(systemPath));
            byte[] bootKey = GetBootKey(system);

            Hive sam = new Hive(File.ReadAllBytes(samPath));
            long account = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account" });
            if (account < 0) throw new IOException("SAM\\Domains\\Account not found in the SAM hive.");
            byte[] f = sam.GetValue(account, "F");
            if (f == null) throw new IOException("Missing 'F' value in SAM\\Domains\\Account.");
            byte[] hashedBootKey = GetHashedBootKey(f, bootKey);

            long users = sam.FindSubkey(account, "Users");
            List<string> results = new List<string>();
            if (users < 0) return results;

            foreach (long child in sam.EnumChildren(users))
            {
                string rn = sam.NodeName(child);
                uint rid;
                if (!uint.TryParse(rn, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rid)) continue; // skips "Names"
                try
                {
                    byte[] v = sam.GetValue(child, "V");
                    if (v == null || v.Length < 0xCC) continue;
                    string username = ExtractUsername(v);
                    string ntHash = ExtractNtHash(v, rid, hashedBootKey);
                    results.Add(username + ":" + rid.ToString(CultureInfo.InvariantCulture) +
                                ":aad3b435b51404eeaad3b435b51404ee:" + ntHash + ":::");
                }
                catch (Exception ex)
                {
                    results.Add("# RID " + rn + " skipped: " + ex.Message.Split('\r', '\n')[0]);
                }
            }
            return results;
        }

        // Lists local accounts (username, RID) in a SAM hive - for choosing a reset target.
        public static List<SamAccount> ListUsers(string samPath)
        {
            Hive sam = new Hive(File.ReadAllBytes(samPath));
            List<SamAccount> list = new List<SamAccount>();
            long account = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account" });
            if (account < 0) return list;
            long users = sam.FindSubkey(account, "Users");
            if (users < 0) return list;
            foreach (long child in sam.EnumChildren(users))
            {
                uint rid;
                if (!uint.TryParse(sam.NodeName(child), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rid)) continue;
                SamAccount acc = new SamAccount();
                acc.Rid = rid;
                acc.BuiltinAdmin = (rid == 500);
                byte[] v = sam.GetValue(child, "V");
                acc.Name = (v != null && v.Length >= 0xCC) ? ExtractUsername(v) : ("RID " + rid);
                byte[] f = sam.GetValue(child, "F");
                if (f != null && f.Length >= 0x3A)
                {
                    int acb = f[0x38] | (f[0x39] << 8);   // account-control flags; bit 0 = disabled
                    acc.Disabled = (acb & 0x0001) != 0;
                }
                list.Add(acc);
            }
            return list;
        }

        // Offline password reset. newPassword null/empty = BLANK the password (always works); otherwise SET it
        // (needs an existing AES password slot to overwrite). The SAM is copied to SAM.<stamp>.bak first, then
        // written in place, and its .LOG files are moved aside so hive recovery can't revert the change.
        public static void SetPassword(string samPath, string systemPath, uint rid, string newPassword)
        {
            byte[] samBytes = File.ReadAllBytes(samPath);
            Hive sam = new Hive(samBytes);
            long account = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account" });
            if (account < 0) throw new IOException("SAM\\Domains\\Account not found.");
            long users = sam.FindSubkey(account, "Users");
            if (users < 0) throw new IOException("Users key not found in SAM.");
            long userKey = sam.FindSubkey(users, rid.ToString("X8", CultureInfo.InvariantCulture));
            if (userKey < 0) throw new IOException("Account RID " + rid + " not found in the SAM.");

            int vOff, vLen;
            if (!sam.ValueOffsetLen(userKey, "V", out vOff, out vLen) || vLen < 0xCC)
                throw new IOException("Could not locate the account's V record.");
            byte[] v = new byte[vLen];
            Array.Copy(samBytes, vOff, v, 0, vLen);

            if (string.IsNullOrEmpty(newPassword))
            {
                PutI32(v, 0xA0, 0);   // LM hash length -> 0
                PutI32(v, 0xAC, 0);   // NT hash length -> 0  (account now has a blank password)
            }
            else
            {
                byte[] bootKey = GetBootKey(new Hive(File.ReadAllBytes(systemPath)));
                byte[] fval = sam.GetValue(account, "F");
                if (fval == null) throw new IOException("Missing 'F' value in SAM\\Domains\\Account.");
                byte[] hbk = GetHashedBootKey(fval, bootKey);

                int ntOffset = BitConverter.ToInt32(v, 0xA8) + 0xCC;
                int ntLength = BitConverter.ToInt32(v, 0xAC);
                byte rev = ntLength >= 0x28 ? v[ntOffset + 0x02] : (byte)0;
                if (ntLength < 0x28 || !(rev == 0x02 || rev == 0x03))
                    throw new IOException("This account has no AES password slot to overwrite in place. Blank it instead, then set a new password after signing in.");

                byte[] nt = PasswordCracker.NtHashBytes(newPassword);
                byte[] obf = RidDesEncrypt(nt, rid);
                byte[] iv = new byte[16];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(iv);
                byte[] aesKey = new byte[16];
                Buffer.BlockCopy(hbk, 0, aesKey, 0, 16);
                byte[] cipher = AesEncrypt(obf, aesKey, iv);
                Array.Copy(iv, 0, v, ntOffset + 0x08, 16);
                Array.Copy(cipher, 0, v, ntOffset + 0x18, 16);
            }

            Array.Copy(v, 0, samBytes, vOff, vLen);

            // Also clear the "account disabled" bit in the RID's F value, so resetting a disabled account
            // (e.g. the built-in Administrator) actually lets you sign in. ACB flags are a 16-bit field at
            // offset 0x38 of F; bit 0 (0x0001) = disabled.
            int fOff, fLen;
            if (sam.ValueOffsetLen(userKey, "F", out fOff, out fLen) && fLen >= 0x3A)
            {
                int acb = samBytes[fOff + 0x38] | (samBytes[fOff + 0x39] << 8);
                acb &= ~0x0001;
                samBytes[fOff + 0x38] = (byte)acb;
                samBytes[fOff + 0x39] = (byte)(acb >> 8);
            }

            SaveSam(samPath, samBytes);
        }

        // Enables (enabled=true) or disables an account by toggling bit 0 of the F ACB flags. Same-length edit.
        public static void SetEnabled(string samPath, uint rid, bool enabled)
        {
            byte[] samBytes = File.ReadAllBytes(samPath);
            Hive sam = new Hive(samBytes);
            long account = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account" });
            if (account < 0) throw new IOException("SAM\\Domains\\Account not found.");
            long users = sam.FindSubkey(account, "Users");
            if (users < 0) throw new IOException("Users key not found in SAM.");
            long userKey = sam.FindSubkey(users, rid.ToString("X8", CultureInfo.InvariantCulture));
            if (userKey < 0) throw new IOException("Account RID " + rid + " not found in the SAM.");
            int fOff, fLen;
            if (!sam.ValueOffsetLen(userKey, "F", out fOff, out fLen) || fLen < 0x3A)
                throw new IOException("Could not locate the account's F record.");
            int acb = samBytes[fOff + 0x38] | (samBytes[fOff + 0x39] << 8);
            if (enabled) acb &= ~0x0001; else acb |= 0x0001;
            samBytes[fOff + 0x38] = (byte)acb;
            samBytes[fOff + 0x39] = (byte)(acb >> 8);
            SaveSam(samPath, samBytes);
        }

        // Remove the local account with RID 'targetRid' from a Builtin alias (Administrators = 0x220) in an
        // OFFLINE SAM. The alias 'C' value's member-SID section is the last section; we delete that SID's bytes,
        // decrement the member count (C+0x30) and shrink the member-section length (C+0x2C), write the shorter
        // blob back into the same data cell (slack zeroed), and patch the vk DataLength. The SAM is backed up by
        // SaveSam; afterwards we re-read and verify the member is gone, restoring the original on any failure.
        public static void RemoveAliasMember(string samPath, uint aliasRid, uint targetRid)
        {
            string aliasHex = aliasRid.ToString("X8", CultureInfo.InvariantCulture);
            byte[] original = File.ReadAllBytes(samPath);
            byte[] samBytes = (byte[])original.Clone();
            Hive sam = new Hive(samBytes);

            long alias = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Builtin", "Aliases", aliasHex });
            if (alias < 0) throw new IOException("Alias " + aliasHex + " was not found in the SAM.");
            int vkOff, dataOff, dataLen;
            if (!sam.ValueCells(alias, "C", out vkOff, out dataOff, out dataLen) || dataLen < 0x38)
                throw new IOException("Could not locate the alias membership ('C') record.");

            byte[] c = new byte[dataLen];
            Array.Copy(samBytes, dataOff, c, 0, dataLen);

            bool found;
            byte[] nc = RemoveMemberFromC(c, targetRid, out found);
            if (!found) throw new IOException("RID " + targetRid + " is not a member of alias " + aliasHex + " - nothing to remove.");

            Array.Copy(nc, 0, samBytes, dataOff, nc.Length);
            for (int i = dataOff + nc.Length; i < dataOff + dataLen; i++) samBytes[i] = 0;   // zero the freed slack
            PutI32(samBytes, vkOff + 0x04, nc.Length);                                       // vk DataLength

            SaveSam(samPath, samBytes);

            // Fail-safe: re-read and confirm the member is gone; if the parse/edit was wrong, roll back.
            if (AliasHasMember(File.ReadAllBytes(samPath), aliasHex, targetRid))
            {
                File.WriteAllBytes(samPath, original);
                throw new IOException("Post-write verification failed - the SAM was restored unchanged. No modification was made.");
            }
        }

        // Enumerate member SIDs in an alias 'C' blob. Each result: {start, len, isLocalAccountSid(0/1), rid}.
        private static List<int[]> MembersOfC(byte[] c)
        {
            List<int[]> list = new List<int[]>();
            if (c.Length < 0x34) return list;
            int memOff = 0x34 + (int)(uint)U32le(c, 0x28);
            int memLen = (int)(uint)U32le(c, 0x2C);
            int p = memOff, end = memOff + memLen;
            if (end > c.Length) end = c.Length;
            while (p + 8 <= end)
            {
                int sub = c[p + 1];
                int sidLen = 8 + sub * 4;
                if (sidLen <= 0 || p + sidLen > end) break;
                bool local = c[p] == 1 && c[p + 7] == 5 && sub == 5 && (uint)U32le(c, p + 8) == 0x15;
                int rid = (int)(uint)U32le(c, p + 8 + (sub - 1) * 4);
                list.Add(new int[] { p, sidLen, local ? 1 : 0, rid });
                p += sidLen;
            }
            return list;
        }

        private static byte[] RemoveMemberFromC(byte[] c, uint targetRid, out bool found)
        {
            found = false;
            int count = (int)(uint)U32le(c, 0x30);
            int memLen = (int)(uint)U32le(c, 0x2C);
            int tStart = -1, tLen = 0;
            foreach (int[] m in MembersOfC(c))
                if (m[2] == 1 && (uint)m[3] == targetRid) { tStart = m[0]; tLen = m[1]; }
            if (tStart < 0) return c;
            found = true;
            byte[] nc = new byte[c.Length - tLen];
            Array.Copy(c, 0, nc, 0, tStart);
            Array.Copy(c, tStart + tLen, nc, tStart, c.Length - (tStart + tLen));
            PutI32(nc, 0x30, count - 1);
            PutI32(nc, 0x2C, memLen - tLen);
            return nc;
        }

        private static bool AliasHasMember(byte[] samBytes, string aliasHex, uint targetRid)
        {
            Hive sam = new Hive(samBytes);
            long alias = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Builtin", "Aliases", aliasHex });
            if (alias < 0) return false;
            byte[] c = sam.GetValue(alias, "C");
            if (c == null) return false;
            foreach (int[] m in MembersOfC(c))
                if (m[2] == 1 && (uint)m[3] == targetRid) return true;
            return false;
        }

        // Rebuild a SAM V record with the username changed to 'newName'. The V header is 0xCC bytes of
        // 17 twelve-byte descriptors {offset(rel 0xCC), length, flags}; the username is descriptor #1.
        // The name bytes are replaced and every later descriptor's data is shifted by the length delta,
        // with those descriptors' offsets fixed up. All other fields (SID, hashes, ...) are preserved exactly.
        public static byte[] RenameInV(byte[] v, string newName)
        {
            if (v == null || v.Length < 0xCC) throw new IOException("V record is too small to rename.");
            int nameOff = BitConverter.ToInt32(v, 0x0C);
            int nameLen = BitConverter.ToInt32(v, 0x10);
            int absStart = 0xCC + nameOff;
            int afterOld = absStart + nameLen;
            if (nameOff < 0 || nameLen < 0 || absStart < 0xCC || afterOld > v.Length)
                throw new IOException("V record username field is out of range.");
            byte[] nb = Encoding.Unicode.GetBytes(newName);
            int delta = nb.Length - nameLen;
            byte[] nv = new byte[v.Length + delta];
            Array.Copy(v, 0, nv, 0, absStart);                                       // header + data before the name
            Array.Copy(nb, 0, nv, absStart, nb.Length);                              // the new name
            Array.Copy(v, afterOld, nv, absStart + nb.Length, v.Length - afterOld);  // data after the name
            PutI32(nv, 0x10, nb.Length);                                             // username length
            for (int e = 0; e < 17; e++)
            {
                if (e == 1) continue;                                                // the username descriptor: offset unchanged
                int off = BitConverter.ToInt32(nv, e * 12);
                int len = BitConverter.ToInt32(nv, e * 12 + 4);
                if (len > 0 && off > nameOff) PutI32(nv, e * 12, off + delta);        // this field's data moved
            }
            return nv;
        }

        // Read the username stored in a RID's V record of an offline SAM (for verification). null if not found.
        public static string GetUserName(string samPath, uint rid)
        {
            Hive sam = new Hive(File.ReadAllBytes(samPath));
            long users = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account", "Users" });
            if (users < 0) return null;
            long uk = sam.FindSubkey(users, rid.ToString("X8", CultureInfo.InvariantCulture));
            if (uk < 0) return null;
            byte[] v = sam.GetValue(uk, "V");
            if (v == null || v.Length < 0xCC) return null;
            return ExtractUsername(v);
        }

        // Does Account\Users\Names contain a subkey of this name? (for verification)
        public static bool NamesHasUser(string samPath, string name)
        {
            Hive sam = new Hive(File.ReadAllBytes(samPath));
            long names = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account", "Users", "Names" });
            if (names < 0) return false;
            foreach (long ch in sam.EnumChildren(names))
                if (string.Equals(sam.NodeName(ch), name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // ---- Offline account CREATION helpers --------------------------------------------------------------
        // These build the binary records for a brand-new local account from an existing one as a template, so the
        // on-disk formats (F, V, member SID) always match this machine's SAM exactly. The structural work (creating
        // the Users\<RID> and Names\<name> keys, growing the alias 'C') is done by the kernel via reg-load in the
        // caller, so hive integrity is guaranteed; only the byte CONTENT is built here. A content mistake can leave
        // a non-working account, never an unbootable hive.
        public sealed class NewUserRecords
        {
            public uint Rid;
            public byte[] F;            // the new RID's F record (enabled, normal account)
            public byte[] V;            // the new RID's V record (username set; password slot, if any, from the template)
            public byte[] MemberSid;    // 28-byte S-1-5-21-..-RID for alias ('C') membership
            public byte[] AccountF;     // Domains\Account F with the NextRid counter bumped (null if it couldn't be read)
            public bool HasPasswordSlot;// true if the template had an AES hash slot (so SetPassword can set a real password)
        }

        public static NewUserRecords BuildNewUser(string samPath, string newName)
        {
            byte[] samBytes = File.ReadAllBytes(samPath);
            Hive sam = new Hive(samBytes);
            long account = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account" });
            if (account < 0) throw new IOException("SAM\\Domains\\Account not found.");
            long users = sam.FindSubkey(account, "Users");
            if (users < 0) throw new IOException("Users key not found in the SAM.");

            // Pick the template account to clone. The new account inherits the template's whole record shape
            // (logon hours, account-type bits, ...), so the template must be a NORMAL, ENABLED user - cloning a
            // disabled/special account (defaultuser0, WDAGUtilityAccount, the OOBE placeholder) yields an account
            // the login UI will not list. Score: enabled beats disabled, a password slot beats none, then higher RID.
            uint maxRid = 999;
            byte[] tV = null, tF = null; uint tRid = 0; bool tHasSlot = false; int tScore = -1;
            foreach (long ch in sam.EnumChildren(users))
            {
                string nm = sam.NodeName(ch);
                uint rid;
                if (!uint.TryParse(nm, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rid)) continue; // skips "Names"
                if (rid > maxRid) maxRid = rid;
                byte[] v = sam.GetValue(ch, "V");
                byte[] f = sam.GetValue(ch, "F");
                if (v == null || v.Length < 0xCC || f == null || f.Length < 0x3A) continue;
                int ntOff = BitConverter.ToInt32(v, 0xA8) + 0xCC;
                int ntLen = BitConverter.ToInt32(v, 0xAC);
                bool aes = ntLen >= 0x28 && ntOff + 3 < v.Length && (v[ntOff + 2] == 0x02 || v[ntOff + 2] == 0x03);
                bool enabled = (f[0x38] & 0x01) == 0;
                bool hasLogonHours = BitConverter.ToInt32(v, 11 * 12 + 4) > 0;   // descriptor 11 = LogonHours: present on a complete interactive user
                int score = (hasLogonHours ? 4 : 0) + (enabled ? 2 : 0) + (aes ? 1 : 0);
                if (score > tScore || (score == tScore && rid > tRid))
                { tV = v; tF = f; tRid = rid; tHasSlot = aes; tScore = score; }
            }
            if (tV == null) throw new IOException("The SAM has no existing user account to use as a creation template.");
            bool hasSlot = tHasSlot;

            byte[] acctF = sam.GetValue(account, "F");
            uint nextRid = (acctF != null && acctF.Length >= 0x44) ? (uint)U32le(acctF, 0x40) : 0;
            uint newRid = Math.Max(nextRid, maxRid + 1);
            if (newRid < 1000) newRid = 1000;

            byte[] nf = (byte[])tF.Clone();
            PutU32(nf, 0x30, newRid);                               // RID field in F
            int acb = nf[0x38] | (nf[0x39] << 8);
            acb &= ~0x0001;                                         // not disabled
            acb |= 0x0010;                                          // normal account
            nf[0x38] = (byte)acb; nf[0x39] = (byte)(acb >> 8);

            byte[] sid = BuildLocalMemberSid(sam, newRid);          // machine SID + newRid (28 bytes)

            byte[] nv = RenameInV(tV, newName);                     // username set; everything else inherited from the template
            // The V record embeds the account's OWN SID (machine SID + RID). RenameInV only changed the name, so the
            // embedded SID still ends in the TEMPLATE's RID - and Windows will not enumerate an account whose SID
            // disagrees with its RID (it never appears on the login screen). Replace that SID's RID with the new one.
            byte[] oldSid = (byte[])sid.Clone();
            PutU32(oldSid, oldSid.Length - 4, tRid);
            nv = ReplaceAll(nv, oldSid, sid);
            // Drop the inherited full name (descriptor 2) and comment (descriptor 3) so the login tile shows the new
            // username, not the template's. Setting the descriptor length to 0 is enough; the orphaned bytes are
            // simply no longer referenced (Windows reads these fields only through their descriptors).
            if (nv.Length >= 0xCC) { PutI32(nv, 2 * 12 + 4, 0); PutI32(nv, 3 * 12 + 4, 0); }

            byte[] naf = null;
            if (acctF != null && acctF.Length >= 0x44) { naf = (byte[])acctF.Clone(); PutU32(naf, 0x40, newRid + 1); }

            NewUserRecords r = new NewUserRecords();
            r.Rid = newRid; r.F = nf; r.V = nv; r.MemberSid = sid; r.AccountF = naf; r.HasPasswordSlot = hasSlot;
            return r;
        }

        // Replace every (non-overlapping) occurrence of 'find' with 'repl' (same length) in a copy of 'data'.
        private static byte[] ReplaceAll(byte[] data, byte[] find, byte[] repl)
        {
            if (find == null || find.Length == 0 || find.Length != repl.Length) return data;
            byte[] outb = (byte[])data.Clone();
            for (int i = 0; i + find.Length <= outb.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < find.Length; j++) if (outb[i + j] != find[j]) { match = false; break; }
                if (match) { Array.Copy(repl, 0, outb, i, repl.Length); i += find.Length - 1; }
            }
            return outb;
        }

        // An existing local member's SID (S-1-5-21-<machine>-<rid>) with the RID swapped to newRid - this is exactly
        // the SID the kernel expects in an alias 'C' for a local account, with no need to parse the domain SID by hand.
        private static byte[] BuildLocalMemberSid(Hive sam, uint newRid)
        {
            long adm = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Builtin", "Aliases", "00000220" });
            byte[] c = adm >= 0 ? sam.GetValue(adm, "C") : null;
            if (c != null)
                foreach (int[] m in MembersOfC(c))
                    if (m[2] == 1)
                    {
                        byte[] sid = new byte[m[1]];
                        Array.Copy(c, m[0], sid, 0, m[1]);
                        PutU32(sid, m[1] - 4, newRid);
                        return sid;
                    }
            throw new IOException("Could not derive the machine SID (the Administrators alias has no local member).");
        }

        // Append a member SID to an alias 'C' blob (grows it). Used to add a new account to Users/Administrators.
        public static byte[] AddMemberToC(byte[] c, byte[] sid)
        {
            if (c == null || c.Length < 0x38) throw new IOException("Alias 'C' record is too small.");
            const int memBase = 0x34;
            int memOff = memBase + (int)(uint)U32le(c, 0x28);
            int memLen = (int)(uint)U32le(c, 0x2C);
            int count = (int)(uint)U32le(c, 0x30);
            int insertAt = memOff + memLen;
            if (insertAt > c.Length) insertAt = c.Length;
            byte[] nc = new byte[c.Length + sid.Length];
            Array.Copy(c, 0, nc, 0, insertAt);
            Array.Copy(sid, 0, nc, insertAt, sid.Length);
            Array.Copy(c, insertAt, nc, insertAt + sid.Length, c.Length - insertAt);
            PutI32(nc, 0x2C, memLen + sid.Length);
            PutI32(nc, 0x30, count + 1);
            // Any section that physically followed the members must have its offset shifted (members are normally last).
            foreach (int oOff in new int[] { 0x10, 0x18, 0x20 })
            {
                int so = (int)(uint)U32le(c, oOff);
                if (memBase + so >= insertAt) PutI32(nc, oOff, so + sid.Length);
            }
            return nc;
        }

        public static bool CHasMember(byte[] c, uint rid)
        {
            if (c == null) return false;
            foreach (int[] m in MembersOfC(c)) if (m[2] == 1 && (uint)m[3] == rid) return true;
            return false;
        }

        // Is RID a member of the given Builtin alias (0x220 = Administrators, 0x221 = Users) in an offline SAM? For verification.
        public static bool IsAliasMember(string samPath, uint aliasRid, uint rid)
        {
            return AliasHasMember(File.ReadAllBytes(samPath), aliasRid.ToString("X8", CultureInfo.InvariantCulture), rid);
        }

        // The TYPE field of the Users\Names\<name> default value - the SAM stores the account's RID there. For diagnostics.
        public static uint GetNamesRidType(string samPath, string name)
        {
            Hive sam = new Hive(File.ReadAllBytes(samPath));
            long names = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account", "Users", "Names" });
            if (names < 0) return 0xFFFFFFFF;
            long nk = sam.FindSubkey(names, name);
            if (nk < 0) return 0xFFFFFFFE;
            return sam.DefaultValueType(nk);
        }

        // Raw F or V record bytes for a RID (for diagnostics/comparison). null if not found.
        public static byte[] GetUserValue(string samPath, uint rid, string name)
        {
            Hive sam = new Hive(File.ReadAllBytes(samPath));
            long users = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account", "Users" });
            if (users < 0) return null;
            long uk = sam.FindSubkey(users, rid.ToString("X8", CultureInfo.InvariantCulture));
            if (uk < 0) return null;
            return sam.GetValue(uk, name);
        }

        // RID of the account whose V username matches 'name' (case-insensitive), or 0 if none. For offline delete.
        public static uint FindRidByName(string samPath, string name)
        {
            byte[] samBytes = File.ReadAllBytes(samPath);
            Hive sam = new Hive(samBytes);
            long users = sam.FindPath(sam.Root, new string[] { "SAM", "Domains", "Account", "Users" });
            if (users < 0) return 0;
            foreach (long ch in sam.EnumChildren(users))
            {
                string nm = sam.NodeName(ch);
                uint rid;
                if (!uint.TryParse(nm, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rid)) continue;
                byte[] v = sam.GetValue(ch, "V");
                if (v != null && v.Length >= 0xCC && string.Equals(ExtractUsername(v), name, StringComparison.OrdinalIgnoreCase)) return rid;
            }
            return 0;
        }

        // Marks the hive clean, backs up the SAM (SAM.<time>.bak), writes it, and moves its .LOG files aside.
        private static void SaveSam(string samPath, byte[] samBytes)
        {
            MarkHiveClean(samBytes);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string bak = samPath + "." + stamp + ".bak";
            if (File.Exists(bak)) bak = samPath + "." + stamp + "-" + Guid.NewGuid().ToString("N").Substring(0, 4) + ".bak";
            File.Copy(samPath, bak, false);
            File.WriteAllBytes(samPath, samBytes);
            foreach (string ext in new string[] { ".LOG1", ".LOG2", ".LOG" })
            {
                try { if (File.Exists(samPath + ext)) File.Move(samPath + ext, samPath + ext + "." + stamp + ".bak"); }
                catch (Exception) { }
            }
        }

        private static byte[] AesEncrypt(byte[] data, byte[] key, byte[] iv)
        {
            using (Aes aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.None; aes.Key = key; aes.IV = iv;
                using (ICryptoTransform e = aes.CreateEncryptor()) return e.TransformFinalBlock(data, 0, data.Length);
            }
        }

        private static byte[] DesEncrypt(byte[] block8, byte[] key8)
        {
            using (DES des = DES.Create())
            {
                des.Mode = CipherMode.ECB; des.Padding = PaddingMode.None;
                try { des.Key = key8; }
                catch (CryptographicException) { throw new CryptographicException("RID derived a DES weak key (rare); cannot set this account."); }
                using (ICryptoTransform e = des.CreateEncryptor()) return e.TransformFinalBlock(block8, 0, 8);
            }
        }

        private static byte[] RidDesEncrypt(byte[] raw16, uint rid)
        {
            byte[] s = BitConverter.GetBytes(rid);
            byte[] k1 = { s[0], s[1], s[2], s[3], s[0], s[1], s[2] };
            byte[] k2 = { s[3], s[0], s[1], s[2], s[3], s[0], s[1] };
            byte[] p1 = new byte[8]; byte[] p2 = new byte[8];
            Buffer.BlockCopy(raw16, 0, p1, 0, 8);
            Buffer.BlockCopy(raw16, 8, p2, 0, 8);
            return Combine(DesEncrypt(p1, ExpandDesKey(k1)), DesEncrypt(p2, ExpandDesKey(k2)));
        }

        // Make the sequence numbers match (clean) and fix the header checksum after an edit.
        private static void MarkHiveClean(byte[] hive)
        {
            uint seq = (uint)(Math.Max(U32le(hive, 4), U32le(hive, 8)) + 1);
            PutU32(hive, 4, seq);
            PutU32(hive, 8, seq);
            uint cs = 0;
            for (int i = 0; i < 0x1fc; i += 4) cs ^= (uint)U32le(hive, i);
            if (cs == 0) cs = 1; else if (cs == 0xFFFFFFFF) cs = 0xFFFFFFFE;
            PutU32(hive, 0x1fc, cs);
        }

        private static long U32le(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
        private static void PutU32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        private static void PutI32(byte[] b, int o, int v) { PutU32(b, o, (uint)v); }

        private static byte[] GetBootKey(Hive system)
        {
            long select = system.FindSubkey(system.Root, "Select");
            int currentCs = 1;
            if (select >= 0)
            {
                byte[] cur = system.GetValue(select, "Current");
                if (cur != null && cur.Length >= 4) currentCs = BitConverter.ToInt32(cur, 0);
            }
            string csName = "ControlSet" + currentCs.ToString("D3", CultureInfo.InvariantCulture);
            long lsa = system.FindPath(system.Root, new string[] { csName, "Control", "Lsa" });
            if (lsa < 0) throw new IOException("Could not find " + csName + "\\Control\\Lsa in the SYSTEM hive.");

            StringBuilder hex = new StringBuilder(32);
            string[] subs = { "JD", "Skew1", "GBG", "Data" };
            foreach (string s in subs)
            {
                long k = system.FindSubkey(lsa, s);
                if (k < 0) throw new IOException("LSA key " + s + " not found.");
                string cls = system.GetClassName(k);
                if (cls == null) throw new IOException("LSA key " + s + " has no class name.");
                hex.Append(cls);
            }
            byte[] scrambled = HexToBytes(hex.ToString());
            int[] perm = { 8, 5, 4, 2, 11, 9, 13, 3, 0, 6, 1, 12, 14, 10, 15, 7 };
            byte[] bootKey = new byte[16];
            for (int i = 0; i < 16; i++) bootKey[i] = scrambled[perm[i]];
            return bootKey;
        }

        private static byte[] GetHashedBootKey(byte[] f, byte[] bootKey)
        {
            byte revision = f[0x68];
            if (revision == 0x02 || revision == 0x03)   // AES (Windows 10/11)
            {
                byte[] iv = new byte[16];
                byte[] encKey = new byte[16];
                Buffer.BlockCopy(f, 0x78, iv, 0, 16);
                Buffer.BlockCopy(f, 0x88, encKey, 0, 16);
                return AesDecrypt(encKey, bootKey, iv);
            }
            else   // RC4 (legacy)
            {
                byte[] salt = new byte[16];
                byte[] encKey = new byte[16];
                Buffer.BlockCopy(f, 0x70, salt, 0, 16);
                Buffer.BlockCopy(f, 0x80, encKey, 0, 16);
                using (MD5 md5 = MD5.Create())
                {
                    byte[] q1 = Encoding.ASCII.GetBytes("!@#$%^&*()qwertyUIOPAzxcvbnmQQQQQQQQQQQQ)(*@&%\0");
                    byte[] q2 = Encoding.ASCII.GetBytes("0123456789012345678901234567890123456789\0");
                    byte[] rc4Key = md5.ComputeHash(Combine(salt, q1, bootKey, q2));
                    return Rc4(encKey, rc4Key);
                }
            }
        }

        private static string ExtractUsername(byte[] v)
        {
            int nameOffset = BitConverter.ToInt32(v, 0x0C) + 0xCC;
            int nameLength = BitConverter.ToInt32(v, 0x10);
            if (nameLength <= 0 || nameOffset < 0 || nameOffset + nameLength > v.Length) return "Unknown";
            return Encoding.Unicode.GetString(v, nameOffset, nameLength);
        }

        private static string ExtractNtHash(byte[] v, uint rid, byte[] hashedBootKey)
        {
            const string emptyNt = "31d6cfe0d16ae931b73c59d7e0c089c0";
            int ntOffset = BitConverter.ToInt32(v, 0xA8) + 0xCC;
            int ntLength = BitConverter.ToInt32(v, 0xAC);
            if (ntLength <= 4 || ntOffset < 0 || ntOffset + ntLength > v.Length) return emptyNt;

            byte revision = v[ntOffset + 0x02];
            byte[] obf;
            if ((revision == 0x02 || revision == 0x03) && ntLength >= 0x28)   // AES
            {
                byte[] iv = new byte[16];
                byte[] enc = new byte[16];
                Buffer.BlockCopy(v, ntOffset + 0x08, iv, 0, 16);
                Buffer.BlockCopy(v, ntOffset + 0x18, enc, 0, 16);
                byte[] aesKey = new byte[16];
                Buffer.BlockCopy(hashedBootKey, 0, aesKey, 0, 16);
                obf = AesDecrypt(enc, aesKey, iv);
            }
            else if (revision == 0x01 && ntLength >= 0x14)   // RC4
            {
                byte[] enc = new byte[16];
                Buffer.BlockCopy(v, ntOffset + 0x04, enc, 0, 16);
                byte[] keyPart = new byte[16];
                Buffer.BlockCopy(hashedBootKey, 0, keyPart, 0, 16);
                byte[] ntConst = Encoding.ASCII.GetBytes("NTPASSWORD\0");
                using (MD5 md5 = MD5.Create())
                    obf = Rc4(enc, md5.ComputeHash(Combine(keyPart, BitConverter.GetBytes(rid), ntConst)));
            }
            else return emptyNt;

            byte[] raw = RidDes(obf, rid);
            return BitConverter.ToString(raw).Replace("-", "").ToLowerInvariant();
        }

        private static byte[] RidDes(byte[] obf, uint rid)
        {
            byte[] s = BitConverter.GetBytes(rid);
            byte[] k1 = { s[0], s[1], s[2], s[3], s[0], s[1], s[2] };
            byte[] k2 = { s[3], s[0], s[1], s[2], s[3], s[0], s[1] };
            byte[] p1 = new byte[8]; byte[] p2 = new byte[8];
            Buffer.BlockCopy(obf, 0, p1, 0, 8);
            Buffer.BlockCopy(obf, 8, p2, 0, 8);
            return Combine(Des(p1, ExpandDesKey(k1)), Des(p2, ExpandDesKey(k2)));
        }

        private static byte[] ExpandDesKey(byte[] k)
        {
            byte[] o = new byte[8];
            o[0] = (byte)(k[0] >> 1);
            o[1] = (byte)(((k[0] & 0x01) << 6) | (k[1] >> 2));
            o[2] = (byte)(((k[1] & 0x03) << 5) | (k[2] >> 3));
            o[3] = (byte)(((k[2] & 0x07) << 4) | (k[3] >> 4));
            o[4] = (byte)(((k[3] & 0x0F) << 3) | (k[4] >> 5));
            o[5] = (byte)(((k[4] & 0x1F) << 2) | (k[5] >> 6));
            o[6] = (byte)(((k[5] & 0x3F) << 1) | (k[6] >> 7));
            o[7] = (byte)(k[6] & 0x7F);
            for (int i = 0; i < 8; i++) o[i] = (byte)(o[i] << 1);
            return o;
        }

        private static byte[] AesDecrypt(byte[] data, byte[] key, byte[] iv)
        {
            using (Aes aes = Aes.Create())
            {
                aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.None; aes.Key = key; aes.IV = iv;
                using (ICryptoTransform d = aes.CreateDecryptor()) return d.TransformFinalBlock(data, 0, data.Length);
            }
        }

        private static byte[] Des(byte[] block8, byte[] key8)
        {
            using (DES des = DES.Create())
            {
                des.Mode = CipherMode.ECB; des.Padding = PaddingMode.None;
                try { des.Key = key8; }
                catch (CryptographicException) { throw new CryptographicException("RID derived a DES weak key (rare); this account can't be decrypted."); }
                using (ICryptoTransform d = des.CreateDecryptor()) return d.TransformFinalBlock(block8, 0, 8);
            }
        }

        private static byte[] Rc4(byte[] data, byte[] key)
        {
            byte[] s = new byte[256];
            for (int i = 0; i < 256; i++) s[i] = (byte)i;
            int j = 0;
            for (int i = 0; i < 256; i++) { j = (j + s[i] + key[i % key.Length]) & 0xFF; byte t = s[i]; s[i] = s[j]; s[j] = t; }
            byte[] o = new byte[data.Length];
            int x = 0, y = 0;
            for (int n = 0; n < data.Length; n++)
            {
                x = (x + 1) & 0xFF; y = (y + s[x]) & 0xFF;
                byte t = s[x]; s[x] = s[y]; s[y] = t;
                o[n] = (byte)(data[n] ^ s[(s[x] + s[y]) & 0xFF]);
            }
            return o;
        }

        private static byte[] Combine(params byte[][] arrays)
        {
            int total = 0; foreach (byte[] a in arrays) total += a.Length;
            byte[] r = new byte[total]; int off = 0;
            foreach (byte[] a in arrays) { Buffer.BlockCopy(a, 0, r, off, a.Length); off += a.Length; }
            return r;
        }

        private static byte[] HexToBytes(string hex)
        {
            byte[] b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }

        // ---- minimal registry hive (regf) parser ----
        private sealed class Hive
        {
            private readonly byte[] d;
            private const int Base = 0x1000;   // offsets in the hive are relative to the first hbin (0x1000)
            public readonly long Root;

            public Hive(byte[] data)
            {
                d = data;
                if (d.Length < 0x1020 || d[0] != 'r' || d[1] != 'e' || d[2] != 'g' || d[3] != 'f')
                    throw new IOException("Not a registry hive (no 'regf' signature).");
                Root = U32(0x24);
            }

            private int Cell(long off) { return Base + (int)off + 4; }   // skip the 4-byte cell size

            public string NodeName(long nkOff)
            {
                int p = Cell(nkOff);
                int flags = U16(p + 0x02);
                int nameLen = U16(p + 0x48);
                if ((flags & 0x20) != 0) return Encoding.ASCII.GetString(d, p + 0x4C, nameLen);
                return Encoding.Unicode.GetString(d, p + 0x4C, nameLen);
            }

            public string GetClassName(long nkOff)
            {
                int p = Cell(nkOff);
                long classOff = U32(p + 0x30);
                int classLen = U16(p + 0x4A);
                if (classOff == 0xFFFFFFFFL || classLen == 0) return null;
                int cp = Cell(classOff);
                return Encoding.Unicode.GetString(d, cp, classLen);
            }

            public long FindSubkey(long nkOff, string name)
            {
                foreach (long c in EnumChildren(nkOff))
                    if (string.Equals(NodeName(c), name, StringComparison.OrdinalIgnoreCase)) return c;
                return -1;
            }

            public long FindPath(long nkOff, string[] parts)
            {
                long cur = nkOff;
                foreach (string part in parts) { cur = FindSubkey(cur, part); if (cur < 0) return -1; }
                return cur;
            }

            public List<long> EnumChildren(long nkOff)
            {
                List<long> list = new List<long>();
                int p = Cell(nkOff);
                long listOff = U32(p + 0x1C);
                if (listOff == 0xFFFFFFFFL) return list;
                WalkSubkeyList(listOff, list);
                return list;
            }

            private void WalkSubkeyList(long off, List<long> outList)
            {
                int q = Cell(off);
                char a = (char)d[q], b = (char)d[q + 1];
                int count = U16(q + 2);
                if (a == 'l' && (b == 'f' || b == 'h'))
                {
                    for (int i = 0; i < count; i++) outList.Add(U32(q + 4 + i * 8));
                }
                else if (a == 'l' && b == 'i')
                {
                    for (int i = 0; i < count; i++) outList.Add(U32(q + 4 + i * 4));
                }
                else if (a == 'r' && b == 'i')
                {
                    for (int i = 0; i < count; i++) WalkSubkeyList(U32(q + 4 + i * 4), outList);
                }
            }

            public byte[] GetValue(long nkOff, string name)
            {
                int p = Cell(nkOff);
                int valueCount = (int)U32(p + 0x24);
                long valueListOff = U32(p + 0x28);
                if (valueCount == 0 || valueListOff == 0xFFFFFFFFL) return null;
                int vl = Cell(valueListOff);
                for (int i = 0; i < valueCount; i++)
                {
                    long vkOff = U32(vl + i * 4);
                    int vp = Cell(vkOff);
                    if (d[vp] != 'v' || d[vp + 1] != 'k') continue;
                    int nameLen = U16(vp + 0x02);
                    int flags = U16(vp + 0x10);
                    string vname = nameLen == 0 ? "" :
                        ((flags & 0x01) != 0 ? Encoding.ASCII.GetString(d, vp + 0x14, nameLen)
                                             : Encoding.Unicode.GetString(d, vp + 0x14, nameLen));
                    if (!string.Equals(vname, name, StringComparison.OrdinalIgnoreCase)) continue;

                    long dataLen = U32(vp + 0x04);
                    long dataOff = U32(vp + 0x08);
                    if ((dataLen & 0x80000000) != 0)   // data stored inline in the offset field
                    {
                        int len = (int)(dataLen & 0x7FFFFFFF);
                        byte[] inl = new byte[len];
                        Array.Copy(d, vp + 0x08, inl, 0, Math.Min(len, 4));
                        return inl;
                    }
                    int realLen = (int)(dataLen & 0x7FFFFFFF);
                    int dp = Cell(dataOff);
                    byte[] outb = new byte[realLen];
                    Array.Copy(d, dp, outb, 0, Math.Min(realLen, d.Length - dp));
                    return outb;
                }
                return null;
            }

            // File offset + length of a value's data cell (non-inline), for writing it back in place.
            public bool ValueOffsetLen(long nkOff, string name, out int fileOffset, out int length)
            {
                fileOffset = 0; length = 0;
                int p = Cell(nkOff);
                int valueCount = (int)U32(p + 0x24);
                long valueListOff = U32(p + 0x28);
                if (valueCount == 0 || valueListOff == 0xFFFFFFFFL) return false;
                int vl = Cell(valueListOff);
                for (int i = 0; i < valueCount; i++)
                {
                    long vkOff = U32(vl + i * 4);
                    int vp = Cell(vkOff);
                    if (d[vp] != 'v' || d[vp + 1] != 'k') continue;
                    int nameLen = U16(vp + 0x02);
                    int flags = U16(vp + 0x10);
                    string vname = nameLen == 0 ? "" :
                        ((flags & 0x01) != 0 ? Encoding.ASCII.GetString(d, vp + 0x14, nameLen) : Encoding.Unicode.GetString(d, vp + 0x14, nameLen));
                    if (!string.Equals(vname, name, StringComparison.OrdinalIgnoreCase)) continue;
                    long dataLen = U32(vp + 0x04);
                    long dataOff = U32(vp + 0x08);
                    if ((dataLen & 0x80000000) != 0) return false;   // inline small value (V is never inline)
                    length = (int)(dataLen & 0x7FFFFFFF);
                    fileOffset = Cell(dataOff);
                    return true;
                }
                return false;
            }

            // Like ValueOffsetLen but also returns the vk RECORD file offset, so its DataLength field
            // (vk+0x04) can be patched when a value is rewritten shorter in place.
            public bool ValueCells(long nkOff, string name, out int vkRecordOffset, out int dataOffset, out int dataLen)
            {
                vkRecordOffset = 0; dataOffset = 0; dataLen = 0;
                int p = Cell(nkOff);
                int valueCount = (int)U32(p + 0x24);
                long valueListOff = U32(p + 0x28);
                if (valueCount == 0 || valueListOff == 0xFFFFFFFFL) return false;
                int vl = Cell(valueListOff);
                for (int i = 0; i < valueCount; i++)
                {
                    long vkOff = U32(vl + i * 4);
                    int vp = Cell(vkOff);
                    if (d[vp] != 'v' || d[vp + 1] != 'k') continue;
                    int nameLen = U16(vp + 0x02);
                    int flags = U16(vp + 0x10);
                    string vname = nameLen == 0 ? "" :
                        ((flags & 0x01) != 0 ? Encoding.ASCII.GetString(d, vp + 0x14, nameLen) : Encoding.Unicode.GetString(d, vp + 0x14, nameLen));
                    if (!string.Equals(vname, name, StringComparison.OrdinalIgnoreCase)) continue;
                    long dl = U32(vp + 0x04);
                    long doff = U32(vp + 0x08);
                    if ((dl & 0x80000000) != 0) return false;   // inline value - not expected for the alias 'C'
                    vkRecordOffset = vp;
                    dataOffset = Cell(doff);
                    dataLen = (int)(dl & 0x7FFFFFFF);
                    return true;
                }
                return false;
            }

            // The TYPE field (vk+0x0C) of a key's default value (the value whose name is ""). 0xFFFFFFFD if none.
            public uint DefaultValueType(long nkOff)
            {
                int p = Cell(nkOff);
                int valueCount = (int)U32(p + 0x24);
                long valueListOff = U32(p + 0x28);
                if (valueCount == 0 || valueListOff == 0xFFFFFFFFL) return 0xFFFFFFFD;
                int vl = Cell(valueListOff);
                for (int i = 0; i < valueCount; i++)
                {
                    long vkOff = U32(vl + i * 4);
                    int vp = Cell(vkOff);
                    if (d[vp] != 'v' || d[vp + 1] != 'k') continue;
                    int nameLen = U16(vp + 0x02);
                    if (nameLen == 0) return (uint)U32(vp + 0x0C);   // the default (unnamed) value
                }
                return 0xFFFFFFFD;
            }

            private int U16(int o) { return d[o] | (d[o + 1] << 8); }
            private long U32(int o) { return (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24)); }
        }
    }
}
