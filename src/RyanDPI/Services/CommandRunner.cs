using System.Diagnostics;
using System.Text;

namespace RyanDPI.Services
{
    public readonly record struct CommandResult(int ExitCode, string StdOut, string StdErr)
    {
        public string CombinedOutput => string.IsNullOrEmpty(StdErr)
            ? StdOut
            : string.IsNullOrEmpty(StdOut) ? StdErr : $"{StdOut}\n{StdErr}";
    }

    public static class CommandRunner
    {
        public static CommandResult Run(string fileName, string arguments, int timeoutMs = 45000, string? workingDirectory = null)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            return ExecuteStartInfo(startInfo, timeoutMs);
        }

        /// <summary>
        /// Executes a process using ProcessStartInfo.ArgumentList so file paths containing spaces,
        /// Unicode, or Cyrillic characters (e.g. C:\Users\KDFX Modes\...) are ALWAYS quoted safely by .NET.
        /// </summary>
        public static CommandResult RunArgs(
            string fileName,
            IEnumerable<string> arguments,
            int timeoutMs = 45000,
            string? workingDirectory = null)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            return ExecuteStartInfo(startInfo, timeoutMs);
        }

        /// <summary>
        /// Safely formats an executable path and arguments for sc.exe binPath="..." (escapes internal quotes
        /// and strips trailing backslashes that would otherwise escape the closing quote).
        /// Works cleanly with spaces, Unicode, and Cyrillic user profile paths.
        /// </summary>
        public static string BuildScBinPath(string exePath, params string[] arguments)
        {
            static string EscapeForScToken(string raw)
            {
                var cleaned = (raw ?? string.Empty).Trim().TrimEnd('\\');
                return $"\\\"{cleaned.Replace("\"", "\\\"")}\\\"";
            }

            var sb = new StringBuilder();
            sb.Append(EscapeForScToken(exePath));
            foreach (var arg in arguments)
            {
                if (string.IsNullOrWhiteSpace(arg)) continue;
                sb.Append(' ');
                // Flag tokens like --service-vpn stay unquoted; paths/values with spaces or non-ASCII get escaped quotes
                bool needsQuotes = arg.Any(c => char.IsWhiteSpace(c) || c == '"' || c == '\\' || c > 127);
                sb.Append(needsQuotes ? EscapeForScToken(arg) : arg);
            }
            return sb.ToString();
        }

        private static CommandResult ExecuteStartInfo(ProcessStartInfo startInfo, int timeoutMs)
        {
            try
            {
                using var process = new Process { StartInfo = startInfo };
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                process.OutputDataReceived += (_, e) =>
                {
                    if (e.Data != null) stdout.AppendLine(e.Data);
                };
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null) stderr.AppendLine(e.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                if (!process.WaitForExit(timeoutMs))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return new CommandResult(-1, stdout.ToString().Trim(), "Command timed out.");
                }

                // Ensure async output buffers drain completely
                process.WaitForExit();
                return new CommandResult(process.ExitCode, stdout.ToString().Trim(), stderr.ToString().Trim());
            }
            catch (Exception ex)
            {
                return new CommandResult(-1, string.Empty, ex.Message);
            }
        }

        public static CommandResult RunPowerShell(string script, int timeoutMs = 45000)
        {
            var bytes = Encoding.Unicode.GetBytes(script);
            var encoded = Convert.ToBase64String(bytes);
            return RunArgs("powershell.exe",
                new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded },
                timeoutMs);
        }
    }
}
