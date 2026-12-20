using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using IcarusII.Core;

namespace IcarusII.Tests
{
    /// <summary>
    /// 用改名成 icarus-ii-sidecar.exe 的本测试 apphost 扮演 sidecar：
    /// 一个由存活的测试进程直接拉起（不能杀），一个经中间父进程拉起后父进程退出（孤儿，必须清）。
    /// </summary>
    internal static class SidecarOrphanCleanerTests
    {
        private const int StartTimeoutMs = 10000;

        public static void Run()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Console.WriteLine("  skip  非 Windows，跳过进程级用例");
                return;
            }

            var freePort = FindFreePort();
            var free = SidecarOrphanCleaner.ClearOrphanOnPort(freePort, CancellationToken.None);
            Program.Eq("端口空闲可拉起", true, free.CanProceed);
            Program.Eq("端口空闲无清理说明", null, free.Note);

            UnrelatedListenerIsNotKilled();
            LiveParentSidecarIsNotKilled();
            OrphanSidecarIsCleared();
        }

        private static void UnrelatedListenerIsNotKilled()
        {
            var port = FindFreePort();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            try
            {
                var result = SidecarOrphanCleaner.ClearOrphanOnPort(port, CancellationToken.None);
                Program.Eq("其它程序的监听不清理", false, result.CanProceed);
                Program.Check("说明是其它程序", result.Error is not null && result.Error.Contains("其它程序"));
                using (var probe = new TcpClient())
                {
                    probe.Connect(IPAddress.Loopback, port);
                    Program.Eq("其它程序监听仍在工作", true, probe.Connected);
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        private static void LiveParentSidecarIsNotKilled()
        {
            var temp = PrepareFakeSidecar();
            var port = FindFreePort();
            var child = StartFakeSidecar(temp.Exe, port);
            try
            {
                WaitListening(port, child);
                var result = SidecarOrphanCleaner.ClearOrphanOnPort(port, CancellationToken.None);
                Program.Eq("父进程仍存活的 sidecar 不清理", false, result.CanProceed);
                Program.Check("说明父进程仍在", result.Error is not null && result.Error.Contains("父进程"));
                Program.Eq("存活 sidecar 没被结束", false, child.HasExited);
            }
            finally
            {
                Stop(child);
                DeleteTemp(temp.Directory);
            }
        }

        private static void OrphanSidecarIsCleared()
        {
            var temp = PrepareFakeSidecar();
            var port = FindFreePort();
            try
            {
                var spawner = Process.Start(new ProcessStartInfo
                {
                    FileName = temp.Exe,
                    Arguments = $"spawn-fake-orphan {port} \"{temp.Exe}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                Program.Check("孤儿用例：启动中间父进程", spawner is not null);
                if (spawner is null) return;
                using (spawner)
                {
                    Program.Check("孤儿用例：中间父进程退出", spawner.WaitForExit(StartTimeoutMs) && spawner.ExitCode == 0);
                }
                WaitListening(port, null);

                var result = SidecarOrphanCleaner.ClearOrphanOnPort(port, CancellationToken.None);
                Program.Eq("占端口的孤儿 sidecar 被清理后可继续", true, result.CanProceed);
                Program.Check("清理说明了孤儿 pid", result.Note is not null && result.Note.Contains("孤儿 sidecar") && result.Note.Contains("pid="));
                Program.Eq("清理成功无错误", null, result.Error);

                var listener = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    listener.Start();
                    Program.Eq("孤儿 sidecar 的端口已释放", true, true);
                }
                catch (SocketException)
                {
                    Program.Eq("孤儿 sidecar 的端口已释放", true, false);
                }
                finally
                {
                    listener.Stop();
                }
            }
            finally
            {
                SidecarOrphanCleaner.ClearOrphanOnPort(port, CancellationToken.None);
                DeleteTemp(temp.Directory);
            }
        }

        internal static int RunListener(string[] args)
        {
            if (args.Length < 2 || !int.TryParse(args[1], out var port)) return 2;
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Start();
                Thread.Sleep(60000);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
            finally
            {
                listener.Stop();
            }
        }

        internal static int SpawnOrphan(string[] args)
        {
            if (args.Length < 3 || !int.TryParse(args[1], out var port)) return 2;
            var child = Process.Start(new ProcessStartInfo
            {
                FileName = args[2],
                Arguments = $"fake-sidecar-listener {port}",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (child is null) return 1;
            child.Dispose();
            return 0;
        }

        private static (string Directory, string Exe) PrepareFakeSidecar()
        {
            var source = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Path.GetFullPath(Path.Combine(source, "..", "..", "..", "..", ".."));
            var directory = Path.GetFullPath(Path.Combine(root, "sidecar", ".test-tmp", $"sidecar-orphan-{Environment.ProcessId}"));
            System.IO.Directory.CreateDirectory(directory);
            var exe = Path.Combine(directory, "icarus-ii-sidecar.exe");
            File.Copy(Path.Combine(source, "ProtocolTests.exe"), exe, true);
            foreach (var suffix in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
                File.Copy(Path.Combine(source, "ProtocolTests" + suffix), Path.Combine(directory, "ProtocolTests" + suffix), true);
            return (directory, exe);
        }

        private static Process StartFakeSidecar(string exe, int port) => Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"fake-sidecar-listener {port}",
            UseShellExecute = false,
            CreateNoWindow = true,
        });

        private static void WaitListening(int port, Process process)
        {
            var deadline = Environment.TickCount64 + StartTimeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (process is not null && process.HasExited) break;
                try
                {
                    using var probe = new TcpClient();
                    probe.Connect(IPAddress.Loopback, port);
                    return;
                }
                catch (SocketException)
                {
                    Thread.Sleep(50);
                }
            }
            Program.Check($"假 sidecar 在端口 {port} 开始监听", false);
        }

        private static int FindFreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static void Stop(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit(2000);
            }
            catch (Exception) { /* 已退出 */ }
            process.Dispose();
        }

        private static void DeleteTemp(string directory)
        {
            for (var i = 0; i < 20; i++)
            {
                try
                {
                    if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }
}
