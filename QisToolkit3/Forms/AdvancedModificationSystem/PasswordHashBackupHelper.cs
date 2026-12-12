using DSInternals.DataStore;
using DSInternals.SAM;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.DirectoryServices.ActiveDirectory;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace QisToolkit3.Forms.AdvancedModificationSystem
{
    /// <summary>
    /// 密码哈希的备份、临时清除与还原。
    /// 仅在 SYSTEM 权限下工作。所有操作均通过 MS-SAMR 协议完成，不直接读写 SAM 文件。
    /// </summary>
    public static class PasswordHashBackupHelper
    {
        // 空密码的 NTLM 哈希（32 个十六进制字符 = 16 字节）
        private const string EmptyNtHashHex = "31D6CFE0D16AE931B73C59D7E0C089C0";

        // 在 PasswordHashBackupHelper 类中添加 P/Invoke 声明和启用方法
        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool OpenProcessToken(IntPtr ProcessHandle, UInt32 DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, [MarshalAs(UnmanagedType.Bool)] bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, UInt32 Zero, IntPtr Null1, IntPtr Null2);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GetCurrentProcess();

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct TOKEN_PRIVILEGES
        {
            public UInt32 PrivilegeCount;
            public LUID Luid;
            public UInt32 Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LUID
        {
            public UInt32 LowPart;
            public Int32 HighPart;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

        private static void EnableBackupPrivilege()
        {
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out IntPtr tokenHandle)) // TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY
                    throw new Exception($"OpenProcessToken failed: {Marshal.GetLastWin32Error()}");

                if (!LookupPrivilegeValue(null, "SeBackupPrivilege", out LUID luid))
                    throw new Exception($"LookupPrivilegeValue failed: {Marshal.GetLastWin32Error()}");

                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = 0x00000002 // SE_PRIVILEGE_ENABLED
                };

                if (!AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                    throw new Exception($"AdjustTokenPrivileges failed: {Marshal.GetLastWin32Error()}");

                // 关闭令牌句柄
                CloseHandle(tokenHandle);
                Log.Info("[PassWord] SeBackupPrivilege 已成功启用。");
            }
            catch (Exception ex)
            {
                Log.Err($"[PassWord] 启用 SeBackupPrivilege 失败: {ex.Message}");
                throw; // 如果无法启用，后续 reg save 必然失败，直接抛出中断流程
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr hObject);

        /// <summary>
        /// 备份指定用户的当前 NTLM 哈希，返回十六进制字符串。
        /// 返回 null 表示失败（用户不存在或无法读取哈希）。
        /// </summary>
        public static string BackupNtHash(string userName)
        {
            string tempSamPath = null;
            string tempSystemPath = null;

            try
            {
                EnableBackupPrivilege();

                string tempDir = Path.GetTempPath();
                tempSamPath = Path.Combine(tempDir, $"SAM_{Guid.NewGuid()}.hive");
                tempSystemPath = Path.Combine(tempDir, $"SYSTEM_{Guid.NewGuid()}.hive");

                ExportRegistryHive("SAM", tempSamPath);
                ExportRegistryHive("SYSTEM", tempSystemPath);

                var samInfo = new FileInfo(tempSamPath);
                var systemInfo = new FileInfo(tempSystemPath);
                if (samInfo.Length < 1024 * 10 || systemInfo.Length < 1024 * 100)
                {
                    Log.Err($"[PassWord] 导出的 Hive 文件异常小 (SAM: {samInfo.Length} bytes, SYSTEM: {systemInfo.Length} bytes)，可能导出失败。");
                    return null;
                }

                // 替换点：不再使用 DSInternals.DataStore 解析，改为调用 secretsdump.py
                return ExtractHashViaSecretsDump(tempSamPath, tempSystemPath, userName);
            }
            catch (Exception ex)
            {
                Log.Err($"[PassWord] 备份哈希失败: {ex.Message}");
                return null;
            }
            finally
            {
                if (tempSamPath != null && File.Exists(tempSamPath)) File.Delete(tempSamPath);
                if (tempSystemPath != null && File.Exists(tempSystemPath)) File.Delete(tempSystemPath);
            }
        }

        private static string ExtractHashViaSecretsDump(string samPath, string systemPath, string targetUser)
        {
            // 使用用户配置的路径，并用引号包裹（防止路径中有空格）
            // FileName 如果带空格，ProcessStartInfo 会自动处理，不需要加引号
            string exePath = Qi.QisToolkit3_Datas.PythonPath;

            // Arguments 中的脚本路径要加引号
            string scriptPath = $"\"{Qi.QisToolkit3_Datas.SecretsDumpPath}\"";

            Log.Info($"[PassWord] 尝试执行: {exePath} {scriptPath}");

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{scriptPath} -sam \"{samPath}\" -system \"{systemPath}\" LOCAL",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var process = Process.Start(psi);

            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0)
            {
                Log.Err($"[PassWord] secretsdump.py 执行失败 (ExitCode={process.ExitCode})。stderr: {error}");
                return null;
            }

            // secretsdump 的本地 SAM 输出行格式：
            // UserName:RID:LMHash:NTHash:::
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                // 跳过域账户行（格式不同）和 LSA secrets 行
                if (!line.Contains(":") || line.StartsWith("[") || line.Contains(":$"))
                    continue;

                var parts = line.Split(':');
                // 本地 SAM 行至少需要 4 段：用户名、RID、LM、NT
                if (parts.Length < 4) continue;

                if (string.Equals(parts[0], targetUser, StringComparison.OrdinalIgnoreCase))
                {
                    string ntHash = parts[3].Trim();
                    if (!string.IsNullOrWhiteSpace(ntHash) && ntHash.Length == 32)
                    {
                        Log.Info($"[PassWord] 已通过 secretsdump.py 备份用户 {targetUser} 的 NT 哈希: {ntHash}");
                        return ntHash.ToUpperInvariant();
                    }
                }
            }

            Log.Err($"[PassWord] secretsdump.py 输出中未找到用户 {targetUser} 的 NT 哈希。");
            return null;
        }

        /// <summary>
        /// 使用 reg.exe 导出注册表配置单元（进程需具备 SeBackupPrivilege 或管理员权限）
        /// </summary>
        private static void ExportRegistryHive(string hiveName, string destinationPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "reg.exe",
                // /reg:64 强制使用 64 位注册表视图
                Arguments = $"save HKLM\\{hiveName} \"{destinationPath}\" /reg:64",
                UseShellExecute = false,
                CreateNoWindow = true,
                Verb = "runas"
            };
            using var process = Process.Start(psi);
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"导出注册表 {hiveName} 失败，退出码: {process.ExitCode}");
        }

        /// <summary>
        /// 将用户的 NTLM 哈希替换为空密码哈希。
        /// 调用前必须已经成功执行 BackupNtHash 并安全保存了原始哈希。
        /// </summary>
        public static bool ClearNtHash(string userName)
        {
            try
            {
                byte[] emptyHash = Convert.FromHexString(EmptyNtHashHex);

                using var samServer = new SamServer(Environment.MachineName);
                using var domain = samServer.OpenDomain(Environment.MachineName);
                using var user = domain.OpenUser(userName);

                user.SetPasswordHash(emptyHash);
                Log.Info($"[PassWord] 已将用户 {userName} 的 NT 哈希临时替换为空密码哈希。");
                return true;
            }
            catch (Exception ex)
            {
                Log.Err($"[PassWord] 清除哈希失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 将用户密码哈希还原为备份的原始值。
        /// originalHashHex 必须来自 BackupNtHash 的成功返回。
        /// </summary>
        public static bool RestoreNtHash(string userName, string originalHashHex)
        {
            if (string.IsNullOrWhiteSpace(originalHashHex))
            {
                Log.Err($"[PassWord] 还原失败：原始哈希为空。");
                return false;
            }

            try
            {
                byte[] originalHash = Convert.FromHexString(originalHashHex);

                using var samServer = new SamServer(Environment.MachineName);
                using var domain = samServer.OpenDomain(Environment.MachineName);
                using var user = domain.OpenUser(userName);

                user.SetPasswordHash(originalHash);
                Log.Info($"[PassWord] 已将用户 {userName} 的 NT 哈希还原为备份值。");
                return true;
            }
            catch (Exception ex)
            {
                Log.Err($"[PassWord] 还原哈希失败: {ex.Message}");
                return false;
            }
        }

        private static string FindPythonPath()
        {
            // 1. 尝试从注册表 App Paths 查找 (适用于官方安装包)
            string appPath = GetAppPathFromRegistry("python.exe");
            if (!string.IsNullOrEmpty(appPath) && File.Exists(appPath)) return appPath;

            // 2. 尝试从 PythonCore 注册表项查找
            string regPath = GetPythonFromPythonCoreRegistry();
            if (!string.IsNullOrEmpty(regPath) && File.Exists(regPath)) return regPath;

            // 3. 尝试从系统环境变量 PATH 中查找
            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                foreach (var path in pathEnv.Split(';'))
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    try
                    {
                        string fullPath = Path.Combine(path.Trim(), "python.exe");
                        if (File.Exists(fullPath)) return fullPath;
                    }
                    catch { /* 忽略无效路径 */ }
                }
            }

            // 4. 尝试常见默认安装路径 (兜底)
            string[] commonPaths = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Python\Python311\python.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Python\Python310\python.exe"),
                @"C:\Python311\python.exe",
                @"C:\Python310\python.exe"
            };
            foreach (var p in commonPaths)
            {
                if (File.Exists(p)) return p;
            }

            return "python"; // 如果都找不到，返回默认的 "python"，让系统去尝试
        }

        // 辅助方法：查 App Paths
        private static string GetAppPathFromRegistry(string exeName)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
                return key?.GetValue(null)?.ToString()?.Trim('"');
            }
            catch { return null; }
        }

        // 辅助方法：查 Python 安装注册表
        private static string GetPythonFromPythonCoreRegistry()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Python\PythonCore");
                if (key != null)
                {
                    // 获取最新版本（通常是排序后的最后一个）
                    var versions = key.GetSubKeyNames().OrderByDescending(v => v).ToList();
                    foreach (var version in versions)
                    {
                        using var installPathKey = key.OpenSubKey($@"{version}\InstallPath");
                        string path = installPathKey?.GetValue(null)?.ToString();
                        if (!string.IsNullOrEmpty(path))
                        {
                            string exePath = Path.Combine(path, "python.exe");
                            if (File.Exists(exePath)) return exePath;
                        }
                    }
                }
            }
            catch { /* 忽略 */ }
            return null;
        }
    }
}
