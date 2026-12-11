using System.Text;
using System.Text.Json;
using HistoryVulcan.Services;

namespace HistoryVulcan.ServiceHost;

internal sealed class HostProcessLog(string appName, string version)
{
    private readonly object _gate = new();
    private readonly string _fileName = FormattableString.Invariant(
        $"host-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss.fffffff}-{Environment.ProcessId}.jsonl");

    internal void Write(
        string eventName,
        int? exitCode = null,
        string? reason = null,
        object? exception = null,
        bool? terminating = null)
    {
        try
        {
            var paths = new AppPaths(appName, createModulesDirectory: false);
            var directory = Path.Combine(paths.Root, "service", "logs");
            var line = JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.UtcNow,
                pid = Environment.ProcessId,
                version,
                @event = eventName,
                exitCode,
                reason,
                terminating,
                exception = exception?.ToString(),
            });
            var bytes = Encoding.UTF8.GetBytes(line + "\n");

            lock (_gate)
            {
                Directory.CreateDirectory(directory);
                using var file = new FileStream(Path.Combine(directory, _fileName), FileMode.Append,
                    FileAccess.Write, FileShare.Read);
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
        }
        catch (Exception)
        {
            // 诊断文件不可写时，保留原来的退出码或让原始异常继续传播。
        }
    }
}
