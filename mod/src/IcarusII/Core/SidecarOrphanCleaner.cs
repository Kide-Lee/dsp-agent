using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace IcarusII.Core
{
    /// <summary>
    /// sidecar 被强杀或随游戏崩溃后可能成为孤儿并继续监听原端口。
    /// 重新拉起前只清理「占用目标端口的同名进程且其父游戏已经退出」这一种情况，
    /// 其它程序或另一个仍存活的游戏实例一律不碰。
    /// </summary>
    internal static class SidecarOrphanCleaner
    {
        private const string SidecarProcessName = "icarus-ii-sidecar";
        private const int AfInet = 2;
        private const int AfInet6 = 23;
        private const int TcpTableOwnerPidListener = 3;
        private const int ErrorInsufficientBuffer = 122;
        private const int ProcessQueryLimitedInformation = 0x1000;
        private const int PortReleaseTimeoutMs = 2000;
        private const int PortReleasePollMs = 50;

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr tcpTable, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
            int ipVersion, int tableClass, uint reserved);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr processHandle, int informationClass, out ProcessBasicInformation information,
            int informationLength, out int returnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2;
            public IntPtr Reserved3;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

        internal readonly struct CleanupResult
        {
            public readonly bool CanProceed;
            public readonly string Note;
            public readonly string Error;

            public CleanupResult(bool canProceed, string note, string error)
            {
                CanProceed = canProceed;
                Note = note;
                Error = error;
            }
        }

        /// <summary>
        /// 目标端口空闲或成功清掉占端口的孤儿 sidecar 时 CanProceed=true。
        /// 被其它进程或还有父进程的 sidecar 占用、或者无法结束孤儿时返回可读的 Error。
        /// </summary>
        internal static CleanupResult ClearOrphanOnPort(int port, CancellationToken cancellationToken)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return new CleanupResult(true, null, null);

            if (!TryFindListenerPids(port, out var pids))
                return new CleanupResult(true, null, null);
            if (pids.Count == 0)
                return new CleanupResult(true, null, null);

            var orphans = new List<int>();
            foreach (var pid in pids)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new CleanupResult(false, null, "插件正在卸载，取消处理 sidecar 端口占用。");

                Process process;
                try
                {
                    process = Process.GetProcessById(pid);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                using (process)
                {
                    string name;
                    try
                    {
                        if (process.HasExited) continue;
                        name = process.ProcessName;
                    }
                    catch (Exception ex)
                    {
                        return new CleanupResult(false, null,
                            $"端口 {port} 被 pid={pid} 占用，但无法读取进程信息：{ex.Message}");
                    }

                    if (!string.Equals(name, SidecarProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        return new CleanupResult(false, null,
                            $"端口 {port} 被其它程序 {name}（pid={pid}）占用；不会结束它，稍后继续探测。");
                    }

                    if (!TryGetParentPid(pid, out var parentPid))
                    {
                        return new CleanupResult(false, null,
                            $"端口 {port} 被 {name}（pid={pid}）占用，但无法确认它的父进程；为安全起见不结束它。");
                    }

                    if (!IsOrphan(process, parentPid))
                    {
                        return new CleanupResult(false, null,
                            $"端口 {port} 被 {name}（pid={pid}，父进程 {parentPid} 仍在）占用；不会结束仍在使用的 sidecar。");
                    }

                    orphans.Add(pid);
                }
            }

            if (orphans.Count == 0)
                return new CleanupResult(true, null, null);

            var killed = new List<string>();
            foreach (var pid in orphans)
            {
                if (cancellationToken.IsCancellationRequested)
                    return new CleanupResult(false, null, "插件正在卸载，取消清理孤儿 sidecar。");

                try
                {
                    using (var process = Process.GetProcessById(pid))
                    {
                        if (process.HasExited) continue;
                        process.Kill();
                        process.WaitForExit(PortReleaseTimeoutMs);
                    }
                    killed.Add(pid.ToString());
                }
                catch (Exception ex)
                {
                    return new CleanupResult(false, null,
                        $"端口 {port} 的孤儿 sidecar（pid={pid}）结束失败：{ex.Message}");
                }
            }

            var deadline = Environment.TickCount + PortReleaseTimeoutMs;
            while (Environment.TickCount < deadline)
            {
                if (!TryFindListenerPids(port, out pids) || pids.Count == 0)
                {
                    var note = $"已清理占用端口 {port} 的孤儿 sidecar：pid={string.Join(",", killed)}（父游戏已退出）。";
                    return new CleanupResult(true, note, null);
                }
                Thread.Sleep(PortReleasePollMs);
            }

            return new CleanupResult(false, null,
                $"已结束孤儿 sidecar（pid={string.Join(",", killed)}），但端口 {port} 在 {PortReleaseTimeoutMs}ms 内仍未释放。");
        }

        private static bool IsOrphan(Process child, int parentPid)
        {
            try
            {
                Process parent;
                try
                {
                    parent = Process.GetProcessById(parentPid);
                }
                catch (ArgumentException)
                {
                    return true;
                }

                using (parent)
                {
                    if (parent.HasExited) return true;
                    // 父 PID 被系统复用给了一个比子进程更晚启动的进程：原父进程已经不在了。
                    return parent.StartTime > child.StartTime;
                }
            }
            catch (Exception)
            {
                // 读不到父进程状态时按「仍在使用」处理，宁可不清理也不误杀。
                return false;
            }
        }

        private static bool TryGetParentPid(int pid, out int parentPid)
        {
            parentPid = 0;
            var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return false;
            try
            {
                var size = Marshal.SizeOf<ProcessBasicInformation>();
                var status = NtQueryInformationProcess(handle, 0, out var information, size, out _);
                if (status != 0) return false;
                var value = information.InheritedFromUniqueProcessId.ToInt64();
                if (value <= 0 || value > int.MaxValue) return false;
                parentPid = (int)value;
                return true;
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private static bool TryFindListenerPids(int port, out List<int> pids)
        {
            pids = new List<int>();
            if (!TryReadListeningPids(AfInet, port, pids)) return false;
            var v6 = new List<int>();
            if (TryReadListeningPids(AfInet6, port, v6))
            {
                foreach (var pid in v6)
                {
                    if (!pids.Contains(pid)) pids.Add(pid);
                }
            }
            return true;
        }

        private static bool TryReadListeningPids(int ipVersion, int port, List<int> pids)
        {
            var size = 0;
            var first = GetExtendedTcpTable(IntPtr.Zero, ref size, false, ipVersion, TcpTableOwnerPidListener, 0);
            if (first != ErrorInsufficientBuffer || size <= 0) return false;

            var buffer = IntPtr.Zero;
            try
            {
                buffer = Marshal.AllocHGlobal(size);
                var result = GetExtendedTcpTable(buffer, ref size, false, ipVersion, TcpTableOwnerPidListener, 0);
                if (result != 0) return false;

                var count = Marshal.ReadInt32(buffer);
                var rowSize = ipVersion == AfInet ? 24 : 56;
                var portOffset = ipVersion == AfInet ? 8 : 20;
                var pidOffset = ipVersion == AfInet ? 20 : 52;
                for (var i = 0; i < count; i++)
                {
                    var row = IntPtr.Add(buffer, 4 + i * rowSize);
                    var rawPort = (uint)Marshal.ReadInt32(row, portOffset);
                    var localPort = ((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF);
                    if (localPort != port) continue;
                    var pid = Marshal.ReadInt32(row, pidOffset);
                    if (pid > 0 && !pids.Contains(pid)) pids.Add(pid);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
