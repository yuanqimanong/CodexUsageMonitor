using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace CodexUsageMonitor
{
    // The packaged desktop has shipped under both executable names. A process
    // name alone cannot distinguish the desktop from a CLI or another product.
    internal static class CodexDesktopRestart
    {
        private const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
        private const string AppId = Family + "!App";

        public static void Switch(Action apply)
        {
            if (!Installed()) throw new InvalidOperationException("未找到 Microsoft Store 版 Codex，请使用普通切换。");
            Execute(RequestClose, WaitForClients, apply, Launch);
        }

        internal static void Execute(Func<bool> close, Action wait, Action apply, Action launch)
        {
            bool requested = close();
            try
            {
                wait();
                apply();
            }
            catch
            {
                // If we closed the desktop, restore it even when a CLI blocked
                // switching or another process changed the login during commit.
                if (requested)
                {
                    try { launch(); }
                    catch (Exception) { throw new InvalidOperationException("切换未完整完成，请核对当前账号并手动启动 Codex。"); }
                }
                throw;
            }
            try { launch(); }
            catch (Exception) { throw new InvalidOperationException("账号已切换，自动启动失败，请手动打开 Codex。"); }
        }

        internal static bool Installed()
        {
            IntPtr item;
            uint attributes;
            int hr = SHParseDisplayName(@"shell:AppsFolder\" + AppId, IntPtr.Zero, out item, 0, out attributes);
            if (item != IntPtr.Zero) Marshal.FreeCoTaskMem(item);
            return hr >= 0 && item != IntPtr.Zero;
        }

        private static bool RequestClose()
        {
            int session;
            using (Process self = Process.GetCurrentProcess()) session = self.SessionId;
            using (var owner = WindowsIdentity.GetCurrent())
            {
                foreach (string name in new[] { "ChatGPT", "Codex" })
                {
                    bool sent = false;
                    foreach (Process process in Process.GetProcessesByName(name))
                    using (process)
                    {
                        try
                        {
                            if (sent || process.SessionId != session || process.MainWindowHandle == IntPtr.Zero ||
                                !AccountProfileService.IsUserProcess(process.Id, owner.User) || !IsDesktop(process)) continue;
                            sent = process.CloseMainWindow();
                        }
                        catch (InvalidOperationException) { } // Window disappeared.
                        catch (Win32Exception) { } // An inaccessible process remains a switch blocker.
                    }
                    if (sent) return true;
                }
            }
            return false;
        }

        internal static bool IsDesktop(Process process)
        {
            var package = new StringBuilder(256);
            int length = package.Capacity;
            if (GetPackageFamilyName(process.Handle, ref length, package) != 0 || package.ToString() != Family) return false;
            string app = process.MainModule.FileName;
            return app.EndsWith(@"\app\ChatGPT.exe", StringComparison.OrdinalIgnoreCase) ||
                app.EndsWith(@"\app\Codex.exe", StringComparison.OrdinalIgnoreCase);
        }

        private static void WaitForClients()
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try { AccountProfileService.CheckClients(); return; }
                catch (InvalidOperationException)
                {
                    if (clock.Elapsed >= TimeSpan.FromSeconds(12))
                        throw new InvalidOperationException("客户端或 CLI 仍在运行，未切换账号。请从托盘退出并结束 CLI 后重试。");
                }
                Thread.Sleep(300);
            }
        }

        private static void Launch()
        {
            var manager = (IApplicationActivationManager)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")));
            try
            {
                uint processId;
                manager.ActivateApplication(AppId, null, 0, out processId);
                if (processId == 0) throw new InvalidOperationException();
            }
            finally { Marshal.ReleaseComObject(manager); }
        }

        [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appId,
                [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint processId);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr item, uint flags, out uint attributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetPackageFamilyName(IntPtr process, ref int length, StringBuilder family);
    }
}
