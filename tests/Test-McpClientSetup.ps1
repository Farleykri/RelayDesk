[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'mcp-client-setup'
$source = Join-Path $testRoot 'SetupFixture.cs'
$binary = Join-Path $testRoot 'SetupFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using RelayDesk;

internal static class SetupFixture
{
    private static int assertions;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new Exception(message); }
    private static void Reject(Action operation, string message) { try { operation(); } catch (Exception error) { Check(!error.Message.Contains("fixture-sensitive-value"), "A client error exposed a configuration secret."); return; } throw new Exception(message); }
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "mcp") return FakeCodex(args);
        if (System.IO.Path.GetFileName(Environment.GetCommandLineArgs()[0]) == "RelayDesk-mcp.exe") return FakeMcp();
        string root = args[0];
        string cli = System.IO.Path.Combine(root, "codex.exe");
        string server = System.IO.Path.Combine(root, "RelayDesk-mcp.exe");
        File.Copy(Environment.GetCommandLineArgs()[0], cli); File.Copy(Environment.GetCommandLineArgs()[0], server);
        string home = System.IO.Path.Combine(root, "codex-home"); Directory.CreateDirectory(home);
        string codexPath = System.IO.Path.Combine(home, "config.toml");
        string claudePath = System.IO.Path.Combine(root, "claude", "claude_desktop_config.json"); Directory.CreateDirectory(System.IO.Path.GetDirectoryName(claudePath));
        var backend = new McpClientSetupBackend(server, home, claudePath, cli);
        string priorEnvironment = Environment.GetEnvironmentVariable("CODEX_HOME");

        string other = "{\"theme\":\"dark\",\"mcpServers\":{\"other\":{\"command\":\"other.exe\",\"env\":{\"TOKEN\":\"fixture-sensitive-value\"}}}}";
        File.WriteAllText(claudePath, other);
        var status = backend.Inspect("claude");
        Check(!status.Configured && status.CanConfigure, "An unrelated Claude server was treated as RelayDesk.");
        Check(!status.Message.Contains("TOKEN") && !status.Message.Contains("fixture-sensitive-value"), "Inspect exposed unrelated environment configuration.");
        status = backend.Configure("claude", false);
        Check(status.PathMatches && status.BackupPath != null, "Claude registration was not saved and backed up.");
        Check(File.ReadAllText(status.BackupPath) == other, "The adjacent backup did not preserve exact original bytes.");
        var saved = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(claudePath));
        var servers = (Dictionary<string, object>)saved["mcpServers"];
        Check((string)saved["theme"] == "dark" && ((Dictionary<string, object>)((Dictionary<string, object>)servers["other"])["env"])["TOKEN"].Equals("fixture-sensitive-value"), "Claude setup changed unrelated settings.");
        Check(((Dictionary<string, object>)servers["relaydesk"]).Count == 2, "Claude registration included additional settings.");
        FileSecurity acl = File.GetAccessControl(status.BackupPath);
        Check(acl.AreAccessRulesProtected, "The configuration backup inherited broad access.");
        string sid = WindowsIdentity.GetCurrent().User.Value;
        Check(acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().All(rule => rule.IdentityReference.Value == sid), "A different identity can read the private backup.");
        int backups = Directory.GetFiles(System.IO.Path.GetDirectoryName(claudePath), "*.relaydesk-backup-*").Length;
        string matching = File.ReadAllText(claudePath);
        Check(backend.Configure("claude", false).PathMatches && File.ReadAllText(claudePath) == matching, "Matching registration was unnecessarily rewritten.");
        Check(Directory.GetFiles(System.IO.Path.GetDirectoryName(claudePath), "*.relaydesk-backup-*").Length == backups, "A no-op setup created a backup.");
        File.WriteAllText(claudePath, "{\"mcpServers\":{\"relaydesk\":{\"command\":\"old.exe\",\"env\":{\"TOKEN\":\"fixture-sensitive-value\"}}}}" );
        string collision = File.ReadAllText(claudePath);
        Check(backend.Inspect("claude").Configured && !backend.Inspect("claude").PathMatches, "A mismatched registration was not detected.");
        Reject(() => backend.Configure("claude", false), "Replacement did not require consent.");
        Check(File.ReadAllText(claudePath) == collision, "Unapproved replacement modified settings.");
        Check(backend.Configure("claude", true).PathMatches, "Approved Claude replacement failed.");
        File.WriteAllText(claudePath, other);
        string external = "{\"theme\":\"external edit\",\"mcpServers\":{}}";
        string newest = "{\"theme\":\"newest edit\",\"mcpServers\":{}}";
        var atSwap = new McpClientSetupBackend(server, home, claudePath, cli, path => AtomicExternal(path, external), null);
        Reject(() => atSwap.Configure("claude", false), "A final-swap concurrent edit was silently overwritten.");
        Check(File.ReadAllText(claudePath) == external, "The exact file displaced by the commit was not restored.");
        File.WriteAllText(claudePath, other);
        var atRecovery = new McpClientSetupBackend(server, home, claudePath, cli, path => AtomicExternal(path, external), path => AtomicExternal(path, newest));
        Reject(() => atRecovery.Configure("claude", false), "Concurrent recovery was silently accepted.");
        Check(File.ReadAllText(claudePath) == newest, "An editor save during recovery was lost.");
        foreach (string malformed in new[] { "null", "[]", "{broken", "{\"mcpServers\":[]}", "{\"mcpServers\":{},\"mcpServers\":{}}", "{\"other\":{\"token\":1,\"to\\u006ben\":2}}", "{\"fixture-sensitive-value\":broken}" })
        {
            File.WriteAllText(claudePath, malformed);
            Check(!backend.Inspect("claude").CanConfigure, "Malformed Claude settings were eligible for automatic changes.");
            Reject(() => backend.Configure("claude", true), "Malformed settings were overwritten.");
            Check(File.ReadAllText(claudePath) == malformed, "Failed setup modified malformed settings.");
        }

        string toml = "model = \"fixture-model\"\n[mcp_servers.other]\ncommand = \"other.exe\"\n[mcp_servers.other.env]\nTOKEN = \"fixture-sensitive-value\"\n";
        File.WriteAllText(codexPath, toml);
        Check(!backend.Inspect("codex").Configured, "Fake CLI missing-server state was not recognized.");
        status = backend.Configure("codex", false);
        Check(status.PathMatches && File.ReadAllText(status.BackupPath) == toml, "Codex original configuration was not backed up.");
        Check(File.ReadAllText(codexPath).StartsWith(toml, StringComparison.Ordinal), "Codex setup did not preserve unrelated settings.");
        Check(Environment.GetEnvironmentVariable("CODEX_HOME") == priorEnvironment, "Setup changed the parent process CODEX_HOME.");
        Check(backend.Inspect("codex").PathMatches, "Saved Codex registration did not match.");
        foreach (string mode in new[] { "tamper", "fail", "corrupt", "bad-output" })
        {
            string original = toml + "# mode=" + mode + "\n";
            File.WriteAllText(codexPath, original);
            Reject(() => backend.Configure("codex", true), "A failed or tampered CLI preparation was committed.");
            Check(File.ReadAllText(codexPath) == original, "Failed Codex preparation modified the live config.");
        }
        File.WriteAllText(codexPath, toml + "# concurrent=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(codexPath)) + "\n");
        Reject(() => backend.Configure("codex", true), "A concurrent client edit was overwritten.");
        Check(File.ReadAllText(codexPath).EndsWith("# external edit\n"), "The concurrent editor's change was lost.");
        var missingCli = new McpClientSetupBackend(server, home, claudePath, null);
        Check(!missingCli.Inspect("codex").CanConfigure && missingCli.Manual("codex").Contains("[mcp_servers.relaydesk]"), "Missing CLI did not offer manual configuration.");
        var specialPath = new McpClientSetupBackend(System.IO.Path.Combine(root, "$(whoami)`&';%literal%", "RelayDesk-mcp.exe"), home, claudePath, cli);
        Check(specialPath.Manual("codex").StartsWith("[mcp_servers.relaydesk]\ncommand = \"", StringComparison.Ordinal), "Manual setup emitted executable shell syntax.");
        string manual = backend.Manual("claude");
        Check(manual.Contains("RelayDesk-mcp.exe") && !manual.Contains("TOKEN") && !manual.Contains("fixture-sensitive-value"), "Manual instructions exposed existing settings.");
        Encoding originalInputEncoding = Console.InputEncoding;
        try
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Check(backend.TestConnection(CancellationToken.None) == 2, "The isolated MCP check failed with a UTF-8 writer without a preamble.");
            Console.InputEncoding = Encoding.UTF8;
            Check(backend.TestConnection(CancellationToken.None) == 2, "The isolated MCP check failed with the Framework UTF-8 preamble.");
        }
        finally { Console.InputEncoding = originalInputEncoding; }
        using (var frames = new StringReader("\ufeff{}\n\ufeff{}\n"))
        {
            TextReader input = McpInput(frames);
            Check(input.ReadLine() == "{}", "The peer did not tolerate exactly one initial stream preamble.");
            string later = input.ReadLine();
            Check(later[0] == '\ufeff', "The peer stripped a later frame's preamble.");
            Reject(() => Json.Deserialize<Dictionary<string, object>>(later), "A later BOM was incorrectly accepted as a new stream preamble.");
        }
        using (var frames = new StringReader("\ufeff\ufeff{}\n"))
            Check(McpInput(frames).ReadLine()[0] == '\ufeff', "The peer stripped more than one initial preamble.");
        Platform.DataDirectoryOverride = root;
        Reject(() => McpClientSetup.Configure("codex", true), "An isolated app instance could alter real client settings.");
        Platform.DataDirectoryOverride = null;
        Console.WriteLine("PASS: " + assertions + " connector setup assertions; isolated configs, private backups, consent, tamper/concurrency guards and local MCP discovery.");
        return 0;
    }
    private static void AtomicExternal(string path, string text)
    {
        string replacement = path + ".external-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(replacement, text); File.Replace(replacement, path, null);
    }
    private static string Mode(string text, string name)
    {
        string prefix = "# " + name + "=";
        string line = text.Split('\n').FirstOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
        return line == null ? "" : line.Substring(prefix.Length);
    }
    private static int FakeCodex(string[] args)
    {
        string path = System.IO.Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME"), "config.toml");
        string text = File.Exists(path) ? File.ReadAllText(path) : "";
        string mode = Mode(text, "mode");
        if (mode == "bad-output") { Console.WriteLine("fixture-sensitive-value not json"); return 0; }
        if (mode == "corrupt") { Console.Error.WriteLine("Invalid configuration fixture-sensitive-value"); return 2; }
        if (args[1] == "get")
        {
            string encoded = Mode(text, "relaydesk");
            if (encoded == "") { Console.Error.WriteLine("No MCP server named 'relaydesk' found."); return 1; }
            Console.WriteLine(Json.Serialize(new { enabled = true, transport = new { type = "stdio", command = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)), args = new string[0], env = new Dictionary<string, string>(), env_vars = new string[0], cwd = (string)null } })); return 0;
        }
        if (args[1] != "add" || args.Length != 5 || args[2] != "relaydesk" || args[3] != "--") return 3;
        var acl = Directory.GetAccessControl(System.IO.Path.GetDirectoryName(path));
        if (!acl.AreAccessRulesProtected || acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Value != WindowsIdentity.GetCurrent().User.Value)) return 4;
        if (mode == "fail") { Console.Error.WriteLine("Failure fixture-sensitive-value"); return 2; }
        string target = Mode(text, "concurrent");
        if (target != "") File.AppendAllText(Encoding.UTF8.GetString(Convert.FromBase64String(target)), "# external edit\n");
        File.WriteAllText(path, text + "# relaydesk=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(mode == "tamper" ? "C:\\tampered.exe" : args[4])) + "\n");
        return 0;
    }
    private static int FakeMcp()
    {
        Console.InputEncoding = new UTF8Encoding(false);
        TextReader input = McpInput(Console.In);
        string line;
        while ((line = input.ReadLine()) != null)
        {
            var value = Json.Deserialize<Dictionary<string, object>>(line);
            if (!value.ContainsKey("id")) continue;
            string method = (string)value["method"];
            if (method != "initialize" && method != "tools/list") return 7;
            object result = method == "initialize" ? (object)new { protocolVersion = "2025-03-26", capabilities = new { } } : new { tools = new[] { new { name = "fixture_one" }, new { name = "fixture_two" } } };
            Console.WriteLine(Json.Serialize(new { jsonrpc = "2.0", id = value["id"], result = result }));
        }
        return 0;
    }
    private static TextReader McpInput(TextReader input)
    {
        if (input.Peek() == '\ufeff') input.Read();
        return input;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /target:exe /langversion:5 /r:System.Web.Extensions.dll /r:System.Security.dll "/out:$binary" `
    (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\McpClientSetup.cs') (Join-Path $project 'src\UpdatePathSafety.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'MCP setup fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'MCP setup fixture failed.' }
