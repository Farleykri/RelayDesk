using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RelayDesk
{
    internal static class SessionProtocol
    {
        private static readonly Dictionary<string, string> Operations = new Dictionary<string, string>
        {
            { "get_shared_ssh_state", "inspect" }, { "read_shared_ssh_output", "read" },
            { "start_shared_ssh_command", "start" }, { "get_shared_ssh_command", "request" },
            { "send_shared_ssh_key", "key" }, { "send_shared_ssh_text", "text" },
            { "cancel_shared_ssh_command", "cancel" }
        };

        internal static readonly Dictionary<string, string> Keys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Space", " " }, { "Enter", "\r" }, { "Escape", "\u001b" }, { "Tab", "\t" },
            { "Up", "\u001b[A" }, { "Down", "\u001b[B" }, { "Right", "\u001b[C" }, { "Left", "\u001b[D" },
            { "Home", "\u001b[H" }, { "End", "\u001b[F" }, { "Delete", "\u001b[3~" },
            { "Backspace", "\u007f" }, { "PageUp", "\u001b[5~" }, { "PageDown", "\u001b[6~" },
            { "CtrlC", "\u0003" }, { "CtrlD", "\u0004" }, { "CtrlZ", "\u001a" }, { "QuitPager", "q" }
        };

        internal static bool TryOperation(string name, out string operation) { return Operations.TryGetValue(name, out operation); }
        internal static bool IsOperation(string operation) { return Operations.ContainsValue(operation); }
        internal static bool TryHostOperation(string name, out string operation)
        {
            operation = name == "list_mcp_hosts" ? "hosts" : name == "open_mcp_host" ? "open-host" : null;
            return operation != null;
        }
        internal static bool IsHostOperation(string operation) { return operation == "hosts" || operation == "open-host"; }

        internal static object[] ToolDefinitions()
        {
            return new[]
            {
                HostTool("list_mcp_hosts", "List saved hosts authorized for MCP access in RelayDesk settings, with their current connection state. Requires the RelayDesk desktop app. Opens no connection and exposes no credentials.", false),
                HostTool("open_mcp_host", "Open or reuse one host authorized for MCP access in RelayDesk settings. Use only a hostId from list_mcp_hosts. Returns connecting, login_required, ready or another connection state and an available sessionId. Authentication stays local; never send credentials. Requires the RelayDesk desktop app.", true),
                Tool("get_shared_ssh_state", "Inspect the current screen, prompt, access policy and active command on an authorized SSH terminal. Sends no input.", null, null, true),
                Tool("read_shared_ssh_output", "Read newly received terminal output after a character cursor, together with the current rendered screen. ANSI output may contain terminal control sequences. Reports when bounded history was truncated.",
                    new Dictionary<string, object> { { "cursor", new { type = "integer", minimum = 0 } }, { "maxCharacters", new { type = "integer", minimum = 256, maximum = 65536 } } }, null, true),
                Tool("start_shared_ssh_command", "Start one command on an authorized SSH terminal and return its requestId immediately. Poll get_shared_ssh_command and read_shared_ssh_output; never repeat a command just because it is still running. Host policy may require local approval.",
                    new Dictionary<string, object> { { "command", new { type = "string", minLength = 1, maxLength = 512 } } }, new[] { "command" }, false),
                Tool("get_shared_ssh_command", "Read the captured output and state of a previously started command on the same shared terminal. States include running, paging, confirmation, complete, canceled and error.",
                    new Dictionary<string, object> { { "requestId", new { type = "string", minLength = 32, maxLength = 32 } } }, new[] { "requestId" }, true),
                Tool("send_shared_ssh_key", "Send one named key to an authorized terminal. May change the remote device. Inspect the screen first; Enter can execute pending input. QuitPager is allowed only at a recognized pager. Password prompts cannot be controlled by the agent.",
                    new Dictionary<string, object> { { "key", new Dictionary<string, object> { { "type", "string" }, { "enum", Keys.Keys.ToArray() } } } }, new[] { "key" }, false),
                Tool("send_shared_ssh_text", "Type printable text into an authorized terminal, optionally followed by Enter. May execute commands or confirmations; inspect the screen and honor the host's local approval policy. Never supply passwords or authentication codes.",
                    new Dictionary<string, object> { { "text", new { type = "string", minLength = 1, maxLength = 1024 } }, { "submit", new { type = "boolean" } } }, new[] { "text" }, false),
                Tool("cancel_shared_ssh_command", "Send Ctrl+C to the authorized terminal and stop the current agent capture. Cancellation does not undo changes already made. Inspect the screen to determine the remote outcome.", null, null, false)
            };
        }

        private static object Tool(string name, string description, Dictionary<string, object> extra, string[] required, bool readOnly)
        {
            var properties = new Dictionary<string, object> { { "sessionId", new { type = "string", minLength = 32, maxLength = 32, description = "ID from open_mcp_host or list_shared_ssh_sessions." } } };
            if (extra != null) foreach (var field in extra) properties.Add(field.Key, field.Value);
            return new
            {
                name, description,
                inputSchema = new { type = "object", properties, required = new[] { "sessionId" }.Concat(required ?? new string[0]).ToArray(), additionalProperties = false },
                annotations = new { readOnlyHint = readOnly, destructiveHint = !readOnly, idempotentHint = readOnly, openWorldHint = true }
            };
        }

        private static object HostTool(string name, string description, bool open)
        {
            var properties = new Dictionary<string, object>();
            if (open) properties.Add("hostId", new { type = "string", minLength = 1, maxLength = 128, description = "Exact ID from list_mcp_hosts." });
            return new
            {
                name, description,
                inputSchema = new { type = "object", properties, required = open ? new[] { "hostId" } : new string[0], additionalProperties = false },
                annotations = new { readOnlyHint = !open, destructiveHint = false, idempotentHint = true, openWorldHint = open }
            };
        }

        internal static string ValidateHost(string operation, Dictionary<string, object> fields)
        {
            if (!IsHostOperation(operation)) throw new InvalidOperationException("Unknown approved-host operation.");
            if (operation == "hosts")
            {
                if (fields != null && fields.Count != 0) throw new InvalidOperationException("list_mcp_hosts accepts no arguments.");
                return null;
            }
            string hostId = GetString(fields, "hostId");
            if (fields == null || fields.Count != 1 || String.IsNullOrWhiteSpace(hostId) || hostId.Length > 128 ||
                hostId != hostId.Trim() || hostId.Any(character => character < ' ' || character > '~'))
                throw new InvalidOperationException("Provide only the exact hostId from list_mcp_hosts.");
            return hostId;
        }

        internal static void Validate(string operation, string sessionId, Dictionary<string, object> fields)
        {
            Guid parsed;
            if (!IsOperation(operation) || !Guid.TryParseExact(sessionId, "N", out parsed))
                throw new InvalidOperationException("Use an active sessionId from list_shared_ssh_sessions.");
            fields = fields ?? new Dictionary<string, object>();
            string[] allowed = operation == "start" ? new[] { "command" } : operation == "request" ? new[] { "requestId" }
                : operation == "read" ? new[] { "cursor", "maxCharacters" } : operation == "key" ? new[] { "key" }
                : operation == "text" ? new[] { "text", "submit" } : new string[0];
            if (fields.Keys.Any(key => !allowed.Contains(key)))
                throw new InvalidOperationException("Unexpected shared-terminal argument.");
            if (operation == "start") ValidateText(GetString(fields, "command"), 512, false);
            if (operation == "text")
            {
                ValidateText(GetString(fields, "text"), 1024, true);
                if (fields.ContainsKey("submit") && !(fields["submit"] is bool))
                    throw new InvalidOperationException("submit must be a Boolean.");
            }
            if (operation == "request" && !Guid.TryParseExact(GetString(fields, "requestId"), "N", out parsed))
                throw new InvalidOperationException("Provide the requestId returned by start_shared_ssh_command.");
            if (operation == "key" && !Keys.ContainsKey(GetString(fields, "key") ?? ""))
                throw new InvalidOperationException("Choose a supported named terminal key.");
            if (operation == "read")
            {
                Number(fields, "cursor", 0, Int64.MaxValue, 0);
                Number(fields, "maxCharacters", 256, 65536, 16384);
            }
        }

        private static void ValidateText(string value, int limit, bool spaces)
        {
            if (String.IsNullOrEmpty(value) || value.Length > limit || (!spaces && (String.IsNullOrWhiteSpace(value) || value != value.Trim())) || value.Any(character => character < ' ' || character > '~'))
                throw new InvalidOperationException("Provide one printable ASCII line within the tool's length limit.");
        }

        internal static string GetString(Dictionary<string, object> fields, string key)
        {
            object value;
            return fields != null && fields.TryGetValue(key, out value) ? value as string : null;
        }

        internal static long Number(Dictionary<string, object> fields, string key, long minimum, long maximum, long fallback)
        {
            object value;
            if (fields == null || !fields.TryGetValue(key, out value)) return fallback;
            if (!(value is int) && !(value is long) && !(value is decimal))
                throw new InvalidOperationException(key + " must be an integer.");
            decimal number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            if (number != Decimal.Truncate(number) || number < minimum || number > maximum)
                throw new InvalidOperationException(key + " is outside its allowed range.");
            return (long)number;
        }
    }
}
