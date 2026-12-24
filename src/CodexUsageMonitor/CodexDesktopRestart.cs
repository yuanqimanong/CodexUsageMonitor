using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace CodexUsageMonitor
{
    // The packaged desktop has shipped under both executable names. A process
    // name alone cannot distinguish the desktop from a CLI or another product.
    internal static class CodexDesktopRestart
    {
        private const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
        private const string AppId = Family + "!App";

        public static void Preflight(Action ensureIdle)
        {
            if (!Installed()) throw new InvalidOperationException("未找到 Microsoft Store 版 Codex，请使用「手动切换」。");
            using (var desktop = FindDesktop())
                CheckActivity(desktop != null, ensureIdle, AccountProfileService.CheckClients);
        }

        // A stopped client can leave a recent, unpaired task_started in its log.
        // With no client left to close, use the same process guard as manual switching.
        internal static void CheckActivity(bool open, Action ensureIdle, Action checkClients)
        {
            if (open) ensureIdle();
            else checkClients();
        }

        public static void Switch(Action ensureIdle, Action apply)
        {
            using (var desktop = FindDesktop())
            {
                CheckActivity(desktop != null, ensureIdle, AccountProfileService.CheckClients);
                Execute(() => desktop != null && RequestClose(desktop), WaitForClients, apply, delegate
                {
                    // A vetoed close must not reopen the window on every retry.
                    if (desktop == null || desktop.HasExited) Launch();
                });
            }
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

        // Electron can hide every top-level window in the tray. Identify its
        // package root without depending on a visible HWND or closing helpers.
        internal static Process FindDesktop()
        {
            var clients = AccountProfileService.CurrentClients();
            if (clients.Count == 0) return null;
            try
            {
                var parents = ReadParents();
                int root = 0;
                foreach (var client in clients)
                {
                    int parent;
                    if (!parents.TryGetValue(client.Key, out parent) || clients.ContainsKey(parent)) continue;
                    if (root != 0)
                        throw new InvalidOperationException("检测到多个独立客户端。请先退出额外的桌面端或 CLI。"
                            + "（PID " + root + "、" + client.Key + "）");
                    root = client.Key;
                }
                if (root == 0)
                {
                    AccountProfileService.CheckClients();
                    return null;
                }
                var desktop = Process.GetProcessById(root);
                try
                {
                    // Keep the verified handle and creation time until the end
                    // of the operation. Never target a new process reusing the PID.
                    using (var owner = WindowsIdentity.GetCurrent())
                    using (var self = Process.GetCurrentProcess())
                    {
                        if (desktop.SessionId != self.SessionId ||
                            !AccountProfileService.IsUserProcess(root, owner.User) || !IsDesktop(desktop))
                            throw new InvalidOperationException(clients[root] == "codex"
                                ? "请先退出独立 Codex CLI（PID " + root + "），再切换账号。"
                                : "无法确认桌面端身份（PID " + root + "）。请先手动退出该客户端。");
                    }
                    return desktop;
                }
                catch { desktop.Dispose(); throw; }
            }
            catch (ArgumentException)
            {
                AccountProfileService.CheckClients();
                return null;
            }
            catch (Win32Exception error)
            {
                throw new InvalidOperationException("无法核对桌面端进程，请手动退出 Codex 后再切换。", error);
            }
        }

        private static Dictionary<int, int> ReadParents()
        {
            var parents = new Dictionary<int, int>();
            using (var snapshot = CreateToolhelp32Snapshot(2, 0)) // TH32CS_SNAPPROCESS
            {
                if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var entry = new ProcessEntry { Size = Marshal.SizeOf(typeof(ProcessEntry)) };
                if (!Process32First(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
                do { parents[entry.Id] = entry.ParentId; } while (Process32Next(snapshot, ref entry));
                int error = Marshal.GetLastWin32Error();
                if (error != 18) throw new Win32Exception(error); // ERROR_NO_MORE_FILES
            }
            return parents;
        }

        private static bool RequestClose(Process desktop)
        {
            if (desktop.HasExited) return false;
            if (RequestGracefulExit(desktop)) return true;
            if (desktop.HasExited) return true;
            // Older systems may not have a working Restart Manager session.
            if (desktop.CloseMainWindow()) return true;
            throw new InvalidOperationException("无法请求 Codex 退出。请从系统托盘退出后再试。");
        }

        internal static bool RequestGracefulExit(Process desktop)
        {
            var target = new UniqueProcess { Id = desktop.Id, Started = desktop.StartTime.ToFileTimeUtc() };
            uint session;
            if (RmStartSession(out session, 0, new StringBuilder(33)) != 0) return false;
            try
            {
                if (RmRegisterResources(session, 0, IntPtr.Zero, 1, new[] { target }, 0, IntPtr.Zero) != 0)
                    return false;
                // Request a normal application shutdown, including tray windows.
                // No files, services, independent CLIs or forced shutdown flags.
                int result = RmShutdown(session, 0, IntPtr.Zero);
                if (result != 0 && !desktop.HasExited)
                    throw new InvalidOperationException("Codex 未接受退出请求（Windows " + result +
                        "）。请保存工作，从托盘退出后重试。");
                return true;
            }
            finally { RmEndSession(session); }
        }

        internal static bool IsDesktop(Process process)
        {
            var package = new StringBuilder(256);
            int length = package.Capacity;
            if (GetPackageFamilyName(process.Handle, ref length, package) != 0 || package.ToString() != Family) return false;
            // Several application entries can share the same package and executable.
            var identity = new StringBuilder(256);
            length = identity.Capacity;
            if (GetApplicationUserModelId(process.Handle, ref length, identity) != 0 || identity.ToString() != AppId)
                return false;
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
                catch (InvalidOperationException error)
                {
                    if (clock.Elapsed >= TimeSpan.FromSeconds(12))
                        throw new InvalidOperationException("等待退出超时，未切换账号。" + error.Message);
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

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetApplicationUserModelId(IntPtr process, ref int length, StringBuilder appId);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public int Size, Usage, Id;
            public IntPtr DefaultHeap;
            public int Module, Threads, ParentId, Priority, Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct UniqueProcess { public int Id; public long Started; }
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmRegisterResources(uint session, uint fileCount, IntPtr files,
            uint processCount, [In] UniqueProcess[] processes, uint serviceCount, IntPtr services);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmShutdown(uint session, uint flags, IntPtr callback);
        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint session);
    }
}
