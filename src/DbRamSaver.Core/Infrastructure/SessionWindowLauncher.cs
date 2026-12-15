using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DbRamSaver.Core
{
    /// <summary>
    /// Runs DbRamSaver.Notify.exe as the user logged on to a session. Only LocalSystem may
    /// obtain another session's user token, so this works from the Windows service only.
    /// </summary>
    public sealed class SessionWindowLauncher : IStatusWindowLauncher
    {
        public const string ExeName = "DbRamSaver.Notify.exe";

        public void Launch(int sessionId, string groupId)
        {
            if (!ServiceNameRules.IsKnownProvider(groupId)) throw new ArgumentException("Unknown group id.", nameof(groupId));

            var directory = AppDomain.CurrentDomain.BaseDirectory;
            var exe = Path.Combine(directory, ExeName);
            if (!File.Exists(exe)) throw new FileNotFoundException(ExeName + " was not found next to the service.", exe);

            if (!WTSQueryUserToken((uint)sessionId, out var token)) throw Failure("WTSQueryUserToken");
            var environment = IntPtr.Zero;
            try
            {
                if (!CreateEnvironmentBlock(out environment, token, false)) throw Failure("CreateEnvironmentBlock");

                var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)), lpDesktop = @"winsta0\default" };
                var commandLine = new StringBuilder("\"" + exe + "\" --group " + groupId);
                if (!CreateProcessAsUser(token, exe, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                        CreateUnicodeEnvironment, environment, directory, ref startup, out var process))
                    throw Failure("CreateProcessAsUser");
                CloseHandle(process.hThread);
                CloseHandle(process.hProcess);
            }
            finally
            {
                if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
                CloseHandle(token);
            }
        }

        private static Exception Failure(string call)
        {
            var error = Marshal.GetLastWin32Error();
            return new InvalidOperationException($"{call} failed ({error}): {new Win32Exception(error).Message}");
        }

        private const uint CreateUnicodeEnvironment = 0x00000400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess, hThread;
            public int dwProcessId, dwThreadId;
        }

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessAsUser(IntPtr token, string applicationName, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
            IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
