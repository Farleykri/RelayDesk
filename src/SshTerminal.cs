using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace RelayDesk
{
    internal sealed class SshTerminal : IDisposable
    {
        private const int ExtendedStartupInfoPresent = 0x00080000;
        private const int PseudoconsoleAttribute = 0x00020016;
        private const int UseStandardHandles = 0x00000100;
        private const uint Infinite = 0xffffffff;
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private readonly object lifecycle = new object();
        private readonly object inputLock = new object();
        private readonly string executable;
        private readonly string commandLine;
        private readonly bool localShell;
        private SafeWaitHandle process;
        private SafeWaitHandle localJob;
        private SafeWaitHandle localStartupThread;
        private FileStream input;
        private FileStream output;
        private IntPtr console;
        private bool running;
        private bool started;
        private bool disposed;

        internal event Action<string> Output;
        internal event Action Exited;

        internal SshTerminal(HostProfile profile)
        {
            List<string> profileArguments = Platform.InteractiveOpenSshArguments(profile, false);
            if (!String.IsNullOrWhiteSpace(profile.PuttySession))
                throw new ArgumentException("Use a direct OpenSSH profile to share a live session.", "profile");

            executable = Platform.RequireOpenSsh("ssh.exe");
            var arguments = new List<string>
            {
                executable,
                "-F", "none", "-tt", "-e", "none",
                "-oStrictHostKeyChecking=yes", "-oUpdateHostKeys=no",
                "-oClearAllForwardings=yes", "-oForwardAgent=no", "-oForwardX11=no",
                "-oControlMaster=no", "-oControlPath=none", "-oPermitLocalCommand=no",
                "-oConnectTimeout=10"
            };

            arguments.AddRange(profileArguments);
            if (profile.AutoSignIn)
                arguments.InsertRange(1, new[] { "-oPreferredAuthentications=publickey,password,keyboard-interactive" });
            commandLine = String.Join(" ", arguments.ConvertAll(Platform.QuoteArgument));
        }

        private SshTerminal(string shellKind)
        {
            localShell = true;
            executable = LocalShellExecutable(shellKind);
            commandLine = Platform.QuoteArgument(executable) + (shellKind == "cmd" ? " /D" : " -NoLogo -NoProfile");
        }

        internal static SshTerminal CreateLocalShell(string shellKind)
        {
            AppLock.EnsureAccess();
            return new SshTerminal(shellKind);
        }

        internal static string LocalShellExecutable(string shellKind)
        {
            string path;
            if (shellKind == "powershell") path = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            else if (shellKind == "cmd") path = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            else if (shellKind == "pwsh") path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            else throw new ArgumentException("Choose Windows PowerShell, installed PowerShell 7, or Command Prompt.");
            if (!File.Exists(path)) throw new FileNotFoundException("The selected local shell is not installed at its standard location.", path);
            return path;
        }

        internal bool IsRunning
        {
            get { lock (lifecycle) return running; }
        }

        internal void Start()
        {
            string access = AppLock.CaptureAccess();
            lock (lifecycle)
            {
                if (disposed)
                    throw new ObjectDisposedException("SSH session");
                if (started)
                    throw new InvalidOperationException("The SSH session has already been started.");

                AppLock.EnsureAccess(access);
                StartProcess();
                started = running = true;

                Task readOutput = Task.Factory.StartNew(ReadOutput, TaskCreationOptions.LongRunning);
                Task.Factory.StartNew(() => WaitForExit(readOutput), TaskCreationOptions.LongRunning);
            }
        }

        internal void Send(string text)
        {
            string access = AppLock.CaptureAccess();
            if (text == null)
                throw new ArgumentNullException("text");

            byte[] bytes = Utf8.GetBytes(text);
            try
            {
                lock (inputLock)
                {
                    if (!IsRunning)
                        throw new InvalidOperationException("The SSH session is closed.");

                    AppLock.EnsureAccess(access);
                    input.Write(bytes, 0, bytes.Length);
                    input.Flush();
                }
            }
            finally
            {
                Array.Clear(bytes, 0, bytes.Length);
            }
        }

        public void Dispose()
        {
            lock (lifecycle)
            {
                if (disposed)
                    return;

                disposed = true;
                StopProcess();
                if (localJob != null) { localJob.Dispose(); localJob = null; }
            }
        }

        private void StartProcess()
        {
            SafeFileHandle consoleInput = null;
            SafeFileHandle consoleOutput = null;
            SafeFileHandle localInput = null;
            SafeFileHandle localOutput = null;
            try
            {
                if (!CreatePipe(out consoleInput, out localInput, IntPtr.Zero, 0) ||
                    !CreatePipe(out localOutput, out consoleOutput, IntPtr.Zero, 0))
                    throw new Win32Exception();

                input = new FileStream(localInput, FileAccess.Write, 1, false);
                localInput = null;
                output = new FileStream(localOutput, FileAccess.Read, 4096, false);
                localOutput = null;

                int result = CreatePseudoConsole(new ConsoleSize(132, 40), consoleInput, consoleOutput, 0, out console);
                if (result < 0)
                    Marshal.ThrowExceptionForHR(result);

                process = CreateSshProcess();
                if (localShell)
                {
                    localJob = CreateJobObject(IntPtr.Zero, null);
                    var limits = new JobExtendedLimits(); limits.Basic.LimitFlags = 0x00002000;
                    if (localJob.IsInvalid || !SetInformationJobObject(localJob, 9, ref limits, (uint)Marshal.SizeOf(typeof(JobExtendedLimits))) ||
                        !AssignProcessToJobObject(localJob, process)) throw new Win32Exception();
                    if (ResumeThread(localStartupThread) == 0xffffffff) throw new Win32Exception();
                    localStartupThread.Dispose(); localStartupThread = null;
                }
            }
            catch (EntryPointNotFoundException)
            {
                CloseFailedStart();
                throw new PlatformNotSupportedException("A live SSH session requires Windows 10 version 1809 or newer.");
            }
            catch
            {
                CloseFailedStart();
                throw;
            }
            finally
            {
                if (consoleInput != null) consoleInput.Dispose();
                if (consoleOutput != null) consoleOutput.Dispose();
                if (localInput != null) localInput.Dispose();
                if (localOutput != null) localOutput.Dispose();
            }
        }

        private SafeWaitHandle CreateSshProcess()
        {
            IntPtr bytes = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref bytes);
            if (bytes == IntPtr.Zero)
                throw new Win32Exception();

            var startup = new StartupInfoEx();
            startup.Info.Size = Marshal.SizeOf(typeof(StartupInfoEx));
            // Null standard handles let the attached console supply its own I/O even
            // when the workbench was started with redirected standard handles.
            startup.Info.Flags = UseStandardHandles;
            startup.Attributes = Marshal.AllocHGlobal(bytes);
            bool initialized = false;
            try
            {
                initialized = InitializeProcThreadAttributeList(startup.Attributes, 1, 0, ref bytes);
                if (!initialized || !UpdateProcThreadAttribute(startup.Attributes, 0, new IntPtr(PseudoconsoleAttribute),
                    console, new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();

                var mutableCommandLine = new StringBuilder(commandLine);
                string directory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                ProcessInformation child;
                if (!CreateProcess(executable, mutableCommandLine, IntPtr.Zero, IntPtr.Zero, false,
                    ExtendedStartupInfoPresent | (localShell ? 0x00000004 : 0), IntPtr.Zero, directory, ref startup, out child))
                    throw new Win32Exception();

                if (localShell) localStartupThread = new SafeWaitHandle(child.Thread, true);
                else CloseHandle(child.Thread);
                return new SafeWaitHandle(child.Process, true);
            }
            finally
            {
                if (initialized)
                    DeleteProcThreadAttributeList(startup.Attributes);
                Marshal.FreeHGlobal(startup.Attributes);
            }
        }

        private void CloseFailedStart()
        {
            if (localJob != null) { localJob.Dispose(); localJob = null; }
            if (process != null) { TerminateProcess(process, 1); process.Dispose(); process = null; }
            if (localStartupThread != null) { localStartupThread.Dispose(); localStartupThread = null; }
            if (input != null) input.Dispose();
            if (output != null) output.Dispose();
            if (console != IntPtr.Zero)
            {
                ClosePseudoConsole(console);
                console = IntPtr.Zero;
            }
        }

        private void ReadOutput()
        {
            try
            {
                using (output)
                {
                    var bytes = new byte[4096];
                    var chars = new char[Utf8.GetMaxCharCount(bytes.Length)];
                    Decoder decoder = Utf8.GetDecoder();
                    int length;
                    while ((length = output.Read(bytes, 0, bytes.Length)) != 0)
                        EmitOutput(chars, decoder.GetChars(bytes, 0, length, chars, 0, false));
                    EmitOutput(chars, decoder.GetChars(bytes, 0, 0, chars, 0, true));
                }
            }
            catch (IOException)
            {
                // ConPTY may close its pipe while the last read is pending.
            }
            finally
            {
                lock (lifecycle)
                    StopProcess();
            }
        }

        private void EmitOutput(char[] chars, int length)
        {
            Action<string> callback = Output;
            if (callback != null && length > 0)
                callback(new String(chars, 0, length));
        }

        private void StopProcess()
        {
            if (running)
            {
                running = false;
                TerminateProcess(process, 1);
            }
        }

        private void WaitForExit(Task readOutput)
        {
            WaitForSingleObject(process, Infinite);
            lock (lifecycle)
            {
                running = false;
                process.Dispose();
                if (localJob != null) { localJob.Dispose(); localJob = null; }
            }

            // Older Windows versions can block here until the other thread drains the pipe.
            ClosePseudoConsole(console);
            try
            {
                readOutput.Wait();
            }
            finally
            {
                lock (inputLock)
                    input.Dispose();

                Action callback = Exited;
                if (callback != null)
                    callback();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobBasicLimits
        {
            internal long PerProcessUserTimeLimit;
            internal long PerJobUserTimeLimit;
            internal uint LimitFlags;
            internal UIntPtr MinimumWorkingSetSize;
            internal UIntPtr MaximumWorkingSetSize;
            internal uint ActiveProcessLimit;
            internal UIntPtr Affinity;
            internal uint PriorityClass;
            internal uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobIoCounters
        {
            internal ulong ReadOperationCount;
            internal ulong WriteOperationCount;
            internal ulong OtherOperationCount;
            internal ulong ReadTransferCount;
            internal ulong WriteTransferCount;
            internal ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobExtendedLimits
        {
            internal JobBasicLimits Basic;
            internal JobIoCounters Io;
            internal UIntPtr ProcessMemoryLimit;
            internal UIntPtr JobMemoryLimit;
            internal UIntPtr PeakProcessMemoryUsed;
            internal UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ConsoleSize
        {
            internal short Columns;
            internal short Rows;

            internal ConsoleSize(short columns, short rows)
            {
                Columns = columns;
                Rows = rows;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            internal int Size;
            internal IntPtr Reserved;
            internal IntPtr Desktop;
            internal IntPtr Title;
            internal int X;
            internal int Y;
            internal int Width;
            internal int Height;
            internal int Columns;
            internal int Rows;
            internal int Attributes;
            internal int Flags;
            internal short ShowWindow;
            internal short ReservedCount;
            internal IntPtr ReservedData;
            internal IntPtr StdInput;
            internal IntPtr StdOutput;
            internal IntPtr StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            internal StartupInfo Info;
            internal IntPtr Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            internal IntPtr Process;
            internal IntPtr Thread;
            internal int ProcessId;
            internal int ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(SafeWaitHandle thread);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeWaitHandle CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeWaitHandle job, int informationClass, ref JobExtendedLimits information, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(SafeWaitHandle job, SafeWaitHandle process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr security, int size);

        [DllImport("kernel32.dll")]
        private static extern int CreatePseudoConsole(ConsoleSize size, SafeFileHandle input, SafeFileHandle output, int flags, out IntPtr session);

        [DllImport("kernel32.dll")]
        private static extern void ClosePseudoConsole(IntPtr session);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr name, IntPtr value,
            IntPtr size, IntPtr previousValue, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processSecurity, IntPtr threadSecurity,
            bool inheritHandles, int flags, IntPtr environment, string currentDirectory, ref StartupInfoEx startup, out ProcessInformation process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeWaitHandle process, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint timeout);
    }
}
