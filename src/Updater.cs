using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RelayDesk
{
    internal sealed class UpdateRelease
    {
        internal Version Version;
        internal Uri ManifestUrl;
        internal Uri PackageUrl;
    }

    internal sealed class UpdateManifest
    {
        internal string Version;
        internal string PackageHash;
        internal Dictionary<string, string> Files;
    }

    internal sealed class PreparedUpdate
    {
        internal string Directory;
        internal UpdateManifest Manifest;
    }

    internal static class UpdateService
    {
        internal const string PackageName = "RelayDesk-Windows-x64.zip";
        internal const string ManifestName = "RelayDesk-update.json";
        private const int PackageLimit = 67108864;
        internal static readonly string[] BinaryNames = { "RelayDesk.exe", "RelayDesk-mcp.exe" };

        internal static UpdateRelease Check(CancellationToken cancellation)
        {
            Uri endpoint = new Uri("https://api.github.com/repos/" + BuildVersion.Repository + "/releases/latest");
            return ParseRelease(Encoding.UTF8.GetString(Download(endpoint, 1048576, cancellation)));
        }

        internal static UpdateRelease ParseRelease(string json)
        {
            var release = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            if (release == null || Boolean(release, "draft") || Boolean(release, "prerelease")) throw new InvalidDataException("No stable update release was returned.");
            string tag = StringValue(release, "tag_name");
            Version version;
            if (!Regex.IsMatch(tag, @"\Av?[0-9]+\.[0-9]+\.[0-9]+\z") || !Version.TryParse(tag.TrimStart('v'), out version)) throw new InvalidDataException("The update release version is invalid.");
            object raw;
            var assets = release.TryGetValue("assets", out raw) ? raw as object[] : null;
            if (assets == null || assets.Length > 50) throw new InvalidDataException("The release has no valid update assets.");
            var urls = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (object item in assets)
            {
                var asset = item as Dictionary<string, object>;
                string name = StringValue(asset, "name");
                if (name != PackageName && name != ManifestName) continue;
                string expected = "https://github.com/" + BuildVersion.Repository + "/releases/download/" + tag + "/" + name;
                string address = StringValue(asset, "browser_download_url");
                if (!String.Equals(address, expected, StringComparison.Ordinal) || urls.ContainsKey(name)) throw new InvalidDataException("The update assets do not belong to the expected release.");
                urls.Add(name, new Uri(address));
            }
            if (urls.Count != 2) throw new InvalidDataException("This release does not contain the official update package and checksum manifest.");
            return new UpdateRelease { Version = version, PackageUrl = urls[PackageName], ManifestUrl = urls[ManifestName] };
        }

        internal static UpdateManifest ParseManifest(string json, Version expectedVersion)
        {
            var value = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
            object raw;
            if (value == null || !value.TryGetValue("schema", out raw) || !(raw is int) || (int)raw != 1 || StringValue(value, "version") != expectedVersion.ToString(3) || StringValue(value, "asset") != PackageName)
                throw new InvalidDataException("The update manifest does not match this release.");
            string hash = StringValue(value, "sha256");
            var files = value.TryGetValue("files", out raw) ? raw as Dictionary<string, object> : null;
            if (!IsHash(hash) || files == null || files.Count != 2 || BinaryNames.Any(name => !files.ContainsKey(name) || !IsHash(files[name] as string)))
                throw new InvalidDataException("The update manifest has invalid file checksums.");
            return new UpdateManifest { Version = expectedVersion.ToString(3), PackageHash = hash, Files = files.ToDictionary(pair => pair.Key, pair => (string)pair.Value, StringComparer.Ordinal) };
        }

        internal static PreparedUpdate Prepare(UpdateRelease release, CancellationToken cancellation)
        {
            if (release.Version <= new Version(BuildVersion.Current)) throw new InvalidOperationException("This release is not newer than the installed version.");
            UpdateManifest manifest = ParseManifest(Encoding.UTF8.GetString(Download(release.ManifestUrl, 65536, cancellation)), release.Version);
            byte[] package = Download(release.PackageUrl, PackageLimit, cancellation);
            if (!String.Equals(Hash(package), manifest.PackageHash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The downloaded package failed checksum verification. Nothing was installed.");
            string root = Path.Combine(Platform.DataDirectory, "updates");
            EnsureNoLinks(root);
            string stage = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            string payload = Path.Combine(stage, "payload");
            Extract(package, payload, manifest, cancellation);
            return new PreparedUpdate { Directory = stage, Manifest = manifest };
        }

        internal static void Extract(byte[] package, string directory, UpdateManifest manifest, CancellationToken cancellation)
        {
            EnsureNoLinks(directory);
            Directory.CreateDirectory(directory);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long expanded = 0;
            using (var stream = new MemoryStream(package, false))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                if (archive.Entries.Count < 2 || archive.Entries.Count > 4) throw new InvalidDataException("The update archive has unexpected files.");
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string name = entry.FullName;
                    if ((!BinaryNames.Contains(name, StringComparer.Ordinal) && name != "README.md" && name != "LICENSE") || !seen.Add(name) ||
                        entry.Length < 1 || entry.Length > 33554432 || (expanded += entry.Length) > PackageLimit ||
                        ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                        throw new InvalidDataException("The update archive contains an unexpected, linked, duplicate or oversized file.");
                    using (Stream input = entry.Open())
                    using (var output = new MemoryStream())
                    {
                        CopyLimited(input, output, (int)Math.Min(entry.Length, 33554432), cancellation);
                        byte[] bytes = output.ToArray();
                        string expected;
                        if (manifest.Files.TryGetValue(name, out expected))
                        {
                            if (!String.Equals(Hash(bytes), expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("An application file failed checksum verification.");
                            File.WriteAllBytes(Path.Combine(directory, name), bytes);
                        }
                    }
                }
            }
            if (BinaryNames.Any(name => !seen.Contains(name))) throw new InvalidDataException("The update archive is missing application files.");
        }

        internal static async Task LaunchInstaller(PreparedUpdate prepared, CancellationToken cancellation)
        {
            string access = AppLock.CaptureAccess();
            cancellation.ThrowIfCancellationRequested();
            string install = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            EnsureNoLinks(install);
            string desktop = Path.Combine(install, "RelayDesk.exe");
            using (Process current = Process.GetCurrentProcess())
            {
                if (!String.Equals(Path.GetFullPath(current.MainModule.FileName), desktop, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Updates require the standard RelayDesk.exe filename.");
                var mcp = new List<object>();
                foreach (Process process in Process.GetProcessesByName("RelayDesk-mcp"))
                {
                    using (process)
                    {
                        try
                        {
                            if (String.Equals(Path.GetFullPath(process.MainModule.FileName), Path.Combine(install, "RelayDesk-mcp.exe"), StringComparison.OrdinalIgnoreCase))
                                mcp.Add(new { pid = process.Id, startedUtcTicks = process.StartTime.ToUniversalTime().Ticks });
                        }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    }
                }
                string helper = Path.Combine(prepared.Directory, "RelayDesk-update-helper.exe");
                File.Copy(desktop, helper, false);
                var plan = new
                {
                    schema = 1, version = prepared.Manifest.Version, installDirectory = install, stageDirectory = prepared.Directory,
                    desktopPid = current.Id, desktopStartedUtcTicks = current.StartTime.ToUniversalTime().Ticks,
                    mcpProcesses = mcp.ToArray(), files = prepared.Manifest.Files.Select(pair => new { name = pair.Key, sha256 = pair.Value }).ToArray()
                };
                string request = Path.Combine(prepared.Directory, "request.json");
                File.WriteAllText(request, new JavaScriptSerializer().Serialize(plan), new UTF8Encoding(false));
                var start = new ProcessStartInfo(helper, "--apply-update " + Platform.QuoteArgument(request)) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = prepared.Directory };
                AppLock.EnsureAccess(access);
                cancellation.ThrowIfCancellationRequested();
                using (Process worker = Process.Start(start))
                {
                    try
                    {
                        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
                        while (DateTime.UtcNow < deadline)
                        {
                            AppLock.EnsureAccess(access);
                            cancellation.ThrowIfCancellationRequested();
                            string readyPath = Path.Combine(prepared.Directory, "ready.json");
                            if (File.Exists(readyPath))
                            {
                                var ready = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(readyPath));
                                object pid;
                                if (ready != null && Boolean(ready, "ready") && ready.TryGetValue("helperPid", out pid) && pid is int && (int)pid == worker.Id) return;
                                throw new InvalidDataException("The update installer did not confirm a safe handoff.");
                            }
                            if (worker.HasExited) throw new InvalidOperationException("The update installer stopped before handoff. Nothing was installed.");
                            await Task.Delay(100, cancellation);
                        }
                        throw new TimeoutException("The update installer did not become ready. Nothing was installed.");
                    }
                    catch { if (!worker.HasExited) worker.Kill(); throw; }
                }
            }
        }

        internal static void EnsureNoLinks(string path)
        {
            UpdatePathSafety.EnsureSafePath(path);
        }

        internal static bool IsHash(string value) { return value != null && Regex.IsMatch(value, @"\A[0-9a-fA-F]{64}\z"); }
        internal static string Hash(byte[] bytes) { using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""); }
        private static string StringValue(Dictionary<string, object> value, string key) { object raw; return value != null && value.TryGetValue(key, out raw) ? raw as string ?? "" : ""; }
        private static bool Boolean(Dictionary<string, object> value, string key) { object raw; return value != null && value.TryGetValue(key, out raw) && raw is bool && (bool)raw; }

        internal static void ValidateDownloadUri(Uri address)
        {
            string[] hosts = { "api.github.com", "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com" };
            if (address == null || !address.IsAbsoluteUri || address.Scheme != "https" || address.Port != 443 || address.UserInfo.Length != 0 || address.Fragment.Length != 0 || !hosts.Contains(address.Host, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("An update download attempted an unapproved address.");
        }

        private static byte[] Download(Uri address, int limit, CancellationToken cancellation)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            for (int redirects = 0; redirects < 6; redirects++)
            {
                cancellation.ThrowIfCancellationRequested();
                ValidateDownloadUri(address);
                var request = (HttpWebRequest)WebRequest.Create(address);
                request.AllowAutoRedirect = false; request.Timeout = 15000; request.ReadWriteTimeout = 15000;
                request.UserAgent = "RelayDesk/" + BuildVersion.Current; request.Accept = "application/octet-stream, application/json";
                using (cancellation.Register(request.Abort))
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    int status = (int)response.StatusCode;
                    if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                    {
                        string location = response.Headers["Location"];
                        if (String.IsNullOrEmpty(location)) throw new InvalidDataException("The update server omitted its redirect destination.");
                        address = new Uri(address, location); continue;
                    }
                    if (status != 200 || response.ContentLength > limit) throw new InvalidDataException("The update server returned an invalid or oversized response.");
                    using (Stream stream = response.GetResponseStream())
                    using (var output = new MemoryStream()) { CopyLimited(stream, output, limit, cancellation); return output.ToArray(); }
                }
            }
            throw new InvalidDataException("The update server returned too many redirects.");
        }

        private static void CopyLimited(Stream input, Stream output, int limit, CancellationToken cancellation)
        {
            byte[] buffer = new byte[16384]; int count; int total = 0;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                if ((total += count) > limit) throw new InvalidDataException("An update file exceeds its size limit.");
                output.Write(buffer, 0, count);
            }
        }
    }

    internal sealed class UpdateWindow : Window
    {
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private bool closed;
        private bool installing;
        private bool shutdownCommitted;
        internal UpdateWindow(Window owner)
        {
            Owner = owner; Title = "RelayDesk updates"; Width = 580; Height = 360; MinWidth = 500; MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = owner.Background; Foreground = owner.Foreground; FontFamily = owner.FontFamily; FontSize = 14;
            var panel = new StackPanel { Margin = new Thickness(22) }; Content = panel;
            panel.Children.Add(ProfileEditor.Text("RelayDesk " + BuildVersion.Current, 22));
            panel.Children.Add(ProfileEditor.Text("Updates come from github.com/" + BuildVersion.Repository + ". Nothing installs automatically. Your local hosts, passwords and history stay in place.", 14));
            var status = ProfileEditor.Text("Check for a new stable release.", 14); status.Margin = new Thickness(0, 16, 0, 14); panel.Children.Add(status);
            AutomationProperties.SetAutomationId(status, "UpdateStatus");
            var actions = new WrapPanel(); panel.Children.Add(actions);
            var check = ProfileEditor.Button("Check for updates", false);
            var download = ProfileEditor.Button("Download update", false); download.IsEnabled = false;
            var install = ProfileEditor.Button("Install and restart", true); install.IsEnabled = false;
            AutomationProperties.SetAutomationId(check, "CheckForUpdatesButton");
            AutomationProperties.SetAutomationId(download, "DownloadUpdateButton");
            AutomationProperties.SetAutomationId(install, "InstallUpdateButton");
            actions.Children.Add(check); actions.Children.Add(download); actions.Children.Add(install);
            UpdateRelease release = null; PreparedUpdate prepared = null;
            check.Click += async delegate
            {
                check.IsEnabled = download.IsEnabled = install.IsEnabled = false;
                status.Text = "Checking the official GitHub release…";
                try
                {
                    release = await Task.Run(() => UpdateService.Check(cancellation.Token));
                    if (closed) return;
                    bool newer = release.Version > new Version(BuildVersion.Current);
                    status.Text = newer ? "Version " + release.Version.ToString(3) + " is available. Download it first, then choose whether to install." : "You have the latest stable release (" + BuildVersion.Current + ").";
                    download.IsEnabled = newer;
                }
                catch (Exception) { if (!closed) status.Text = "Could not check for updates. Check your connection or the repository's Releases page. Nothing was installed."; }
                finally { if (!closed) check.IsEnabled = true; }
            };
            download.Click += async delegate
            {
                check.IsEnabled = download.IsEnabled = install.IsEnabled = false;
                status.Text = "Downloading and verifying the package and application checksums…";
                try
                {
                    prepared = await Task.Run(() => UpdateService.Prepare(release, cancellation.Token));
                    if (closed) return;
                    status.Text = "Version " + prepared.Manifest.Version + " is verified and ready. Installation closes SSH sessions and restarts RelayDesk and its MCP connections.";
                    install.IsEnabled = true;
                }
                catch (Exception) { if (!closed) status.Text = "The update could not be downloaded or verified. Nothing was installed."; }
                finally { if (!closed) check.IsEnabled = true; }
            };
            install.Click += async delegate
            {
                if (prepared == null || MessageBox.Show(this, "Install RelayDesk " + prepared.Manifest.Version + " now?\n\nThis replaces the app files, closes all SSH sessions and restarts RelayDesk. MCP clients may need to reconnect. Your local hosts, saved passwords and history stay in place. A rollback copy is kept.", "Install update", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                check.IsEnabled = download.IsEnabled = install.IsEnabled = false;
                installing = true;
                try
                {
                    status.Text = "Preparing the verified installer…";
                    await UpdateService.LaunchInstaller(prepared, cancellation.Token);
                    shutdownCommitted = true;
                    Application.Current.Shutdown();
                }
                catch (Exception) { if (!closed) { status.Text = "The installer could not safely start. RelayDesk remains open. Nothing was installed."; check.IsEnabled = true; } }
                finally { installing = false; }
            };
            Closing += delegate(object sender, System.ComponentModel.CancelEventArgs args) { if (installing && !shutdownCommitted && !AppLock.IsLocked) args.Cancel = true; };
            Closed += delegate { closed = true; cancellation.Cancel(); };
            if (!String.IsNullOrEmpty(Platform.DataDirectoryOverride))
            {
                check.IsEnabled = false;
                status.Text = "Update the main app from its normal workspace. Updates are disabled for isolated --data-dir instances.";
            }
        }
    }
}
