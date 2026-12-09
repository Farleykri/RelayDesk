$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'dual-files'
$source = Join-Path $testRoot 'DualFilesFixture.cs'
$binary = Join-Path $testRoot 'DualFilesFixture.exe'
$junction = Join-Path $testRoot 'junction'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using RelayDesk;

internal static class DualFilesFixture
{
    private static int assertions;
    private static string root;
    private static byte[] payload = Enumerable.Range(0, 140000).Select(value => (byte)(value % 251)).ToArray();
    private static HostProfile first = new HostProfile { Name = "Synthetic A", Address = "fixture-a.invalid", User = "fixture" };
    private static HostProfile second = new HostProfile { Name = "Synthetic B", Address = "fixture-b.invalid", User = "fixture" };
    private static readonly Dictionary<string, Dictionary<string, byte[]>> stores = new Dictionary<string, Dictionary<string, byte[]>>();
    private static readonly List<string> staged = new List<string>();
    private static int connections;
    private static Action afterDownload;
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (IOException) { rejected = true; } catch (ArgumentException) { rejected = true; } catch (NotSupportedException) { rejected = true; } catch (OperationCanceledException) { rejected = true; }
        Check(rejected, message);
    }
    private sealed class Remote : IDualFileRemote
    {
        private readonly Dictionary<string, byte[]> files;
        private readonly Func<bool> canceled;
        private bool disposed;
        internal Remote(HostProfile host, Func<bool> canceled) { this.files = stores[host.Id]; this.canceled = canceled; connections++; }
        private void Access() { if (disposed || canceled()) throw new IOException("Synthetic connection canceled."); }
        public List<RemoteFileEntry> List(string path) { Access(); return files.Select(pair => new RemoteFileEntry { Name = Path.GetFileName(pair.Key), Path = pair.Key, Size = (ulong)pair.Value.Length }).ToList(); }
        public string InspectFile(string path) { Access(); byte[] bytes; return files.TryGetValue(path, out bytes) ? DesktopSftpClient.Hash(bytes) : "missing"; }
        public long Download(string path, string destination, Action<string, long> progress)
        {
            Access(); byte[] bytes = files[path]; File.WriteAllBytes(destination, bytes); staged.Add(destination);
            progress("Downloading", bytes.Length); if (afterDownload != null) afterDownload(); return bytes.Length;
        }
        public long Upload(string source, string path, string expected, Action<string, long> progress)
        {
            Access(); if (InspectFile(path) != expected) throw new IOException("Synthetic destination changed.");
            byte[] bytes = File.ReadAllBytes(source); progress("Uploading", bytes.Length); Access(); files[path] = bytes; return bytes.Length;
        }
        public void Dispose() { disposed = true; }
    }
    private static DualFileOperation Operation() { return new DualFileOperation(AppLock.CaptureAccess(), (host, access, canceled) => new Remote(host, canceled)); }
    private static void CleanStaging(string directory)
    {
        Check(!Directory.EnumerateDirectories(directory, ".relaydesk-transfer-*").Any(), "A private staging directory was left behind.");
        Check(staged.All(path => !File.Exists(path)), "A staged remote file was left behind.");
        Check(staged.All(path => !Directory.Exists(Path.GetDirectoryName(path))), "A private remote staging directory was left behind.");
    }
    [STAThread]
    public static int Main(string[] args)
    {
        root = args[0]; Platform.DataDirectoryOverride = Path.Combine(root, "data"); AppLock.InitializeDesktop();
        stores[first.Id] = new Dictionary<string, byte[]> { { "/input.bin", payload } }; stores[second.Id] = new Dictionary<string, byte[]>();
        var app = new Application(); app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var window = new DualFileBrowserWindow(new[] { first, second }, first, (host, epoch, canceled) => new Remote(host, canceled));
            Check(connections == 0, "Constructing the file browser connected to a remote endpoint."); window.Close();
            Paths(); LocalCopies(); RemoteCopies(); CanceledCopies(); Limits(); LockedOperations();
            Console.WriteLine("PASS: " + assertions + " dual-pane file assertions; synthetic local files and injected remote transports only."); return 0;
        }
        finally { AppLock.DisposeDesktop(); app.Shutdown(); }
    }
    private static void Paths()
    {
        foreach (string bad in new[] { "relative", @"C:relative", @"\\server\share\file", @"\\?\C:\file", @"C:\file:stream", @"C:\NUL.txt", @"C:\trailing.\file", "C:\\line\nname" })
            Reject(() => DualFileTransfer.LocalPath(bad), "Unsupported local path accepted: " + bad);
        Reject(() => DualFileTransfer.LocalPath(Path.Combine(root, "junction", "file")), "A local junction was followed.");
        using (var op = Operation())
        {
            Reject(() => DualFileTransfer.State(null, root, op), "A directory was treated as a destination file.");
            var listing = DualFileTransfer.List(null, root, op);
            Check(listing.Any(item => item.Name == "junction" && item.IsSymbolicLink), "The local junction was not marked as a link.");
        }
        Reject(() => DualFileTransfer.RejectSame(first, "/same", first, "/same"), "Identical remote paths were not rejected.");
        Reject(() => DualFileTransfer.Combine(null, root, "../escape"), "A remote file name could escape the local destination directory.");
    }
    private static void LocalCopies()
    {
        string source = Path.Combine(root, "source.bin"), target = Path.Combine(root, "copy.bin"); File.WriteAllBytes(source, payload);
        using (var op = Operation())
        {
            Check(DualFileTransfer.Copy(null, source, null, target, "missing", op, null) == payload.Length, "Local copy byte count differs.");
            Check(File.ReadAllBytes(target).SequenceEqual(payload), "Local copy did not preserve bytes.");
            Reject(() => DualFileTransfer.Copy(null, source, null, target, "missing", op, null), "A new destination was overwritten without replacement confirmation.");
            Reject(() => DualFileTransfer.Copy(null, source, null, source, DualFileTransfer.State(null, source, op), op, null), "A same-file copy was accepted.");
            File.WriteAllText(target, "old"); string state = DualFileTransfer.State(null, target, op);
            Check(DualFileTransfer.Copy(null, source, null, target, state, op, null) == payload.Length && File.ReadAllBytes(target).SequenceEqual(payload), "Confirmed local replacement failed.");
            File.WriteAllText(target, "keep"); state = DualFileTransfer.State(null, target, op);
            Reject(() => DualFileTransfer.Copy(null, source, null, target, state, op, (phase, count) => File.WriteAllText(target, "changed during copy")), "A changed local destination was overwritten.");
            Check(File.ReadAllText(target) == "changed during copy", "Changed local destination was not preserved.");
        }
        CleanStaging(root);
    }
    private static void RemoteCopies()
    {
        string local = Path.Combine(root, "remote-down.bin");
        using (var op = Operation())
        {
            Check(DualFileTransfer.Copy(first, "/input.bin", null, local, "missing", op, null) == payload.Length && File.ReadAllBytes(local).SequenceEqual(payload), "Remote-to-local copy failed.");
            Check(DualFileTransfer.Copy(null, local, second, "/uploaded.bin", "missing", op, null) == payload.Length && stores[second.Id]["/uploaded.bin"].SequenceEqual(payload), "Local-to-remote copy failed.");
            Check(DualFileTransfer.Copy(first, "/input.bin", second, "/copied.bin", "missing", op, null) == payload.Length && stores[second.Id]["/copied.bin"].SequenceEqual(payload), "Host-to-host staged copy failed.");
        }
        using (var op = Operation())
        {
            afterDownload = () => stores[second.Id]["/raced.bin"] = Encoding.UTF8.GetBytes("keep");
            try { Reject(() => DualFileTransfer.Copy(first, "/input.bin", second, "/raced.bin", "missing", op, null), "A remote destination created during download was overwritten."); }
            finally { afterDownload = null; }
            Check(Encoding.UTF8.GetString(stores[second.Id]["/raced.bin"]) == "keep", "Remote destination race lost its original contents.");
        }
        CleanStaging(root);
    }
    private static void CanceledCopies()
    {
        string canceled = Path.Combine(root, "canceled.bin");
        using (var op = Operation())
            Reject(() => DualFileTransfer.Copy(null, Path.Combine(root, "source.bin"), null, canceled, "missing", op, (phase, bytes) => op.Cancel()), "Canceled local copy was committed.");
        Check(!File.Exists(canceled), "Cancellation installed a partial local file.");
        using (var op = Operation())
            Reject(() => DualFileTransfer.Copy(first, "/input.bin", second, "/canceled.bin", "missing", op, (phase, bytes) => op.Cancel()), "Canceled remote copy was committed.");
        Check(!stores[second.Id].ContainsKey("/canceled.bin"), "Cancellation installed a remote file.");
        CleanStaging(root);
    }
    private static void Limits()
    {
        string large = Path.Combine(root, "too-large.bin");
        using (var file = new FileStream(large, FileMode.CreateNew, FileAccess.Write)) file.SetLength(DualFileTransfer.Limit + 1);
        using (var op = Operation()) Reject(() => DualFileTransfer.Copy(null, large, second, "/too-large.bin", "missing", op, null), "The 1 GiB source limit was bypassed.");
        Check(!stores[second.Id].ContainsKey("/too-large.bin"), "An oversized file reached the remote destination.");
        File.Delete(large); CleanStaging(root);
    }
    private static void LockedOperations()
    {
        const string password = "synthetic-dual-files-master-83";
        AppLock.Configure(null, password, false, 0, false);
        using (var operation = Operation())
        {
            AppLock.Lock();
            bool denied = false;
            try { operation.Open(first); } catch (InvalidOperationException) { denied = true; }
            Check(denied, "A file operation connected while locked.");
            denied = false;
            try { new DualFileBrowserWindow(new[] { first }, first, (host, epoch, canceled) => new Remote(host, canceled)); } catch (InvalidOperationException) { denied = true; }
            Check(denied, "The file transfer window was constructed while locked.");
            string error; Check(AppLock.TryUnlockWithPassword(password, AppLock.BeginUnlock(), out error), "The synthetic lock could not be unlocked.");
            denied = false;
            try { operation.Open(first); } catch (InvalidOperationException) { denied = true; }
            Check(denied, "A file operation from an older access epoch revived after unlock.");
        }
        using (var operation = Operation()) Check(DualFileTransfer.List(null, root, operation).Count > 0, "A fresh operation failed after unlock.");
        AppLock.Disable(password);
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
try {
    [void](New-Item -ItemType Directory -Path (Join-Path $testRoot 'target'))
    [void](New-Item -ItemType Junction -Path $junction -Value (Join-Path $testRoot 'target'))
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $wpf = Join-Path $framework 'WPF'
    & (Join-Path $framework 'csc.exe') /nologo /target:exe /langversion:5 /warnaserror+ /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Xaml.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalHistory.cs') (Join-Path $project 'src\FileBrowserWindow.cs') (Join-Path $project 'src\DualFileBrowserWindow.cs') (Join-Path $project 'src\UpdatePathSafety.cs') $source
    if ($LASTEXITCODE -ne 0) { throw 'Dual file browser fixture compilation failed.' }
    & $binary $testRoot
    if ($LASTEXITCODE -ne 0) { throw 'Dual file browser checks failed.' }
}
finally {
    if (Test-Path -LiteralPath $junction) { [IO.Directory]::Delete($junction) }
    Remove-RelayDeskTestDirectory $testRoot
}
