using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DriveCloner
{
    // Proven free, open-source programs the rescue USB can carry, fetched by the BUILDER from each project's own
    // download (nothing is stored in this repository). They go into the "extra-tools" folder next to DriveCloner.exe,
    // which is kept for later builds and copied into the image, where the desktop and Start list them.
    // Only tools whose licences allow this are here; commercial tools are never downloaded.
    internal static class FreeTools
    {
        private sealed class Tool
        {
            public string Name, Folder, License, Repo, Asset, Page, PageAsset, Kind, Menu, Check;
        }

        private static readonly Tool[] All =
        {
            // File manager used as the desktop's "File Explorer" (GPL-3.0). Runs in WinPE.
            new Tool { Name = "Explorer++", Folder = "Explorer++", License = "GPL-3.0", Repo = "derceg/explorerplusplus",
                       Asset = @"explorerpp_x64\.zip$", Kind = "zip", Check = "Explorer++.exe",
                       Menu = "File Explorer (Explorer++) | Explorer++.exe | | Files" },
            // Text editor (GPL-3.0), portable build.
            new Tool { Name = "Notepad++", Folder = "Notepad++", License = "GPL-3.0", Repo = "notepad-plus-plus/notepad-plus-plus",
                       Asset = @"portable\.x64\.zip$", Kind = "zip", Check = "notepad++.exe",
                       Menu = "Notepad++ | notepad++.exe | | Files" },
            // Archives (LGPL-2.1). The .msi is unpacked with msiexec /a, which installs nothing on the build PC.
            new Tool { Name = "7-Zip", Folder = "7-Zip", License = "LGPL-2.1", Repo = "ip7z/7zip",
                       Asset = @"7z\d+-x64\.msi$", Kind = "msi", Check = "7zFM.exe",
                       Menu = "7-Zip File Manager | Files\\7-Zip\\7zFM.exe | | Files" },
            // Partition / file recovery (GPL-2.0+): TestDisk finds lost partitions, PhotoRec recovers deleted files.
            new Tool { Name = "TestDisk & PhotoRec", Folder = "TestDisk", License = "GPL-2.0+",
                       Page = "https://www.cgsecurity.org/wiki/TestDisk_Download", PageAsset = @"https?://www\.cgsecurity\.org/testdisk-[\d.]+\.win64\.zip|testdisk-[\d.]+\.win64\.zip",
                       Kind = "zip", Check = "testdisk_win.exe",
                       Menu = "TestDisk (find lost partitions) | *\\testdisk_win.exe | | Recovery\r\n" +
                              "PhotoRec (recover deleted files) | *\\qphotorec_win.exe | | Recovery\r\n" +
                              "PhotoRec (text mode) | *\\photorec_win.exe | | Recovery" },
        };

        public static string Describe()
        {
            StringBuilder sb = new StringBuilder();
            foreach (Tool t in All) sb.Append("  - ").Append(t.Name).Append(" (").Append(t.License).Append(")\r\n");
            return sb.ToString();
        }

        // Downloads every tool that is not in `toolsDir` yet. Never fatal: a tool that fails is skipped and logged.
        public static void Fetch(Job job, string toolsDir, string scratch)
        {
            Directory.CreateDirectory(toolsDir);
            Directory.CreateDirectory(scratch);
            foreach (Tool t in All)
            {
                job.ThrowIfCancelled();
                string dest = Path.Combine(toolsDir, t.Folder);
                if (Has(dest, t.Check)) { job.Log("Free tools: " + t.Name + " is already in " + dest + " - kept."); continue; }
                try
                {
                    string url = t.Repo != null ? LatestGitHubAsset(t.Repo, t.Asset) : FromPage(t.Page, t.PageAsset);
                    if (url == null) throw new IOException("no download found");
                    string file = Path.Combine(scratch, Path.GetFileName(new Uri(url).LocalPath));
                    job.Log("Free tools: downloading " + t.Name + " (" + t.License + ") from " + url + " ...");
                    using (WebClient wc = Client()) wc.DownloadFile(url, file);
                    if (Directory.Exists(dest)) Directory.Delete(dest, true);
                    Directory.CreateDirectory(dest);
                    if (t.Kind == "zip") ZipFile.ExtractToDirectory(file, dest);
                    else
                    {
                        StringBuilder o = new StringBuilder();
                        int rc = Proc.Run(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                                          "/a \"" + file + "\" /qn TARGETDIR=\"" + dest + "\"", job, null, o);
                        if (rc != 0) throw new IOException("msiexec /a exit code " + rc);
                        foreach (string msi in Directory.GetFiles(dest, "*.msi")) File.Delete(msi);   // the admin copy of the package
                    }
                    if (!Has(dest, t.Check)) throw new IOException(t.Check + " was not in the download");
                    File.WriteAllText(Path.Combine(dest, "menu.txt"), ResolveMenu(dest, t.Menu));
                    try { File.Delete(file); } catch (Exception) { }
                    job.Log("Free tools: " + t.Name + " added.");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    job.Log("Free tools: " + t.Name + " could not be added (" + ex.Message.Split('\r')[0] + ") - building without it.");
                    try { if (Directory.Exists(dest) && !Has(dest, t.Check)) Directory.Delete(dest, true); } catch (Exception) { }
                }
            }
        }

        private static bool Has(string dir, string exe)
        {
            try { return Directory.Exists(dir) && Directory.GetFiles(dir, exe, SearchOption.AllDirectories).Length > 0; }
            catch (Exception) { return false; }
        }

        // "*\file.exe" in a menu line means "wherever the archive put it" (TestDisk unpacks into a versioned folder).
        private static string ResolveMenu(string dest, string menu)
        {
            StringBuilder sb = new StringBuilder("# Written by DriveCloner's rescue builder. Name | program | arguments | category\r\n");
            foreach (string line in menu.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] p = line.Split('|');
                string path = p[1].Trim();
                if (path.StartsWith("*\\"))
                {
                    string[] hits = Directory.GetFiles(dest, path.Substring(2), SearchOption.AllDirectories);
                    if (hits.Length == 0) continue;
                    path = hits[0].Substring(dest.Length).TrimStart('\\');
                    p[1] = " " + path + " ";
                }
                sb.Append(string.Join("|", p)).Append("\r\n");
            }
            return sb.ToString();
        }

        private static WebClient Client()
        {
            WebClient wc = new WebClient();
            wc.Headers[HttpRequestHeader.UserAgent] = "DriveCloner-rescue-builder";
            return wc;
        }

        private static string LatestGitHubAsset(string repo, string pattern)
        {
            string json;
            using (WebClient wc = Client())
            {
                wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                json = wc.DownloadString("https://api.github.com/repos/" + repo + "/releases/latest");
            }
            foreach (Match m in Regex.Matches(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+)\""))
                if (Regex.IsMatch(m.Groups[1].Value, pattern, RegexOptions.IgnoreCase)) return m.Groups[1].Value;
            return null;
        }

        private static string FromPage(string page, string pattern)
        {
            string html;
            using (WebClient wc = Client()) html = wc.DownloadString(page);
            Match m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return m.Value.StartsWith("http") ? m.Value : new Uri(new Uri(page), "/" + m.Value).ToString();
        }
    }
}
