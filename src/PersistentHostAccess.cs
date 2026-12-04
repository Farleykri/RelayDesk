using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Threading;

namespace RelayDesk
{
    internal sealed class PersistentHostAccess : IDisposable
    {
        private static readonly object PauseLock = new object();
        private static readonly HashSet<string> PausedInProcess = new HashSet<string>(StringComparer.Ordinal);
        private static readonly string[] States = { "connecting", "login_required", "ready", "paused", "authentication_failed", "unavailable" };
        private readonly Dispatcher dispatcher;
        private readonly string directory;
        private readonly Func<HostProfile, LiveSshWindow> openOrReuse;
        private readonly Func<string, LiveSshWindow> findSession;
        private readonly Dictionary<string, LiveSshWindow> knownSessions = new Dictionary<string, LiveSshWindow>(StringComparer.Ordinal);
        private readonly IDisposable service;
        private volatile bool disposed;

        internal PersistentHostAccess(Func<HostProfile, LiveSshWindow> openOrReuse, Func<string, LiveSshWindow> findSession = null)
        {
            if (openOrReuse == null) throw new ArgumentNullException("openOrReuse");
            dispatcher = Dispatcher.CurrentDispatcher;
            directory = StoreDirectory();
            this.openOrReuse = openOrReuse;
            this.findSession = findSession;
            service = LiveSshBridge.ServeHosts(ListHosts, OpenHost);
        }

        internal static bool IsAllowed(HostProfile profile)
        {
            return !AppLock.IsLocked && HasGrant(profile) && !profile.PersistentMcpPaused && !IsPausedInProcess(profile.Id);
        }

        private static bool HasGrant(HostProfile profile)
        {
            if (profile == null || !profile.PersistentMcpAccess || !String.IsNullOrWhiteSpace(profile.PuttySession)) return false;
            string mode = profile.AgentCommandMode ?? "full";
            return mode == "full" || mode == "approve" || mode == "diagnostics";
        }

