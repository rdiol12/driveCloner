// PasswordCracker - offline dictionary audit. Hashes each candidate in a wordlist (NT hash =
// MD4 of the UTF-16LE password) and matches it against extracted hashes, recovering only passwords
// weak enough to be in the list. For auditing systems you administer. .NET has no MD4, so it's here.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DriveCloner
{
    internal static class PasswordCracker
    {
        public const string BlankNt = "31d6cfe0d16ae931b73c59d7e0c089c0";

        // Returns a map of NT-hash (lowercase hex) -> recovered plaintext, for the hashes in `pwdump`.
        public static Dictionary<string, string> Crack(List<string> pwdump, string wordlistPath, Action<string> progress)
        {
            HashSet<string> targets = new HashSet<string>();
            foreach (string line in pwdump)
            {
                if (line.StartsWith("#")) continue;
                string[] f = line.Split(':');
                if (f.Length < 4) continue;
                string nt = f[3].ToLowerInvariant();
                if (nt.Length == 32 && nt != BlankNt) targets.Add(nt);
            }

            Dictionary<string, string> found = new Dictionary<string, string>();
            if (targets.Count == 0) return found;

            long tried = 0;
            using (StreamReader r = new StreamReader(wordlistPath, Encoding.UTF8, true))
            {
                string pw;
                while ((pw = r.ReadLine()) != null)
                {
                    string h = NtHashHex(pw);
                    if (targets.Contains(h) && !found.ContainsKey(h))
                    {
                        found[h] = pw;
                        if (found.Count == targets.Count) break;
                    }
                    if (++tried % 1000000 == 0 && progress != null)
                        progress("  ...tried " + tried.ToString("N0", CultureInfo.InvariantCulture) + " candidates, " + found.Count + "/" + targets.Count + " recovered");
                }
            }
            return found;
        }

        public static string NtHashHex(string password)
        {
            byte[] h = Md4.Hash(Encoding.Unicode.GetBytes(password));
            StringBuilder sb = new StringBuilder(32);
            foreach (byte b in h) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        // Raw 16-byte NT hash (MD4 of the UTF-16LE password) - used when writing a new password offline.
        public static byte[] NtHashBytes(string password)
        {
            return Md4.Hash(Encoding.Unicode.GetBytes(password));
        }

        // ---- MD4 (RFC 1320) ----
        private static class Md4
        {
            public static byte[] Hash(byte[] input)
            {
                uint a = 0x67452301, b = 0xefcdab89, c = 0x98badcfe, d = 0x10325476;

                long bitLen = (long)input.Length * 8;
                int padded = ((input.Length + 8) / 64 + 1) * 64;
                byte[] msg = new byte[padded];
                Array.Copy(input, msg, input.Length);
                msg[input.Length] = 0x80;
                for (int i = 0; i < 8; i++) msg[padded - 8 + i] = (byte)(bitLen >> (8 * i));

                uint[] x = new uint[16];
                for (int off = 0; off < padded; off += 64)
                {
                    for (int i = 0; i < 16; i++)
                        x[i] = (uint)(msg[off + i * 4] | (msg[off + i * 4 + 1] << 8) | (msg[off + i * 4 + 2] << 16) | (msg[off + i * 4 + 3] << 24));

                    uint aa = a, bb = b, cc = c, dd = d;

                    int[] s1 = { 3, 7, 11, 19 };
                    for (int i = 0; i < 16; i++)
                    {
                        switch (i % 4)
                        {
                            case 0: a = Rotl(a + F(b, c, d) + x[i], s1[0]); break;
                            case 1: d = Rotl(d + F(a, b, c) + x[i], s1[1]); break;
                            case 2: c = Rotl(c + F(d, a, b) + x[i], s1[2]); break;
                            default: b = Rotl(b + F(c, d, a) + x[i], s1[3]); break;
                        }
                    }

                    int[] k2 = { 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15 };
                    int[] s2 = { 3, 5, 9, 13 };
                    for (int i = 0; i < 16; i++)
                    {
                        uint xk = x[k2[i]];
                        switch (i % 4)
                        {
                            case 0: a = Rotl(a + G(b, c, d) + xk + 0x5A827999, s2[0]); break;
                            case 1: d = Rotl(d + G(a, b, c) + xk + 0x5A827999, s2[1]); break;
                            case 2: c = Rotl(c + G(d, a, b) + xk + 0x5A827999, s2[2]); break;
                            default: b = Rotl(b + G(c, d, a) + xk + 0x5A827999, s2[3]); break;
                        }
                    }

                    int[] k3 = { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };
                    int[] s3 = { 3, 9, 11, 15 };
                    for (int i = 0; i < 16; i++)
                    {
                        uint xk = x[k3[i]];
                        switch (i % 4)
                        {
                            case 0: a = Rotl(a + H(b, c, d) + xk + 0x6ED9EBA1, s3[0]); break;
                            case 1: d = Rotl(d + H(a, b, c) + xk + 0x6ED9EBA1, s3[1]); break;
                            case 2: c = Rotl(c + H(d, a, b) + xk + 0x6ED9EBA1, s3[2]); break;
                            default: b = Rotl(b + H(c, d, a) + xk + 0x6ED9EBA1, s3[3]); break;
                        }
                    }

                    a += aa; b += bb; c += cc; d += dd;
                }

                byte[] outb = new byte[16];
                Put(outb, 0, a); Put(outb, 4, b); Put(outb, 8, c); Put(outb, 12, d);
                return outb;
            }

            private static uint F(uint x, uint y, uint z) { return (x & y) | (~x & z); }
            private static uint G(uint x, uint y, uint z) { return (x & y) | (x & z) | (y & z); }
            private static uint H(uint x, uint y, uint z) { return x ^ y ^ z; }
            private static uint Rotl(uint v, int s) { return (v << s) | (v >> (32 - s)); }
            private static void Put(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        }
    }
}
