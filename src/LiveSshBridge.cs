using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace RelayDesk
{
    internal static class LiveSshBridge
    {
        private const int ConnectTimeout = 1500;
        private const int IoTimeout = 2500;
        private const int CommandTimeout = 32000;
        private const int MaxRequest = 4096;
        private const int MaxResponse = 2097152;
        private const byte ResponseReceived = 1;
        private const int ListenerCount = 8;
        private static readonly object SharingLock = new object();
        private static SharedHub sharedHub;

        internal static IDisposable Share(string hostName, string target, Func<string, string> execute, Func<string> continueOutput,
            Func<string, Dictionary<string, object>, Dictionary<string, object>> control = null)
        {
            AppLock.EnsureAccess();
            if (execute == null)
                throw new ArgumentNullException("execute");
            if (continueOutput == null)
                throw new ArgumentNullException("continueOutput");
            lock (SharingLock)
            {
                SharedHub hub = GetHub();
                var session = new SharedSession(hub, hostName, target, execute, continueOutput, control);
                hub.Sessions.Add(session.Id, session);
                return session;
            }
        }

        internal static string GetSharedSessionId(IDisposable lease)
        {
            var session = lease as SharedSession;
            return session == null || session.Stopped ? null : session.Id;
        }

        internal static IDisposable ServeHosts(Func<Dictionary<string, object>> list, Func<string, Dictionary<string, object>> open)
        {
            if (list == null) throw new ArgumentNullException("list");
            if (open == null) throw new ArgumentNullException("open");
            lock (SharingLock)
            {
                SharedHub hub = GetHub();
                if (hub.Hosts != null) throw new InvalidOperationException("The RelayDesk host provider is already running.");
                var provider = new HostProvider(hub, list, open);
                hub.Hosts = provider;
                return provider;
            }
        }

        private static SharedHub GetHub()
        {
            string pipeName = PipeName();
            if (sharedHub != null && sharedHub.Name != pipeName)
                throw new InvalidOperationException("Stop sharing sessions in the other RelayDesk workspace before sharing here.");
            if (sharedHub == null) sharedHub = new SharedHub(pipeName);
            return sharedHub;
        }

        private static void StopIfUnused(SharedHub hub)
        {
            if (hub.Sessions.Count != 0 || hub.Hosts != null) return;
            if (sharedHub == hub) sharedHub = null;
            hub.Stop();
        }

        internal static Dictionary<string, object> Request(string operation, string sessionId, string command)
        {
            ValidateRequest(operation, sessionId, command);
            return SendRequest(operation, sessionId, command, null);
        }

        internal static Dictionary<string, object> RequestControl(string operation, string sessionId, Dictionary<string, object> arguments)
        {
            SessionProtocol.Validate(operation, sessionId, arguments);
            return SendRequest(operation, sessionId, null, arguments);
        }

        internal static Dictionary<string, object> RequestHosts(string operation, string hostId)
        {
            Dictionary<string, object> arguments = hostId == null ? null : new Dictionary<string, object> { { "hostId", hostId } };
            SessionProtocol.ValidateHost(operation, arguments);
            return SendRequest(operation, null, null, arguments);
        }

        internal static Dictionary<string, object> RequestAppLockStatus()
        {
            return SendRequest("app-lock-status", null, null, null);
        }

        private static Dictionary<string, object> SendRequest(string operation, string sessionId, string command, Dictionary<string, object> arguments)
        {
            using (var client = new NamedPipeClientStream(".", PipeName(),
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification, HandleInheritability.None))
            {
                try
                {
                    client.Connect(operation == "app-lock-status" ? 50 : ConnectTimeout);
                }
                catch (Exception connectionError)
                {
                    if (operation == "app-lock-status" && (connectionError is TimeoutException || connectionError is IOException || connectionError is UnauthorizedAccessException))
                    {
                        bool available = WaitNamedPipe(@"\\.\pipe\" + PipeName(), 1);
                        int pipeError = Marshal.GetLastWin32Error();
                        if (!available && (pipeError == 2 || pipeError == 3)) throw;
                        throw new InvalidOperationException("RelayDesk app-lock status could not be verified.");
                    }
                    if (!(connectionError is TimeoutException)) throw;
                    if (operation == "list")
                        return SessionList(null);
                    if (SessionProtocol.IsHostOperation(operation))
                        throw new InvalidOperationException("Open RelayDesk desktop to use approved hosts.");
                    throw new InvalidOperationException("The SSH session is no longer shared or is busy. Check RelayDesk before trying again.");
                }

                Dictionary<string, object> reply;
                try
                {
                    WriteFrame(client, new { operation, sessionId, command, arguments }, MaxRequest);
                    reply = ReadFrame(client, MaxResponse, operation == "list" || operation == "hosts" || operation == "app-lock-status" ? IoTimeout : CommandTimeout);
                }
                catch (Exception transportError)
                {
                    if (operation == "app-lock-status" && (transportError is IOException || transportError is TimeoutException))
                        throw new InvalidOperationException("RelayDesk app-lock status could not be verified.");
                    throw;
                }
                try
                {
                    AwaitWrite(client, new[] { ResponseReceived });
                }
                catch (IOException) { }
                catch (TimeoutException) { }

                string error = Field(reply, "error");
                if (error != null)
                    throw new InvalidOperationException(error);
                return reply;
            }
        }

        private sealed class SharedSession : IDisposable
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            private readonly SharedHub owner;
            private readonly string hostName;
            private readonly string target;
            private readonly Func<string, string> execute;
            private readonly Func<string> continueOutput;
            private readonly Func<string, Dictionary<string, object>, Dictionary<string, object>> control;
            internal volatile bool Stopped;
            internal int Busy;

            internal SharedSession(SharedHub owner, string hostName, string target, Func<string, string> execute, Func<string> continueOutput,
                Func<string, Dictionary<string, object>, Dictionary<string, object>> control)
            {
                this.owner = owner;
                this.hostName = hostName;
                this.target = target;
                this.execute = execute;
                this.continueOutput = continueOutput;
                this.control = control;
            }

            internal object Descriptor
            {
                get { return new { sessionId = Id, hostName, target }; }
            }

            internal string Execute(string operation, string command)
            {
                string access = AppLock.CaptureAccess();
                if (Interlocked.CompareExchange(ref Busy, 1, 0) != 0)
                    throw new InvalidOperationException("This SSH session already has a command in progress.");
                try
                {
                    if (Stopped)
                        throw new InvalidOperationException("This SSH session is no longer shared. List the active sessions again.");
                    string result = operation == "continue" ? continueOutput() : execute(command);
                    AppLock.EnsureAccess(access);
                    return result;
                }
                finally { Interlocked.Exchange(ref Busy, 0); }
            }

            internal Dictionary<string, object> Control(string operation, Dictionary<string, object> arguments)
            {
                string access = AppLock.CaptureAccess();
                if (Stopped) throw new InvalidOperationException("This SSH session is no longer shared.");
                if (control == null) throw new InvalidOperationException("This RelayDesk session does not support interactive controls. Reopen it in the updated app.");
                Dictionary<string, object> result = control(operation, arguments);
                AppLock.EnsureAccess(access);
                return result;
            }

            public void Dispose()
            {
                lock (SharingLock)
                {
                    if (Stopped)
                        return;
                    Stopped = true;
                    owner.Sessions.Remove(Id);
                    StopIfUnused(owner);
                }
            }
        }

        private sealed class HostProvider : IDisposable
        {
            private readonly SharedHub owner;
            private readonly Func<Dictionary<string, object>> list;
            private readonly Func<string, Dictionary<string, object>> open;
            private volatile bool stopped;

            internal HostProvider(SharedHub owner, Func<Dictionary<string, object>> list, Func<string, Dictionary<string, object>> open)
            {
                this.owner = owner;
                this.list = list;
                this.open = open;
            }

            internal Dictionary<string, object> Call(string operation, string hostId)
            {
                string access = AppLock.CaptureAccess();
                if (stopped) throw new InvalidOperationException("Open RelayDesk desktop to use approved hosts.");
                Dictionary<string, object> result = operation == "hosts" ? list() : open(hostId);
                AppLock.EnsureAccess(access);
                if (stopped) throw new InvalidOperationException("RelayDesk approved-host access was revoked.");
                if (operation != "hosts") return HostRecord(result, hostId);
                object records;
                if (result == null || !result.TryGetValue("hosts", out records) || !(records is IEnumerable) || records is string)
                    throw new InvalidOperationException("The RelayDesk approved-host list is unavailable.");
                var hosts = new List<object>();
                foreach (object record in (IEnumerable)records)
                    hosts.Add(HostRecord(record as Dictionary<string, object>, null));
                return new Dictionary<string, object> { { "hosts", hosts.ToArray() } };
            }

            public void Dispose()
            {
                lock (SharingLock)
                {
                    if (stopped) return;
                    stopped = true;
                    if (owner.Hosts == this) owner.Hosts = null;
                    StopIfUnused(owner);
                }
            }
        }

        private static Dictionary<string, object> HostRecord(Dictionary<string, object> record, string requestedId)
        {
            string id = record == null ? null : Field(record, "id");
            SessionProtocol.ValidateHost("open-host", new Dictionary<string, object> { { "hostId", id } });
            string name = Field(record, "name");
            string state = Field(record, "state");
            if ((requestedId != null && !String.Equals(id, requestedId, StringComparison.Ordinal)) || name == null || name.Length > 128 ||
                (state != "connecting" && state != "login_required" && state != "ready" && state != "paused" &&
                    state != "authentication_failed" && state != "unavailable"))
                throw new InvalidOperationException("The RelayDesk approved-host state is unavailable.");
            foreach (char character in name)
                if (Char.IsControl(character)) throw new InvalidOperationException("The RelayDesk approved-host label is invalid.");
            var result = new Dictionary<string, object> { { "id", id }, { "name", name }, { "state", state } };
            string sessionId = Field(record, "sessionId");
            if (sessionId != null)
            {
                Guid parsed;
                if (!Guid.TryParseExact(sessionId, "N", out parsed))
                    throw new InvalidOperationException("The RelayDesk approved-host session is unavailable.");
                result.Add("sessionId", sessionId);
            }
            return result;
        }

        private sealed class SharedHub
        {
            internal readonly string Name;
            internal readonly Dictionary<string, SharedSession> Sessions = new Dictionary<string, SharedSession>();
            internal HostProvider Hosts;
            private readonly List<NamedPipeServerStream> pipes = new List<NamedPipeServerStream>();
            private volatile bool stopped;

            internal SharedHub(string name)
            {
                Name = name;
                try
                {
                    for (int index = 0; index < ListenerCount; index++)
                        pipes.Add(OpenLocalPipe(name, index == 0));
                    foreach (NamedPipeServerStream connection in pipes)
                    {
                        NamedPipeServerStream pipe = connection;
                        var listener = new Thread(() => Serve(pipe)) { IsBackground = true, Name = "RelayDesk shared SSH" };
                        listener.Start();
                    }
                }
                catch
                {
                    Stop();
                    throw;
                }
            }

            private void Serve(NamedPipeServerStream pipe)
            {
                while (!stopped)
                {
                    try
                    {
                        pipe.WaitForConnection();
                        var request = ReadFrame(pipe, MaxRequest, IoTimeout);
                        var reply = Handle(request);
                        WriteFrame(pipe, reply, MaxResponse);
                        // Wait for the client to read the response before Disconnect discards unread data.
                        if (ReadExact(pipe, 1, Stopwatch.StartNew(), IoTimeout)[0] != ResponseReceived)
                            throw new IOException("Invalid RelayDesk reply acknowledgment.");
                    }
                    catch (IOException) { }
                    catch (TimeoutException)
                    {
                        try { if (!stopped) CancelIoEx(pipe.SafePipeHandle, IntPtr.Zero); }
                        catch (ObjectDisposedException) { }
                    }
                    catch (ObjectDisposedException) { return; }
                    finally
                    {
                        if (!stopped)
                        {
                            try { if (pipe.IsConnected) pipe.Disconnect(); }
                            catch (IOException) { }
                            catch (InvalidOperationException) { }
                        }
                    }
                }
            }

            private Dictionary<string, object> Handle(Dictionary<string, object> request)
            {
                string operation = Field(request, "operation");
                string sessionId = Field(request, "sessionId");
                string command = Field(request, "command");
                try
                {
                    object value;
                    var arguments = request.TryGetValue("arguments", out value) ? value as Dictionary<string, object> : null;
                    if (operation == "app-lock-status")
                    {
                        if (sessionId != null || command != null || value != null)
                            throw new InvalidOperationException("App-lock status accepts no arguments.");
                        return AppLock.GetLocalStatus();
                    }
                    string access = AppLock.CaptureAccess();
                    if (SessionProtocol.IsHostOperation(operation))
                    {
                        if (sessionId != null || command != null || (value != null && arguments == null))
                            throw new InvalidOperationException("Approved-host requests accept no terminal, target or credential arguments.");
                        string hostId = SessionProtocol.ValidateHost(operation, arguments);
                        HostProvider provider;
                        lock (SharingLock)
                        {
                            provider = stopped ? null : Hosts;
                            if (provider == null) throw new InvalidOperationException("Open RelayDesk desktop to use approved hosts.");
                        }
                        Dictionary<string, object> result = provider.Call(operation, hostId);
                        AppLock.EnsureAccess(access);
                        return result;
                    }
                    bool interactive = SessionProtocol.IsOperation(operation);
                    if (interactive) SessionProtocol.Validate(operation, sessionId, arguments);
                    else ValidateRequest(operation, sessionId, command);
                    SharedSession session;
                    lock (SharingLock)
                    {
                        if (operation == "list")
                        {
                            var sessions = new List<object>();
                            if (!stopped)
                                foreach (SharedSession shared in Sessions.Values)
                                    sessions.Add(shared.Descriptor);
                            AppLock.EnsureAccess(access);
                            return SessionList(sessions.ToArray());
                        }
                        if (stopped || !Sessions.TryGetValue(sessionId, out session))
                            throw new InvalidOperationException("This SSH session is no longer shared. List the active sessions again.");
                    }
                    Dictionary<string, object> reply = interactive ? session.Control(operation, arguments ?? new Dictionary<string, object>())
                        : new Dictionary<string, object> { { "output", session.Execute(operation, command) ?? "" } };
                    AppLock.EnsureAccess(access);
                    return reply;
                }
                catch (InvalidOperationException error) { return Failure(error.Message); }
                catch (TimeoutException error) { return Failure(error.Message); }
                catch (IOException) { return Failure("The SSH session disconnected. If the command was sent, its outcome is unknown."); }
            }

            internal void Stop()
            {
                stopped = true;
                foreach (NamedPipeServerStream pipe in pipes)
                    pipe.Dispose();
            }
        }

        private static Dictionary<string, object> SessionList(object[] sessions)
        {
            return new Dictionary<string, object> { { "sessions", sessions ?? new object[0] } };
        }

        private static Dictionary<string, object> Failure(string message)
        {
            return new Dictionary<string, object> { { "error", message } };
        }

        private static string Field(Dictionary<string, object> fields, string key)
        {
            object value;
            return fields.TryGetValue(key, out value) ? value as string : null;
        }

        private static void ValidateRequest(string operation, string sessionId, string command)
        {
            if (operation == "list" && sessionId == null && command == null)
                return;
            Guid parsed;
            if ((operation != "run" && operation != "continue") || !Guid.TryParseExact(sessionId, "N", out parsed))
                throw new InvalidOperationException("Use a session ID from list_shared_ssh_sessions.");
            if (operation == "continue")
            {
                if (command != null)
                    throw new InvalidOperationException("Pager continuation accepts only a shared session ID.");
                return;
            }
            if (String.IsNullOrWhiteSpace(command) || command.Length > 512)
                throw new InvalidOperationException("Enter a single command up to 512 characters.");
            foreach (char character in command)
            {
                if (character < ' ' || character > '~')
                    throw new InvalidOperationException("The command must be a single line of printable ASCII.");
            }
        }

        private static string PipeName()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            using (var sha = SHA256.Create())
            {
                string dataDirectory = Path.GetFullPath(Platform.DataDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
                var key = Encoding.UTF8.GetBytes(identity.User.Value + "\n" + dataDirectory);
                string prefix = AppContainerSid(identity.Token) == null ? "" : @"LOCAL\";
                return prefix + "RelayDesk.LiveSsh." + BitConverter.ToString(sha.ComputeHash(key)).Replace("-", "");
            }
        }

        private static NamedPipeServerStream OpenLocalPipe(string name, bool first)
        {
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            using (var identity = WindowsIdentity.GetCurrent())
            {
                security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
                SecurityIdentifier appContainer = AppContainerSid(identity.Token);
                if (appContainer != null)
                    security.AddAccessRule(new PipeAccessRule(appContainer, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            }

            var descriptor = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
            SafePipeHandle handle = null;
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                    SecurityDescriptor = descriptor.AddrOfPinnedObject(),
                    InheritHandle = false
                };
                const uint duplex = 0x3;
                const uint overlapped = 0x40000000;
                const uint firstInstance = 0x00080000;
                const uint rejectRemoteClients = 0x8;
                handle = CreateNamedPipe(@"\\.\pipe\" + name, duplex | overlapped | (first ? firstInstance : 0),
                    rejectRemoteClients, ListenerCount, 16384, 4096, IoTimeout, ref attributes);
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "RelayDesk could not open the local SSH sharing pipe.");
                var pipe = new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
                handle = null;
                return pipe;
            }
            finally
            {
                descriptor.Free();
                if (handle != null)
                    handle.Dispose();
            }
        }

        private static Dictionary<string, object> ReadFrame(Stream stream, int maxLength, int timeout)
        {
            var clock = Stopwatch.StartNew();
            int length = BitConverter.ToInt32(ReadExact(stream, sizeof(int), clock, timeout), 0);
            if (length <= 0 || length > maxLength)
                throw new IOException("Invalid RelayDesk SSH sharing message length.");
            try
            {
                string json = new UTF8Encoding(false, true).GetString(ReadExact(stream, length, clock, timeout));
                var result = Serializer().Deserialize<Dictionary<string, object>>(json);
                if (result == null)
                    throw new IOException("Invalid RelayDesk SSH sharing message.");
                return result;
            }
            catch (ArgumentException) { throw new IOException("Invalid RelayDesk SSH sharing message."); }
            catch (InvalidOperationException) { throw new IOException("Invalid RelayDesk SSH sharing message."); }
        }

        private static byte[] ReadExact(Stream stream, int size, Stopwatch clock, int timeout)
        {
            var buffer = new byte[size];
            int offset = 0;
            while (offset < size)
            {
                int remaining = Math.Max(0, timeout - (int)clock.ElapsedMilliseconds);
                var reading = stream.ReadAsync(buffer, offset, size - offset);
                AwaitTask(reading, remaining);
                int count = reading.GetAwaiter().GetResult();
                if (count == 0)
                    throw new IOException("The RelayDesk SSH sharing connection closed.");
                offset += count;
            }
            return buffer;
        }

        private static void AwaitTask(Task task, int milliseconds)
        {
            if (!task.IsCompleted && Task.WhenAny(task, Task.Delay(milliseconds)).GetAwaiter().GetResult() != task)
                throw new TimeoutException("The RelayDesk sharing request timed out. If a command was sent, its outcome is unknown.");
            task.GetAwaiter().GetResult();
        }

        private static void WriteFrame(Stream stream, object value, int maxLength)
        {
            byte[] payload = Encoding.UTF8.GetBytes(Serializer().Serialize(value));
            if (payload.Length > maxLength)
                throw new IOException("The RelayDesk SSH sharing message exceeds its limit.");
            var frame = new byte[sizeof(int) + payload.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(payload.Length), 0, frame, 0, sizeof(int));
            Buffer.BlockCopy(payload, 0, frame, sizeof(int), payload.Length);
            AwaitWrite(stream, frame);
        }

        private static void AwaitWrite(Stream stream, byte[] bytes)
        {
            AwaitTask(stream.WriteAsync(bytes, 0, bytes.Length), IoTimeout);
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxResponse, RecursionLimit = 8 };
        }

        private static SecurityIdentifier AppContainerSid(IntPtr token)
        {
            const int tokenAppContainerSid = 31;
            int size;
            GetTokenInformation(token, tokenAppContainerSid, IntPtr.Zero, 0, out size);
            if (size < IntPtr.Size)
                return null;
            IntPtr info = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, tokenAppContainerSid, info, size, out size))
                    return null;
                IntPtr sid = Marshal.ReadIntPtr(info);
                return sid == IntPtr.Zero ? null : new SecurityIdentifier(sid);
            }
            finally { Marshal.FreeHGlobal(info); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            internal int Length;
            internal IntPtr SecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)] internal bool InheritHandle;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode,
            uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SecurityAttributes attributes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CancelIoEx(SafePipeHandle handle, IntPtr overlapped);

        [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WaitNamedPipe(string name, uint timeout);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(IntPtr token, int informationClass,
            IntPtr information, int informationLength, out int returnLength);
    }
}
