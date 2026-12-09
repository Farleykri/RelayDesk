using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RelayDesk
{
    internal sealed partial class LiveSshWindow
    {
        private bool persistentAccessRequested;
        private bool sharingFromPersistent;
        private bool autoPasswordAttempted;
        private bool automaticLoginFailed;
        private CheckBox rememberPassword;
        private byte[] pendingRememberedPassword;
        private string passwordStorageWarning;
        private readonly StringBuilder loginResultTail = new StringBuilder();

        internal bool IsClosed { get { return closed || savedConnectionInvalid; } }
        internal string SharedSessionId { get { return LiveSshBridge.GetSharedSessionId(sharing); } }
        internal string AgentAccessStatus
        {
            get
            {
                if (IsClosed || hostIdentityBlocked) return "unavailable";
                if (profile.PersistentMcpPaused) return "paused";
                if (sharing != null) return "ready";
                if (automaticLoginFailed) return "authentication_failed";
                if (!terminal.IsRunning) return terminalStarted ? "unavailable" : "connecting";
                if (AtPasswordPrompt) return autoPasswordAttempted ? "connecting" : "login_required";
                return "connecting";
            }
        }

        internal Dictionary<string, object> GetPersistentAccessState()
        {
            var state = new Dictionary<string, object> { { "id", profile.Id }, { "name", profile.Name }, { "state", AgentAccessStatus } };
            if (sharing != null) state.Add("sessionId", SharedSessionId);
            return state;
        }

        private HostProfile ReadMatchingSavedHost()
        {
            HostProfile saved = Platform.LoadProfiles().SingleOrDefault(item => item.Id == profile.Id);
            if (saved == null || saved.Address != profile.Address || saved.Port != profile.Port || saved.User != profile.User || saved.JumpHost != profile.JumpHost || saved.PuttySession != profile.PuttySession)
                throw new InvalidOperationException("The saved host identity changed. Open a new tab for the saved host.");
            return saved;
        }

        internal void RequestPersistentAccess()
        {
            AppLock.EnsureAccess();
            HostProfile saved = ReadMatchingSavedHost();
            if (closed || savedConnectionInvalid || !PersistentHostAccess.IsAllowed(saved))
                throw new InvalidOperationException("Persistent MCP access is revoked, paused or blocked for this host.");
            if (DateTime.UtcNow >= shareExpires)
            {
                PausePersistentHost("The sharing time limit expired. Persistent MCP access is paused.");
                throw new InvalidOperationException("The sharing time limit expired. Resume access locally to start a new grant.");
            }
            if (sharing != null && (saved.AgentCommandMode != profile.AgentCommandMode || saved.DeviceType != profile.DeviceType || saved.ShareMinutes != profile.ShareMinutes ||
                saved.AutoConfigSnapshots != profile.AutoConfigSnapshots || saved.ConfigSnapshotCommand != profile.ConfigSnapshotCommand))
            {
                persistentAccessRequested = false;
                StopSharing("The persistent host policy changed. Open this approved host again to use the new policy.");
                throw new InvalidOperationException("The persistent host policy changed. Open this approved host again to use the new policy.");
            }
            profile.PersistentMcpAccess = saved.PersistentMcpAccess;
            profile.PersistentMcpPaused = saved.PersistentMcpPaused;
            profile.AgentCommandMode = saved.AgentCommandMode;
            profile.ShareMinutes = saved.ShareMinutes;
            profile.DeviceType = saved.DeviceType;
            profile.AutoConfigSnapshots = saved.AutoConfigSnapshots;
            profile.ConfigSnapshotCommand = saved.ConfigSnapshotCommand;
            profile.AutoSignIn = saved.AutoSignIn;
            profile.CredentialId = saved.CredentialId;
            persistentAccessRequested = true;
            if (sharing != null) sharingFromPersistent = true;
            TryPersistentSharing();
            TryAutomaticSignIn();
            UpdateControls();
        }

        internal void ReconnectForPersistentAccess()
        {
            AppLock.EnsureAccess();
            HostProfile saved = ReadMatchingSavedHost();
            if (!PersistentHostAccess.IsAllowed(saved)) throw new InvalidOperationException("Persistent host access is not available.");
            if (hostKeyFailure != null) throw new InvalidOperationException(hostKeyFailure);
            if (!terminal.IsRunning) ReconnectSession();
            RequestPersistentAccess();
        }

        private void TryPersistentSharing()
        {
            if (AppLock.IsLocked || !persistentAccessRequested || closed || savedConnectionInvalid || !authenticated || !AtCommandPrompt || activeRequest != null || inputPending || lineInput.Text.Length != 0) return;
            try
            {
                HostProfile saved = ReadMatchingSavedHost();
                if (!PersistentHostAccess.IsAllowed(saved))
                {
                    persistentAccessRequested = false;
                    profile.PersistentMcpPaused = saved.PersistentMcpPaused;
                    if (sharingFromPersistent) StopSharing("The persistent host grant is no longer active.");
                    return;
                }
                if (DateTime.UtcNow >= shareExpires)
                {
                    PausePersistentHost("The sharing time limit expired. Persistent MCP access is paused.");
                    return;
                }
                if (sharing == null)
                {
                    DateTime previousExpiry = shareExpires;
                    StartSharing();
                    if (shareExpires > previousExpiry) shareExpires = previousExpiry;
                }
                if (sharing != null) sharingFromPersistent = true;
            }
            catch (Exception error) { persistentAccessRequested = false; status.Text = error.Message; }
        }

        private void PausePersistentHost(string message)
        {
            persistentAccessRequested = false;
            profile.PersistentMcpPaused = true;
            StopSharing(message);
            try { PersistentHostAccess.SetPaused(profile.Id, true); }
            catch (Exception error) { status.Text = message + " The pause could not be saved: " + error.Message; }
        }

        private void ResumePersistentHost()
        {
            PersistentHostAccess.SetPaused(profile.Id, false);
            profile.PersistentMcpPaused = false;
            shareExpires = DateTime.MaxValue;
            RequestPersistentAccess();
        }

        private bool IsLoginPasswordPrompt()
        {
            if (authenticated || !AtPasswordPrompt) return false;
            string current = screen.TextBeforeCursor.Trim();
            string user = String.IsNullOrEmpty(profile.User) ? Environment.UserName : profile.User;
            string address = Platform.GetAddress(profile);
            return String.Equals(current, "Password:", StringComparison.OrdinalIgnoreCase) || IsAutomaticLoginPasswordPrompt() ||
                String.Equals(current, "(" + user + "@" + address + ") Password:", StringComparison.OrdinalIgnoreCase) ||
                address.IndexOf(':') >= 0 && String.Equals(current, "(" + user + "@[" + address + "]) Password:", StringComparison.OrdinalIgnoreCase);
        }

        private bool IsAutomaticLoginPasswordPrompt()
        {
            if (authenticated || !AtPasswordPrompt) return false;
            string current = screen.TextBeforeCursor.Trim();
            string user = String.IsNullOrEmpty(profile.User) ? Environment.UserName : profile.User;
            string address = Platform.GetAddress(profile);
            return String.Equals(current, user + "@" + address + "'s password:", StringComparison.OrdinalIgnoreCase) ||
                address.IndexOf(':') >= 0 && String.Equals(current, user + "@[" + address + "]'s password:", StringComparison.OrdinalIgnoreCase);
        }

        private void TryAutomaticSignIn()
        {
            if (AppLock.IsLocked || autoPasswordAttempted || !IsAutomaticLoginPasswordPrompt()) return;
            try
            {
                HostProfile saved = ReadMatchingSavedHost();
                if (!saved.AutoSignIn || String.IsNullOrEmpty(saved.CredentialId)) return;
                autoPasswordAttempted = true;
                string secret;
                if (!CredentialVault.TryGetForAutomaticSignIn(saved.CredentialId, out secret))
                {
                    automaticLoginFailed = true;
                    status.Text = "Saved sign-in is unavailable. Enter the SSH password locally.";
                    return;
                }
                rememberPassword.IsChecked = false;
                passwordInput.Password = secret;
                SendPassword();
            }
            catch (Exception error) { automaticLoginFailed = true; status.Text = "Saved sign-in was not used: " + error.Message; }
        }

        private UIElement BuildRememberPassword()
        {
            rememberPassword = new CheckBox
            {
                Content = "Remember this SSH password locally and use it for future sign-ins",
                Foreground = TextColor, Margin = new Thickness(0, 6, 0, 2),
                ToolTip = "Saved only after the login reaches a recognized command prompt. Encrypted for your Windows account. Never returned through MCP."
            };
            AutomationProperties.SetAutomationId(rememberPassword, "RememberSshPassword");
            return rememberPassword;
        }

        private void ClearPendingPassword()
        {
            if (pendingRememberedPassword == null) return;
            Array.Clear(pendingRememberedPassword, 0, pendingRememberedPassword.Length);
            pendingRememberedPassword = null;
        }

        private void PrepareRememberedPassword(string secret)
        {
            ClearPendingPassword();
            if (!IsLoginPasswordPrompt()) return;
            loginResultTail.Clear();
            automaticLoginFailed = false;
            autoPasswordAttempted = true;
            if (rememberPassword.IsChecked == true && !String.IsNullOrEmpty(secret))
                pendingRememberedPassword = Encoding.UTF8.GetBytes(secret);
        }

        private void ObserveLoginResult(string output)
        {
            if (!authenticated && autoPasswordAttempted)
            {
                loginResultTail.Append(output);
                if (loginResultTail.Length > 4096) loginResultTail.Remove(0, loginResultTail.Length - 4096);
            }
            string result = loginResultTail.ToString();
            if (!authenticated && autoPasswordAttempted &&
                (result.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0 || result.IndexOf("Authentication failed", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                automaticLoginFailed = true;
                ClearPendingPassword();
            }
        }

        private void CommitRememberedPassword()
        {
            if (pendingRememberedPassword == null) return;
            try
            {
                using (var mutex = new Mutex(false, @"Local\RelayDesk.ProfileStore"))
                {
                    bool entered;
                    try { entered = mutex.WaitOne(5000); } catch (AbandonedMutexException) { entered = true; }
                    if (!entered) throw new InvalidOperationException("The host settings are busy.");
                    try
                    {
                        HostProfile target = ReadMatchingSavedHost();
                        string label = target.Name + " SSH password";
                        if (label.Length > 96) label = label.Substring(0, 96);
                        string id = CredentialVault.Save(label, Encoding.UTF8.GetString(pendingRememberedPassword), "password");
                        var saved = Platform.LoadProfiles();
                        HostProfile current = saved.Single(item => item.Id == profile.Id);
                        current.CredentialId = id;
                        current.AutoSignIn = true;
                        Platform.SaveProfiles(saved);
                        profile.CredentialId = id;
                        profile.AutoSignIn = true;
                        passwordStorageWarning = null;
                        rememberPassword.IsChecked = false;
                        RecordAction("user", "credential-storage", "Saved a Windows-protected SSH login credential for this host.", "saved");
                    }
                    finally { mutex.ReleaseMutex(); }
                }
            }
            catch (Exception error) { passwordStorageWarning = error.Message; status.Text = "Signed in, but the password could not be saved: " + error.Message; }
            finally { ClearPendingPassword(); }
        }

        private void ValidatePersistentGrant()
        {
            AppLock.EnsureAccess();
            if (!sharingFromPersistent) return;
            HostProfile saved;
            try { saved = ReadMatchingSavedHost(); }
            catch { StopSharing("The persistent host identity is no longer available."); throw; }
            if (!PersistentHostAccess.IsAllowed(saved))
            {
                profile.PersistentMcpPaused = saved.PersistentMcpPaused;
                persistentAccessRequested = false;
                StopSharing("Persistent MCP permission was paused, revoked or blocked.");
                throw new InvalidOperationException("Persistent MCP permission was paused, revoked or blocked.");
            }
            if (saved.AgentCommandMode != profile.AgentCommandMode || saved.DeviceType != profile.DeviceType || saved.ShareMinutes != profile.ShareMinutes ||
                saved.AutoConfigSnapshots != profile.AutoConfigSnapshots || saved.ConfigSnapshotCommand != profile.ConfigSnapshotCommand)
            {
                profile.AgentCommandMode = saved.AgentCommandMode;
                profile.DeviceType = saved.DeviceType;
                profile.ShareMinutes = saved.ShareMinutes;
                profile.AutoConfigSnapshots = saved.AutoConfigSnapshots;
                profile.ConfigSnapshotCommand = saved.ConfigSnapshotCommand;
                persistentAccessRequested = false;
                StopSharing("The persistent host policy changed. Open this approved host again to use the new policy.");
                throw new InvalidOperationException("The persistent host policy changed. Open this approved host again to use the new policy.");
            }
        }
    }
}