        internal static void SetPaused(string hostId, bool paused)
        {
            ValidateId(hostId);
            string key = PauseKey(hostId);
            if (paused) lock (PauseLock) PausedInProcess.Add(key);
            using (var mutex = new Mutex(false, @"Local\RelayDesk.ProfileStore"))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("RelayDesk could not save the persistent-access pause while another host update was in progress.");
                try
                {
                    List<HostProfile> profiles = Platform.LoadProfiles();
                    HostProfile profile = profiles.FirstOrDefault(item => String.Equals(item.Id, hostId, StringComparison.Ordinal));
                    if (profile == null) throw new InvalidOperationException("This host is no longer saved. Persistent access remains stopped.");
                    profile.PersistentMcpPaused = paused;
                    Platform.SaveProfiles(profiles);
                    lock (PauseLock) PausedInProcess.Remove(key);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private Dictionary<string, object> ListHosts()
        {
            return OnUi(delegate
            {
                AppLock.EnsureAccess();
                var result = new List<object>();
                foreach (HostProfile profile in Platform.LoadProfiles().Where(HasGrant).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsAllowed(profile)) result.Add(Descriptor(profile, "paused", null));
                    else result.Add(Describe(profile, Find(profile.Id)));
                }
                return new Dictionary<string, object> { { "hosts", result.ToArray() } };
            });
        }

        private Dictionary<string, object> OpenHost(string hostId)
        {
            ValidateId(hostId);
            return OnUi(delegate
            {
                AppLock.EnsureAccess();
                HostProfile profile = AuthorizedProfile(hostId);
                if (!IsAllowed(profile)) return Descriptor(profile, "paused", null);
                LiveSshWindow terminal = openOrReuse(Platform.CopyProfile(profile));
                if (terminal == null || terminal.IsClosed || !String.Equals(terminal.ProfileId, hostId, StringComparison.Ordinal))
                    throw new InvalidOperationException("RelayDesk could not open the approved host's visible terminal.");
                knownSessions[hostId] = terminal;
                profile = AuthorizedProfile(hostId);
                if (!IsAllowed(profile)) return Descriptor(profile, "paused", null);
                terminal.RequestPersistentAccess();
                profile = AuthorizedProfile(hostId);
                if (!IsAllowed(profile)) return Descriptor(profile, "paused", null);
                return Describe(profile, terminal);
            });
        }

        private HostProfile AuthorizedProfile(string hostId)
        {
            HostProfile profile = Platform.LoadProfiles().FirstOrDefault(item => String.Equals(item.Id, hostId, StringComparison.Ordinal));
            if (!HasGrant(profile)) throw new InvalidOperationException("This saved host is not approved for persistent MCP access.");
            return profile;
        }

        private LiveSshWindow Find(string hostId)
        {
            LiveSshWindow terminal;
            if (findSession != null) terminal = findSession(hostId);
            else knownSessions.TryGetValue(hostId, out terminal);
            return terminal == null || terminal.IsClosed || !String.Equals(terminal.ProfileId, hostId, StringComparison.Ordinal) ? null : terminal;
        }

        private static Dictionary<string, object> Describe(HostProfile profile, LiveSshWindow terminal)
        {
            if (terminal == null || terminal.IsClosed) return Descriptor(profile, "unavailable", null);
            Dictionary<string, object> state = terminal.GetPersistentAccessState();
            object value;
            string status = state != null && state.TryGetValue("state", out value) ? value as string : null;
            if (!States.Contains(status)) status = "unavailable";
            string sessionId = null;
            if (status == "ready" && terminal.IsShared)
            {
                Guid parsed;
                string candidate = terminal.SharedSessionId;
                if (Guid.TryParseExact(candidate, "N", out parsed)) sessionId = candidate;
                else status = "unavailable";
            }
            else if (status == "ready") status = "unavailable";
            return Descriptor(profile, status, sessionId);
        }

        private static Dictionary<string, object> Descriptor(HostProfile profile, string state, string sessionId)
        {
            string name = new string((profile.Name ?? "").Where(character => !Char.IsControl(character) && CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.Format).Take(128).ToArray());
            return new Dictionary<string, object> { { "id", profile.Id }, { "name", String.IsNullOrWhiteSpace(name) ? "Unnamed host" : name }, { "state", state }, { "sessionId", sessionId } };
        }

        private Dictionary<string, object> OnUi(Func<Dictionary<string, object>> operation)
        {
            string access = AppLock.CaptureAccess();
            if (disposed || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                throw new InvalidOperationException("Open RelayDesk desktop to use approved hosts.");
            EnsureStore();
            if (dispatcher.CheckAccess())
            {
                Dictionary<string, object> result = operation();
                AppLock.EnsureAccess(access);
                return result;
            }
            var age = Stopwatch.StartNew();
            try
            {
                return (Dictionary<string, object>)dispatcher.Invoke(new Func<Dictionary<string, object>>(delegate
                {
                    if (disposed || age.ElapsedMilliseconds >= 3000) throw new InvalidOperationException("The host-access request expired before RelayDesk processed it.");
                    EnsureStore();
                    AppLock.EnsureAccess(access);
                    Dictionary<string, object> result = operation();
                    AppLock.EnsureAccess(access);
                    return result;
                }), DispatcherPriority.Background, CancellationToken.None, TimeSpan.FromSeconds(3));
            }
            catch (TimeoutException) { throw new InvalidOperationException("RelayDesk did not process the host-access request in time. Inspect the desktop before retrying."); }
            catch (OperationCanceledException) { throw new InvalidOperationException("RelayDesk canceled the host-access request before it completed."); }
        }

        private void EnsureStore()
        {
            if (!String.Equals(directory, StoreDirectory(), StringComparison.Ordinal))
                throw new InvalidOperationException("The approved-host service belongs to another RelayDesk workspace.");
        }

        private static string StoreDirectory()
        {
            return Path.GetFullPath(Platform.DataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        }

        private static string PauseKey(string hostId) { return StoreDirectory() + "\n" + hostId; }
        private static bool IsPausedInProcess(string hostId) { lock (PauseLock) return PausedInProcess.Contains(PauseKey(hostId)); }
        private static void ValidateId(string hostId)
        {
            if (String.IsNullOrWhiteSpace(hostId) || hostId.Length > 128 || hostId.Any(Char.IsControl))
                throw new InvalidOperationException("Use a saved host ID returned by RelayDesk's approved-host list.");
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            service.Dispose();
        }
    }
}
