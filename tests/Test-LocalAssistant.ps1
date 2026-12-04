[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'local-assistant'
$source = Join-Path $testRoot 'LocalAssistantFixture.cs'
$binary = Join-Path $testRoot 'LocalAssistantFixture.exe'
@'
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using RelayDesk;

internal static class LocalAssistantFixture
{
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static TcpListener Listener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return listener;
    }
    private static string Endpoint(TcpListener listener) { return "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/v1"; }
    private static Task Serve(TcpListener listener, Action<string, string> inspect, string body, string headers, int delay)
    {
        return Task.Run(() =>
        {
            using (TcpClient client = listener.AcceptTcpClient())
            using (NetworkStream stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true))
            {
                string first = reader.ReadLine(); int length = 0; string line;
                while (!String.IsNullOrEmpty(line = reader.ReadLine()))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = Int32.Parse(line.Substring(15).Trim());
                char[] content = new char[length]; int read = 0;
                while (read < length) { int count = reader.Read(content, read, length - read); if (count == 0) break; read += count; }
                inspect(first, new String(content, 0, read));
                if (delay > 0) Thread.Sleep(delay);
                byte[] payload = Encoding.UTF8.GetBytes(body);
                byte[] prefix = Encoding.ASCII.GetBytes("HTTP/1.1 " + headers + "\r\nContent-Type: application/json\r\nContent-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n");
                try { stream.Write(prefix, 0, prefix.Length); stream.Write(payload, 0, payload.Length); } catch (IOException) { }
            }
        });
    }
    public static int Main()
    {
        foreach (string valid in new[] { "http://127.0.0.1:11434/v1", "http://localhost:1234/v1/", "http://[::1]:11434/v1" })
            Assert(LocalAssistantClient.ValidateEndpoint(valid).IsLoopback, "A loopback endpoint was rejected.");
        foreach (string invalid in new[] { "https://api.openai.com/v1", "http://192.0.2.33:8080/v1", "file:///C:/model", "http://user:secret@127.0.0.1/v1", "http://127.0.0.1/v1?token=secret", "http://127.0.0.1/v1#fragment", "http://localhost.example/v1" })
        {
            bool rejected = false; try { LocalAssistantClient.ValidateEndpoint(invalid); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "An external or credential-bearing endpoint was accepted.");
        }
        var models = Listener();
        try
        {
            Task server = Serve(models, (first, body) => Assert(first == "GET /v1/models HTTP/1.1" && body.Length == 0, "Model discovery sent context or used an incorrect request."), "{\"data\":[{\"id\":\"fixture-b\"},{\"id\":\"fixture-a\"}]}", "200 OK", 0);
            var result = LocalAssistantClient.ModelsAsync(Endpoint(models), CancellationToken.None).GetAwaiter().GetResult();
            server.GetAwaiter().GetResult();
            Assert(result.Count == 2 && result[0] == "fixture-a", "The local model list was not parsed.");
        }
        finally { models.Stop(); }
        var chat = Listener();
        try
        {
            Task server = Serve(chat, (first, body) =>
            {
                Assert(first == "POST /v1/chat/completions HTTP/1.1", "The local completion path was wrong.");
                var json = new JavaScriptSerializer().DeserializeObject(body) as System.Collections.Generic.Dictionary<string, object>;
                Assert(json != null && (string)json["model"] == "fixture-model" && (bool)json["stream"] == false && body.Contains("reviewed-test-output"), "The local completion did not send the chosen model and reviewed context.");
            }, "{\"choices\":[{\"message\":{\"content\":\"Diagnostic suggestion only.\"}}]}", "200 OK", 0);
            string result = LocalAssistantClient.ChatAsync(Endpoint(chat), "fixture-model", "Explain", "reviewed-test-output", CancellationToken.None).GetAwaiter().GetResult();
            server.GetAwaiter().GetResult();
            Assert(result == "Diagnostic suggestion only.", "The completion response was not parsed.");
        }
        finally { chat.Stop(); }
        var redirect = Listener(); var target = Listener();
        try
        {
            Task server = Serve(redirect, (first, body) => { }, "", "302 Found\r\nLocation: " + Endpoint(target) + "/models", 0);
            bool refused = false;
            try { LocalAssistantClient.ModelsAsync(Endpoint(redirect), CancellationToken.None).GetAwaiter().GetResult(); } catch (InvalidOperationException error) { refused = error.Message.Contains("redirect"); }
            server.GetAwaiter().GetResult();
            Assert(refused && !target.Pending(), "The assistant followed an HTTP redirect.");
        }
        finally { redirect.Stop(); target.Stop(); }
        var canceled = Listener();
        try
        {
            var accepted = new ManualResetEvent(false);
            Task server = Serve(canceled, (first, body) => accepted.Set(), "{\"data\":[]}", "200 OK", 500);
            using (var source = new CancellationTokenSource())
            {
                Task pending = LocalAssistantClient.ModelsAsync(Endpoint(canceled), source.Token);
                Assert(accepted.WaitOne(5000), "The cancellation fixture did not receive the local request.");
                source.Cancel(); bool stopped = false;
                try { pending.GetAwaiter().GetResult(); } catch (OperationCanceledException) { stopped = true; }
                Assert(stopped, "Cancel did not abort the local model request.");
            }
            server.GetAwaiter().GetResult();
        }
        finally { canceled.Stop(); }
        bool bounded = false;
        try { LocalAssistantClient.ChatAsync("http://127.0.0.1:9/v1", "fixture", "Explain", new String('x', 32769), CancellationToken.None).GetAwaiter().GetResult(); }
        catch (ArgumentException) { bounded = true; }
        Assert(bounded, "Oversized terminal context was accepted.");
        Console.WriteLine("RelayDesk local assistant loopback, model discovery, completion, redirect refusal, cancellation and context-limit checks passed.");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /reference:System.Security.dll /target:exe /platform:x64 /langversion:5 /warnaserror+ `
    /reference:System.Web.Extensions.dll "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" `
    "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalAssistantWindow.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'Local assistant fixture compilation failed.' }
& $binary
if ($LASTEXITCODE -ne 0) { throw 'Local assistant checks failed.' }
Write-Output "Isolated local assistant test data: $testRoot"
