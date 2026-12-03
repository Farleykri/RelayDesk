using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace RelayDesk
{
    internal static class LocalPreferences
    {
        private static string PreferencesPath { get { return Path.Combine(Platform.DataDirectory, "local-preferences.json"); } }

        internal static bool NewHostsAllowMcp
        {
            get
            {
                try
                {
                    object value;
                    Dictionary<string, object> saved = Read();
                    return saved.TryGetValue("newHostsAllowMcp", out value) && value is bool && (bool)value;
                }
                catch (Exception error)
                {
                    if (!(error is IOException) && !(error is InvalidDataException) && !(error is UnauthorizedAccessException) && !(error is ArgumentException) && !(error is InvalidOperationException)) throw;
                    return false;
                }
            }
            set
            {
                string path = Path.GetFullPath(PreferencesPath);
                string mutexName;
                using (SHA256 sha = SHA256.Create()) mutexName = "Local\\RelayDesk.LocalPreferences." + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).Replace("-", "");
                using (var mutex = new Mutex(false, mutexName))
                {
                    bool locked;
                    try { locked = mutex.WaitOne(5000); } catch (AbandonedMutexException) { locked = true; }
                    if (!locked) throw new IOException("RelayDesk preferences are being saved elsewhere. Try again.");
                    try
                    {
                        Dictionary<string, object> saved = Read();
                        saved["newHostsAllowMcp"] = value;
                        Directory.CreateDirectory(Platform.DataDirectory);
                        string temporary = Path.Combine(Platform.DataDirectory, ".preferences-" + Guid.NewGuid().ToString("N") + ".tmp");
                        try
                        {
                            byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(saved));
                            using (var writing = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            { writing.Write(bytes, 0, bytes.Length); writing.Flush(true); }
                            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
                        }
                        finally { if (File.Exists(temporary)) File.Delete(temporary); }
                    }
                    finally { mutex.ReleaseMutex(); }
                }
            }
        }

        internal static void ApplyNewHostDefaults(HostProfile profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            profile.PersistentMcpAccess = NewHostsAllowMcp;
            profile.PersistentMcpPaused = false;
            profile.AutoSignIn = false;
        }

        private static Dictionary<string, object> Read()
        {
            string path = PreferencesPath;
            if (!File.Exists(path)) return new Dictionary<string, object>();
            if (new FileInfo(path).Length > 65536) throw new InvalidDataException("The local preferences file exceeds its size limit.");
            var result = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            if (result == null) throw new InvalidDataException("The local preferences file is not a JSON object.");
            return result;
        }
    }
}
