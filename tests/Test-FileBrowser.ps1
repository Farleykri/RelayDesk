$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'file-browser'
$source = Join-Path $testRoot 'FileBrowserFixture.cs'
$binary = Join-Path $testRoot 'FileBrowserFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RelayDesk;

internal static class FileBrowserFixture
{
    private static readonly byte[] Handle = { 7, 11 };
    public static int Main(string[] args)
    {
        InvalidPaths(); ListDirectory(); BinaryRead(); SymlinkRead(); UploadAndVerify(false); UploadAndVerify(true); ChangedDestination(); ConfirmedDestination(args[0]);
        Console.WriteLine("RelayDesk file browser path validation, directory listing, binary transfer, atomic save, changed-file rejection and readback checks passed.");
        return 0;
    }
    private static void InvalidPaths()
    {
        foreach (string path in new[] { "relative", "/var/../etc", "/var//file", "/var/./file", "/file\nnext", "/dir\\file", "/file/" }) Reject(() => DesktopSftpClient.ValidatePath(path, false));
        Check(DesktopSftpClient.ParentPath("/dir/file") == "/dir" && DesktopSftpClient.ParentPath("/dir") == "/" && DesktopSftpClient.CombinePath("/", "file name") == "/file name", "Path helpers changed a canonical name.");
        Reject(() => DesktopSftpClient.DecodeText(new byte[] { 1, 0, 2 }));
    }
    private static void ListDirectory()
    {
        using (var responses = Version()) using (var requests = new MemoryStream())
        {
            Attrs(responses, 1, 0, 0x41ed); Canonical(responses, 2, "/"); FileHandle(responses, 3);
            Frame(responses, 104, 4, writer => { UInt(writer, 5); Name(writer, ".", 0, 0x41ed); Name(writer, "folder", 0, 0x41ed); Name(writer, "binary.dat", 90000, 0x81a4); Name(writer, "linked", 1, 0xa1ff); Name(writer, "bad\nname", 1, 0x81a4); });
            Status(responses, 5, 1); Status(responses, 6, 0); responses.Position = 0;
            using (var client = new DesktopSftpClient(responses, requests))
            {
                var entries = client.List("/"); Check(entries.Count == 3 && entries[0].IsDirectory && entries.Any(value => value.IsSymbolicLink), "Directory listing lost types, unsafe names or dot filtering.");
                Check(entries.Any(value => value.Path == "/binary.dat" && value.Size == 90000), "Directory entry size or canonical path was incorrect.");
            }
        }
    }
    private static void BinaryRead()
    {
        byte[] payload = Enumerable.Range(0, 90000).Select(value => (byte)(value % 251)).ToArray();
        using (var responses = Version()) using (var requests = new MemoryStream())
        {
            ReadSequence(responses, 1, "/large.bin", payload); responses.Position = 0;
            using (var client = new DesktopSftpClient(responses, requests)) Check(client.ReadBytes("/large.bin", 100000).SequenceEqual(payload), "Binary data larger than 64 KiB did not roundtrip.");
        }
    }
    private static void SymlinkRead()
    {
        using (var responses = Version()) using (var requests = new MemoryStream())
        {
            Attrs(responses, 1, 0, 0x41ed); Attrs(responses, 2, 10, 0xa1ff); responses.Position = 0;
            using (var client = new DesktopSftpClient(responses, requests)) Reject(() => client.ReadBytes("/linked", 10000));
            Check(!RequestTypes(requests).Contains((byte)3), "A symbolic link was opened before rejection.");
        }
    }
    private static void UploadAndVerify(bool corruptReadback)
    {
        byte[] payload = Enumerable.Range(0, 70000).Select(value => (byte)(value % 251)).ToArray();
        using (var responses = Version()) using (var requests = new MemoryStream())
        {
            Attrs(responses, 1, 0, 0x41ed); Canonical(responses, 2, "/"); Status(responses, 3, 2); FileHandle(responses, 4);
            Status(responses, 5, 0); Status(responses, 6, 0); Status(responses, 7, 0); Attrs(responses, 8, (ulong)payload.Length, 0x8180); Status(responses, 9, 0);
            Attrs(responses, 10, 0, 0x41ed); Canonical(responses, 11, "/"); Status(responses, 12, 2); Status(responses, 13, 0); Status(responses, 14, 0);
            byte[] observed = (byte[])payload.Clone(); if (corruptReadback) observed[2000] ^= 1;
            ReadSequence(responses, 15, "/out.bin", observed); responses.Position = 0;
            using (var client = new DesktopSftpClient(responses, requests))
            {
                if (corruptReadback) Reject(() => client.WriteBytes("/out.bin", payload, null));
                else client.WriteBytes("/out.bin", payload, null);
            }
            Check(RequestTypes(requests).Contains((byte)200), "Upload did not use an atomic commit extension.");
            Check(RequestTypes(requests).Count(value => value == 5) == 4, "Upload success was reported without reading back all uploaded data.");
        }
    }
    private static void ChangedDestination()
    {
        using (var responses = Version()) using (var requests = new MemoryStream())
        {
            Attrs(responses, 1, 0, 0x41ed); Canonical(responses, 2, "/"); Attrs(responses, 3, 3, 0x81a4); FileHandle(responses, 4); Status(responses, 5, 0); FileHandle(responses, 6);
            Status(responses, 7, 0); Attrs(responses, 8, 3, 0x8180); Status(responses, 9, 0); Status(responses, 10, 0);
            Attrs(responses, 11, 0, 0x41ed); Canonical(responses, 12, "/"); Attrs(responses, 13, 9, 0x81a4); Status(responses, 14, 0); responses.Position = 0;
            using (var client = new DesktopSftpClient(responses, requests)) Reject(() => client.WriteBytes("/existing", Encoding.UTF8.GetBytes("new"), null));
            Check(!RequestTypes(requests).Contains((byte)200), "A changed destination was overwritten.");
            Check(RequestTypes(requests).Last() == 13, "A rejected upload did not remove its own staging file.");
        }
    }
    private static void ConfirmedDestination(string root)
    {
        string source = Path.Combine(root, "confirmed-source.bin"); File.WriteAllBytes(source, new byte[] { 1, 2, 3 });
        using (var responses = Version()) using (var requests = new MemoryStream())
        {
            Attrs(responses, 1, 0, 0x41ed); Canonical(responses, 2, "/"); Status(responses, 3, 2); responses.Position = 0;
            using (var client = new DesktopSftpClient(responses, requests)) Check(client.InspectFile("/new.bin") == "missing", "A missing destination was not identified for confirmation.");
        }
        using (var responses = Version()) using (var requests = new MemoryStream())
        {
            Attrs(responses, 1, 0, 0x41ed); Canonical(responses, 2, "/"); Attrs(responses, 3, 3, 0x81a4); responses.Position = 0;
            using (var client = new DesktopSftpClient(responses, requests)) Reject(() => client.Upload(source, "/new.bin", null, "missing", null));
            Check(!RequestTypes(requests).Contains((byte)3) && !RequestTypes(requests).Contains((byte)200), "A destination created after confirmation was opened or overwritten.");
        }
    }
    private static uint ReadSequence(Stream wire, uint id, string path, byte[] payload)
    {
        Attrs(wire, id++, 0, 0x41ed); Attrs(wire, id++, (ulong)payload.Length, 0x81a4); Canonical(wire, id++, "/"); FileHandle(wire, id++); Attrs(wire, id++, (ulong)payload.Length, 0x81a4);
        for (int offset = 0; offset < payload.Length; offset += 32768)
        {
            int start = offset, count = Math.Min(32768, payload.Length - start); Frame(wire, 103, id++, writer => Bytes(writer, payload.Skip(start).Take(count).ToArray()));
        }
        Status(wire, id++, 1); Attrs(wire, id++, (ulong)payload.Length, 0x81a4); Attrs(wire, id++, 0, 0x41ed); Attrs(wire, id++, (ulong)payload.Length, 0x81a4); Status(wire, id++, 0);
        return id;
    }
    private static MemoryStream Version()
    {
        var wire = new MemoryStream(); Frame(wire, 2, null, writer => { UInt(writer, 3); Text(writer, "hardlink@openssh.com"); Text(writer, "1"); Text(writer, "posix-rename@openssh.com"); Text(writer, "1"); }); return wire;
    }
    private static void Frame(Stream wire, byte type, uint? id, Action<BinaryWriter> body)
    {
        using (var payload = new MemoryStream()) using (var writer = new BinaryWriter(payload)) { writer.Write(type); if (id.HasValue) UInt(writer, id.Value); body(writer); byte[] data = payload.ToArray(); using (var prefix = new MemoryStream()) using (var header = new BinaryWriter(prefix)) { UInt(header, (uint)data.Length); byte[] length = prefix.ToArray(); wire.Write(length, 0, length.Length); } wire.Write(data, 0, data.Length); }
    }
    private static void Attrs(Stream wire, uint id, ulong length, uint mode) { Frame(wire, 105, id, writer => Attributes(writer, length, mode)); }
    private static void Attributes(BinaryWriter writer, ulong length, uint mode) { UInt(writer, 15); UInt(writer, (uint)(length >> 32)); UInt(writer, (uint)length); UInt(writer, 1000); UInt(writer, 1000); UInt(writer, mode); UInt(writer, 1700000000); UInt(writer, 1700000000); }
    private static void Name(BinaryWriter writer, string name, ulong length, uint mode) { Text(writer, name); Text(writer, name); Attributes(writer, length, mode); }
    private static void Canonical(Stream wire, uint id, string path) { Frame(wire, 104, id, writer => { UInt(writer, 1); Name(writer, path, 0, 0x41ed); }); }
    private static void FileHandle(Stream wire, uint id) { Frame(wire, 102, id, writer => Bytes(writer, Handle)); }
    private static void Status(Stream wire, uint id, uint status) { Frame(wire, 101, id, writer => { UInt(writer, status); Text(writer, "fixture status"); Text(writer, "en"); }); }
    private static void UInt(BinaryWriter writer, uint value) { writer.Write(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value }); }
    private static void Bytes(BinaryWriter writer, byte[] bytes) { UInt(writer, (uint)bytes.Length); writer.Write(bytes); }
    private static void Text(BinaryWriter writer, string text) { Bytes(writer, Encoding.UTF8.GetBytes(text)); }
    private static byte[] RequestTypes(MemoryStream stream)
    {
        byte[] bytes = stream.ToArray(); var types = new List<byte>(); int offset = 0;
        while (offset < bytes.Length) { int length = (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3]; types.Add(bytes[offset + 4]); offset += 4 + length; }
        return types.ToArray();
    }
    private static void Reject(Action action) { bool rejected = false; try { action(); } catch (IOException) { rejected = true; } catch (ArgumentException) { rejected = true; } Check(rejected, "An invalid operation was accepted."); }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
try {
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $wpf = Join-Path $framework 'WPF'
    & (Join-Path $framework 'csc.exe') /nologo /target:exe /langversion:5 /warnaserror+ /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Xaml.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalHistory.cs') (Join-Path $project 'src\FileBrowserWindow.cs') $source
    if ($LASTEXITCODE -ne 0) { throw 'File browser fixture compilation failed.' }
    & $binary $testRoot
    if ($LASTEXITCODE -ne 0) { throw 'File browser checks failed.' }
}
finally {
    Remove-RelayDeskTestDirectory $testRoot
}
