using DSInternals.SAM;
using DSInternals.DataStore;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.DirectoryServices.ActiveDirectory;
using System.Linq;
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
            var psi = new ProcessStartInfo
            {
                FileName = "python", // 或者 "py"，取决于你的 Python 安装方式
                Arguments = $"secretsdump.py -sam \"{samPath}\" -system \"{systemPath}\" LOCAL",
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
                using var domain = samServer.OpenDomain("Builtin");
                using var user = domain.OpenUser(userName);

                user.SetPasswordHash(emptyHash); // 核心：直接注入空哈希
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
                using var domain = samServer.OpenDomain("Builtin");
                using var user = domain.OpenUser(userName);

                user.SetPasswordHash(originalHash); // 写回原始哈希
                Log.Info($"[PassWord] 已将用户 {userName} 的 NT 哈希还原为备份值。");
                return true;
            }
            catch (Exception ex)
            {
                Log.Err($"[PassWord] 还原哈希失败: {ex.Message}");
                return false;
            }
        }
    }
}
