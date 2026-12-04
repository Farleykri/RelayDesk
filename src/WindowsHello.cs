using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RelayDesk
{
    internal static class WindowsHello
    {
        private static readonly Guid VerifierStatics = new Guid("af4f3f91-564c-4ddc-b8b5-973447627c65");
        private static readonly Guid VerifierInterop = new Guid("39e050c3-4e74-441a-8dc0-b81104df949c");
        private static readonly Guid VerificationOperation = new Guid("fd596ffd-2318-558f-9dbe-d21df43764a5");
        private static readonly Guid AsyncInfo = new Guid("00000036-0000-0000-c000-000000000046");

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int StartAvailability(IntPtr instance, out IntPtr operation);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int StartVerification(IntPtr instance, IntPtr window, IntPtr message, ref Guid iid, out IntPtr operation);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReadInteger(IntPtr instance, out int value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Invoke(IntPtr instance);

        internal static Task<bool> CheckAvailabilityAsync() { return Task.Run(() => Run(false, IntPtr.Zero)); }
        internal static Task<bool> VerifyAsync(IntPtr window)
        {
            if (window == IntPtr.Zero || !OwnWindow(window)) return Task.FromResult(false);
            return Task.Run(() => Run(true, window));
        }

        private static bool Run(bool verify, IntPtr window)
        {
            IntPtr className = IntPtr.Zero, factory = IntPtr.Zero, message = IntPtr.Zero, operation = IntPtr.Zero, info = IntPtr.Zero;
            bool initialized = false;
            try
            {
                int initialization = RoInitialize(1);
                if (initialization < 0) return false;
                initialized = true;
                string name = "Windows.Security.Credentials.UI.UserConsentVerifier";
                if (WindowsCreateString(name, name.Length, out className) < 0) return false;
                Guid factoryId = VerifierInterop;
                if (RoGetActivationFactory(className, ref factoryId, out factory) < 0) return false;
                if (!verify)
                {
                    Marshal.Release(factory); factory = IntPtr.Zero;
                    factoryId = VerifierStatics;
                    if (RoGetActivationFactory(className, ref factoryId, out factory) < 0) return false;
                    if (Function<StartAvailability>(factory, 6)(factory, out operation) < 0) return false;
                }
                else
                {
                    if (!OwnWindow(window)) return false;
                    string text = "Unlock RelayDesk";
                    if (WindowsCreateString(text, text.Length, out message) < 0) return false;
                    Guid operationId = VerificationOperation;
                    if (Function<StartVerification>(factory, 6)(factory, window, message, ref operationId, out operation) < 0) return false;
                }
                if (operation == IntPtr.Zero) return false;
                Guid infoId = AsyncInfo;
                if (Marshal.QueryInterface(operation, ref infoId, out info) < 0) return false;
                var elapsed = Stopwatch.StartNew();
                int status;
                while (Function<ReadInteger>(info, 7)(info, out status) >= 0 && status == 0)
                {
                    if (elapsed.ElapsedMilliseconds > (verify ? 120000 : 5000) || (verify && !OwnWindow(window)))
                    { Function<Invoke>(info, 9)(info); return false; }
                    Thread.Sleep(80);
                }
                if (status != 1) return false;
                int result;
                return Function<ReadInteger>(operation, 8)(operation, out result) >= 0 && result == 0;
            }
            catch (Exception error)
            {
                if (!(error is COMException) && !(error is DllNotFoundException) && !(error is EntryPointNotFoundException) && !(error is InvalidCastException)) throw;
                return false;
            }
            finally
            {
                if (info != IntPtr.Zero) { Function<Invoke>(info, 10)(info); Marshal.Release(info); }
                if (operation != IntPtr.Zero) Marshal.Release(operation);
                if (factory != IntPtr.Zero) Marshal.Release(factory);
                if (message != IntPtr.Zero) WindowsDeleteString(message);
                if (className != IntPtr.Zero) WindowsDeleteString(className);
                if (initialized) RoUninitialize();
            }
        }

        private static T Function<T>(IntPtr instance, int slot) where T : class
        {
            IntPtr table = Marshal.ReadIntPtr(instance);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, slot * IntPtr.Size), typeof(T)) as T;
        }

        private static bool OwnWindow(IntPtr window)
        {
            uint process;
            return IsWindow(window) && GetWindowThreadProcessId(window, out process) != 0 && process == (uint)Process.GetCurrentProcess().Id;
        }

        [DllImport("combase.dll")] private static extern int RoInitialize(uint type);
        [DllImport("combase.dll")] private static extern void RoUninitialize();
        [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string value, int length, out IntPtr result);
        [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr value);
        [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr className, ref Guid iid, out IntPtr factory);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    }
}
