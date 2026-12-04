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
        private SafeWaitHandle process;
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
                    ExtendedStartupInfoPresent, IntPtr.Zero, directory, ref startup, out child))
                    throw new Win32Exception();

                CloseHandle(child.Thread);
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
