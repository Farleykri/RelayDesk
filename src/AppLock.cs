using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace RelayDesk
{
    internal sealed class AppLockSettings
    {
        internal bool Enabled { get; set; }
        internal bool HelloEnabled { get; set; }
        internal int IdleMinutes { get; set; }
        internal bool DisconnectOnLock { get; set; }
        internal string Error { get; set; }
    }

    internal static class AppLock
    {
        private sealed class Record
        {
            public int Schema { get; set; }
            public bool Enabled { get; set; }
            public bool HelloEnabled { get; set; }
            public int IdleMinutes { get; set; }
            public bool DisconnectOnLock { get; set; }
            public int Iterations { get; set; }
            public string Salt { get; set; }
            public string Verifier { get; set; }
            public int Failures { get; set; }
            public long RetryAfterUtcTicks { get; set; }
        }

        private sealed class Snapshot
        {
            internal Record Value;
            internal string Hash;
            internal string Error;
        }

        private const int WorkFactor = 600000;
        private const string DisabledEpoch = "disabled";
        private const string LockedMessage = "RelayDesk is locked. Unlock it locally in the desktop app.";
        private const string InvalidMessage = "App lock settings could not be verified. Restore valid settings before accessing RelayDesk.";
        private static readonly object Gate = new object();
        private static bool desktopOwner;
        private static string ownerDirectory;
        private static string ownerHash;
        private static bool locked = true;
        private static string epoch = Guid.NewGuid().ToString("N");
        private static bool externalChange;

        internal static Func<Dictionary<string, object>> RemoteStateProvider { get; set; }
        internal static event EventHandler Changed;

        private static string StoreDirectory { get { return Path.GetFullPath(Platform.DataDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); } }
        private static string RecordPath { get { return Path.Combine(StoreDirectory, "app-lock.json"); } }
        private static bool OwnsStore { get { return desktopOwner && String.Equals(ownerDirectory, StoreDirectory, StringComparison.OrdinalIgnoreCase); } }
        private static byte[] Entropy { get { return Encoding.UTF8.GetBytes("RelayDesk.AppLock.v1\n" + StoreDirectory.ToUpperInvariant()); } }

        internal static AppLockSettings GetSettings()
        {
            lock (Gate)
            {
                Snapshot saved = Inspect();
                return new AppLockSettings
                {
                    Enabled = saved.Error != null || saved.Value.Enabled,
                    HelloEnabled = saved.Error == null && saved.Value.HelloEnabled,
                    IdleMinutes = saved.Error == null ? saved.Value.IdleMinutes : 5,
                    DisconnectOnLock = saved.Error == null && saved.Value.DisconnectOnLock,
                    Error = saved.Error
                };
            }
        }

        internal static bool IsEnabled { get { return GetSettings().Enabled; } }
        internal static bool IsLocked
        {
            get
            {
                try { CaptureAccess(); return false; }
                catch (InvalidOperationException) { return true; }
            }
        }

        internal static void InitializeDesktop()
        {
            lock (Gate)
            {
                if (OwnsStore) return;
                Snapshot saved = Read();
                ownerDirectory = StoreDirectory;
                desktopOwner = true;
                ownerHash = saved.Hash;
                externalChange = false;
                locked = saved.Error != null || saved.Value.Enabled;
                epoch = Guid.NewGuid().ToString("N");
            }
        }

        internal static void DisposeDesktop()
        {
            lock (Gate)
            {
                locked = true;
                epoch = Guid.NewGuid().ToString("N");
                desktopOwner = false;
                ownerDirectory = null;
                ownerHash = null;
                externalChange = false;
            }
        }

        internal static Dictionary<string, object> GetLocalStatus()
        {
            lock (Gate)
            {
                Snapshot saved = Inspect();
                bool enabled = saved.Error != null || saved.Value.Enabled;
                return new Dictionary<string, object>
                {
                    { "enabled", enabled },
                    { "locked", enabled && (!OwnsStore || locked || saved.Error != null) },
                    { "epoch", enabled ? epoch : DisabledEpoch }
                };
            }
        }

        internal static string CaptureAccess()
        {
            Func<Dictionary<string, object>> provider;
            bool locallyEnabled;
            lock (Gate)
            {
                Snapshot saved = Inspect();
                if (saved.Error != null) throw new InvalidOperationException(LockedMessage);
                locallyEnabled = saved.Value.Enabled;
                if (OwnsStore)
                {
                    if (!locallyEnabled) return DisabledEpoch;
                    if (locked) throw new InvalidOperationException(LockedMessage);
                    return epoch;
                }
                provider = RemoteStateProvider;
            }
            if (provider == null)
            {
                if (!locallyEnabled) return DisabledEpoch;
                throw new InvalidOperationException(LockedMessage);
            }
            Dictionary<string, object> state;
            try { state = provider(); }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is TimeoutException) && !(error is UnauthorizedAccessException) && !(error is InvalidOperationException)) throw;
                if (!locallyEnabled && !(error is InvalidOperationException)) return DisabledEpoch;
                throw new InvalidOperationException(LockedMessage);
            }
            object enabled, isLocked, token;
            Guid parsed;
            if (state == null || !state.TryGetValue("enabled", out enabled) || !(enabled is bool) ||
                !state.TryGetValue("locked", out isLocked) || !(isLocked is bool) || (bool)isLocked ||
                !state.TryGetValue("epoch", out token) || !(token is string))
                throw new InvalidOperationException(LockedMessage);
            if (!(bool)enabled)
            {
                if (locallyEnabled || !String.Equals((string)token, DisabledEpoch, StringComparison.Ordinal)) throw new InvalidOperationException(LockedMessage);
                return DisabledEpoch;
            }
            if (!Guid.TryParseExact((string)token, "N", out parsed)) throw new InvalidOperationException(LockedMessage);
            return (string)token;
        }

        internal static void EnsureAccess() { CaptureAccess(); }
        internal static void EnsureAccess(string capturedEpoch)
        {
            if (String.IsNullOrEmpty(capturedEpoch) || !String.Equals(CaptureAccess(), capturedEpoch, StringComparison.Ordinal))
                throw new InvalidOperationException("RelayDesk access changed. Unlock it locally and start a new request.");
        }

        internal static void Lock()
        {
            lock (Gate)
            {
                if (!OwnsStore) return;
                locked = true;
                epoch = Guid.NewGuid().ToString("N");
            }
            Notify();
        }

        internal static string BeginUnlock()
        {
            lock (Gate)
            {
                Snapshot saved = RequireOwner(false);
                if (!saved.Value.Enabled) throw new InvalidOperationException("App lock is not enabled.");
                return epoch;
            }
        }

        internal static bool TryUnlockWithPassword(string password, string challenge, out string error)
        {
            error = LockedMessage;
            Snapshot saved;
            string directory;
            lock (Gate)
            {
                try { saved = RequireOwner(false); }
                catch (InvalidOperationException problem) { error = problem.Message; return false; }
                if (!saved.Value.Enabled || !String.Equals(challenge, epoch, StringComparison.Ordinal)) return false;
                if (RetryBlocked(saved.Value, out error)) return false;
                directory = ownerDirectory;
            }
            bool verified = Verify(password, saved.Value);
            lock (Gate)
            {
                if (!Unchanged(directory, challenge, saved.Hash)) { error = LockedMessage; return false; }
                if (!verified)
                {
                    SaveFailure(saved.Value, saved.Hash);
                    error = "The master password was not accepted. Wait briefly before trying again.";
                    return false;
                }
                saved.Value.Failures = 0;
                saved.Value.RetryAfterUtcTicks = 0;
                Write(saved.Value, saved.Hash);
                locked = false;
                epoch = Guid.NewGuid().ToString("N");
            }
            error = null;
            Notify();
            return true;
        }

        internal static async Task<bool> TryUnlockWithHelloAsync(IntPtr window, string challenge)
        {
            string directory, hash;
            lock (Gate)
            {
                Snapshot saved;
                try { saved = RequireOwner(false); }
                catch (InvalidOperationException) { return false; }
                if (!saved.Value.Enabled || !saved.Value.HelloEnabled || !String.Equals(challenge, epoch, StringComparison.Ordinal)) return false;
                directory = ownerDirectory;
                hash = saved.Hash;
            }
            if (!await WindowsHello.VerifyAsync(window)) return false;
            lock (Gate)
            {
                if (!Unchanged(directory, challenge, hash)) return false;
                locked = false;
                epoch = Guid.NewGuid().ToString("N");
            }
            Notify();
            return true;
        }

        internal static void Configure(string currentPassword, string newPassword, bool helloEnabled, int idleMinutes, bool disconnectOnLock)
        {
            if (idleMinutes < 0 || idleMinutes > 240) throw new ArgumentException("Choose an idle timeout from 0 to 240 minutes; 0 disables idle locking.");
            Snapshot saved;
            string challenge, directory;
            lock (Gate)
            {
                saved = RequireOwner(true);
                challenge = epoch;
                directory = ownerDirectory;
                string error;
                if (saved.Value.Enabled && RetryBlocked(saved.Value, out error)) throw new InvalidOperationException(error);
            }
            bool accepted = !saved.Value.Enabled || Verify(currentPassword, saved.Value);
            Record next = Copy(saved.Value);
            if (accepted)
            {
                if (!saved.Value.Enabled || !String.IsNullOrEmpty(newPassword))
                {
                    if (String.IsNullOrEmpty(newPassword) || newPassword.Length < 12 || newPassword.Length > 256)
                        throw new ArgumentException("Choose a master password between 12 and 256 characters.");
                    byte[] salt = new byte[32];
                    using (RandomNumberGenerator random = RandomNumberGenerator.Create()) random.GetBytes(salt);
                    next.Iterations = WorkFactor;
                    next.Salt = Convert.ToBase64String(salt);
                    byte[] verifier = Derive(newPassword, salt, WorkFactor);
                    try { next.Verifier = Convert.ToBase64String(verifier); }
                    finally { Array.Clear(verifier, 0, verifier.Length); Array.Clear(salt, 0, salt.Length); }
                }
                next.Enabled = true;
                next.HelloEnabled = helloEnabled;
                next.IdleMinutes = idleMinutes;
                next.DisconnectOnLock = disconnectOnLock;
                next.Failures = 0;
                next.RetryAfterUtcTicks = 0;
            }
            lock (Gate)
            {
                if (!Unchanged(directory, challenge, saved.Hash)) throw new InvalidOperationException("RelayDesk locked or its settings changed before saving. Try again after unlocking.");
                if (!accepted)
                {
                    SaveFailure(saved.Value, saved.Hash);
                    throw new InvalidOperationException("The current master password was not accepted.");
                }
                Write(next, saved.Hash);
                locked = false;
                epoch = Guid.NewGuid().ToString("N");
            }
            Notify();
        }

        internal static void Disable(string currentPassword)
        {
            Snapshot saved;
            string challenge, directory;
            lock (Gate)
            {
                saved = RequireOwner(true);
                if (!saved.Value.Enabled) return;
                string error;
                if (RetryBlocked(saved.Value, out error)) throw new InvalidOperationException(error);
                challenge = epoch;
                directory = ownerDirectory;
            }
            bool accepted = Verify(currentPassword, saved.Value);
            lock (Gate)
            {
                if (!Unchanged(directory, challenge, saved.Hash)) throw new InvalidOperationException("RelayDesk locked or its settings changed before saving. Try again after unlocking.");
                if (!accepted)
                {
                    SaveFailure(saved.Value, saved.Hash);
                    throw new InvalidOperationException("The current master password was not accepted.");
                }
                Write(new Record { Schema = 1, IdleMinutes = 5 }, saved.Hash);
                locked = false;
                epoch = Guid.NewGuid().ToString("N");
            }
            Notify();
        }

        private static Snapshot RequireOwner(bool requireUnlocked)
        {
            if (!OwnsStore) throw new InvalidOperationException("Unlock and configure app lock locally in RelayDesk desktop.");
            Snapshot saved = Inspect();
            if (saved.Error != null) throw new InvalidOperationException(saved.Error);
            if (requireUnlocked && saved.Value.Enabled && locked) throw new InvalidOperationException(LockedMessage);
            return saved;
        }

        private static bool Unchanged(string directory, string challenge, string hash)
        {
            return OwnsStore && String.Equals(ownerDirectory, directory, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(epoch, challenge, StringComparison.Ordinal) && String.Equals(Inspect().Hash, hash, StringComparison.Ordinal) && !externalChange;
        }

        private static Snapshot Inspect()
        {
            Snapshot saved = Read();
            if (OwnsStore && (!String.Equals(saved.Hash, ownerHash, StringComparison.Ordinal) || saved.Error != null))
            {
                if (!externalChange) { epoch = Guid.NewGuid().ToString("N"); locked = true; }
                externalChange = true;
            }
            if (OwnsStore && externalChange) saved.Error = InvalidMessage;
            return saved;
        }

        private static Snapshot Read()
        {
            byte[] plain = null;
            try
            {
                string path = RecordPath;
                byte[] bytes;
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        if (stream.Length < 2 || stream.Length > 16384) throw new InvalidDataException();
                        bytes = new byte[(int)stream.Length];
                        int total = 0, count;
                        while (total < bytes.Length && (count = stream.Read(bytes, total, bytes.Length - total)) > 0) total += count;
                        if (total != bytes.Length) throw new InvalidDataException();
                    }
                }
                catch (FileNotFoundException) { return new Snapshot { Value = new Record { Schema = 1, IdleMinutes = 5 }, Hash = "missing" }; }
                catch (DirectoryNotFoundException) { return new Snapshot { Value = new Record { Schema = 1, IdleMinutes = 5 }, Hash = "missing" }; }
                string hash = Hash(bytes);
                var json = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 8 };
                var wrapper = json.Deserialize<Dictionary<string, object>>(new UTF8Encoding(false, true).GetString(bytes));
                object schema, payload;
                if (wrapper == null || wrapper.Count != 2 || !wrapper.TryGetValue("schema", out schema) || !(schema is int) || (int)schema != 1 ||
                    !wrapper.TryGetValue("protected", out payload) || !(payload is string)) throw new InvalidDataException();
                plain = ProtectedData.Unprotect(Convert.FromBase64String((string)payload), Entropy, DataProtectionScope.CurrentUser);
                string contents = new UTF8Encoding(false, true).GetString(plain);
                var fields = json.Deserialize<Dictionary<string, object>>(contents);
                string[] names = { "Schema", "Enabled", "HelloEnabled", "IdleMinutes", "DisconnectOnLock", "Iterations", "Salt", "Verifier", "Failures", "RetryAfterUtcTicks" };
                if (fields == null || fields.Count != names.Length) throw new InvalidDataException();
                foreach (string name in names) if (!fields.ContainsKey(name)) throw new InvalidDataException();
                if (!(fields["Schema"] is int) || !(fields["Enabled"] is bool) || !(fields["HelloEnabled"] is bool) || !(fields["IdleMinutes"] is int) ||
                    !(fields["DisconnectOnLock"] is bool) || !(fields["Iterations"] is int) || !(fields["Failures"] is int) ||
                    (!(fields["RetryAfterUtcTicks"] is long) && !(fields["RetryAfterUtcTicks"] is int)) ||
                    (fields["Salt"] != null && !(fields["Salt"] is string)) || (fields["Verifier"] != null && !(fields["Verifier"] is string))) throw new InvalidDataException();
                Record record = json.Deserialize<Record>(contents);
                if (record == null || record.Schema != 1 || record.IdleMinutes < 0 || record.IdleMinutes > 240 || record.Failures < 0 || record.Failures > 10000 ||
                    record.RetryAfterUtcTicks < 0 || record.RetryAfterUtcTicks > DateTime.MaxValue.Ticks) throw new InvalidDataException();
                if (record.Enabled)
                {
                    if (record.Iterations != WorkFactor || Convert.FromBase64String(record.Salt ?? "").Length != 32 ||
                        Convert.FromBase64String(record.Verifier ?? "").Length != 32) throw new InvalidDataException();
                }
                else if (record.HelloEnabled || record.Salt != null || record.Verifier != null || record.Iterations != 0 || record.Failures != 0 || record.RetryAfterUtcTicks != 0)
                    throw new InvalidDataException();
                return new Snapshot { Value = record, Hash = hash };
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is InvalidDataException) && !(error is UnauthorizedAccessException) && !(error is ArgumentException) && !(error is InvalidOperationException) &&
                    !(error is CryptographicException) && !(error is FormatException) && !(error is System.Security.SecurityException)) throw;
                return new Snapshot { Value = new Record { Schema = 1, Enabled = true, IdleMinutes = 5 }, Hash = "invalid", Error = InvalidMessage };
            }
            finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
        }

        private static void Write(Record record, string expectedHash)
        {
            string path = RecordPath;
            string mutexName = @"Local\RelayDesk.AppLock.Config." + Hash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
            using (var mutex = new Mutex(false, mutexName))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(5000); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new IOException("App lock settings are being updated. Try again.");
                try
                {
                    Snapshot current = Read();
                    if (current.Error != null || !String.Equals(current.Hash, expectedHash, StringComparison.Ordinal))
                        throw new InvalidOperationException("App lock settings changed before saving. Restart RelayDesk to recheck them.");
                    Directory.CreateDirectory(StoreDirectory);
                    if ((File.GetAttributes(StoreDirectory) & FileAttributes.ReparsePoint) != 0) throw new IOException("App lock settings cannot be saved through a linked folder.");
                    string temporary = Path.Combine(StoreDirectory, ".app-lock-" + Guid.NewGuid().ToString("N") + ".tmp");
                    byte[] plain = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(record));
                    try
                    {
                        byte[] protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                        byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "schema", 1 }, { "protected", Convert.ToBase64String(protectedBytes) } }));
                        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
                        var security = new FileSecurity();
                        security.SetOwner(user);
                        security.SetAccessRuleProtection(true, false);
                        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
                        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.WriteThrough, security))
                        { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                        if (current.Hash == "missing") File.Move(temporary, path); else File.Replace(temporary, path, null);
                        ownerHash = Hash(bytes);
                    }
                    finally
                    {
                        Array.Clear(plain, 0, plain.Length);
                        if (File.Exists(temporary)) File.Delete(temporary);
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static bool Verify(string password, Record record)
        {
            if (password == null || password.Length > 256) return false;
            byte[] expected = Convert.FromBase64String(record.Verifier);
            byte[] salt = Convert.FromBase64String(record.Salt);
            byte[] actual = Derive(password, salt, record.Iterations);
            try
            {
                int mismatch = actual.Length ^ expected.Length;
                for (int index = 0; index < expected.Length; index++) mismatch |= actual[index] ^ expected[index];
                return mismatch == 0;
            }
            finally { Array.Clear(actual, 0, actual.Length); Array.Clear(expected, 0, expected.Length); Array.Clear(salt, 0, salt.Length); }
        }

        private static byte[] Derive(string password, byte[] salt, int iterations)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(password);
            try { using (var derive = new Rfc2898DeriveBytes(bytes, salt, iterations, HashAlgorithmName.SHA256)) return derive.GetBytes(32); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }

        private static bool RetryBlocked(Record record, out string error)
        {
            error = null;
            if (record.RetryAfterUtcTicks <= DateTime.UtcNow.Ticks) return false;
            error = "Too many recent attempts. Wait before trying the master password again.";
            return true;
        }

        private static void SaveFailure(Record record, string expectedHash)
        {
            record.Failures = Math.Min(10000, record.Failures + 1);
            int delay = record.Failures < 5 ? 1 : Math.Min(300, 30 * (1 << Math.Min(4, record.Failures - 5)));
            record.RetryAfterUtcTicks = DateTime.UtcNow.AddSeconds(delay).Ticks;
            Write(record, expectedHash);
        }

        private static Record Copy(Record value)
        {
            return new Record { Schema = 1, Enabled = value.Enabled, HelloEnabled = value.HelloEnabled, IdleMinutes = value.IdleMinutes,
                DisconnectOnLock = value.DisconnectOnLock, Iterations = value.Iterations, Salt = value.Salt, Verifier = value.Verifier,
                Failures = value.Failures, RetryAfterUtcTicks = value.RetryAfterUtcTicks };
        }

        private static string Hash(byte[] bytes)
        {
            using (SHA256 hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
        }

        private static void Notify()
        {
            EventHandler changed = Changed;
            if (changed != null) changed(null, EventArgs.Empty);
        }
    }
}
