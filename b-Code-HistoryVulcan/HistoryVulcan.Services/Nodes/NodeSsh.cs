using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HistoryVulcan.Services.Nodes;

internal sealed record NodeSshEndpoint(string Alias, string Kind, int Port, string Container = "historyvulcan")
{
    internal void Validate()
    {
        if (!IsName(Alias))
            throw new InvalidDataException("请输入 OpenSSH 配置中的主机名或别名。");
        if (Kind is not ("docker" or "linux" or "windows") || Port is < 1 or > 65535)
            throw new InvalidDataException("Vulcan 部署类型或节点端口无效。");
        if (!IsName(Container)) throw new InvalidDataException("Docker 容器名无效。");
    }

    private static bool IsName(string name) => name.Length is >= 1 and <= 100 && char.IsAsciiLetterOrDigit(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}

internal sealed record NodeSshIdentity(string NodeId, string LogicalHostId, string CertificateHash);

/// <summary>Uses the current user's OpenSSH trust and a fixed remote Vulcan CLI entry point.</summary>
internal static class NodeSsh
{
    internal static async Task<NodeSshIdentity> IdentityAsync(NodeSshEndpoint endpoint, CancellationToken cancellation)
    {
        var reply = await CliAsync(endpoint, "vulcan.node.identity", cancellation).ConfigureAwait(false);
        var identity = reply.GetProperty("data").Deserialize<NodeSshIdentity>(NodeStateFile.Json)
            ?? throw new InvalidDataException("SSH 对端没有返回 Vulcan 节点身份。");
        NodeIdentity.ValidateId(identity.NodeId);
        NodeIdentity.ValidateId(identity.LogicalHostId);
        PackageArtifactStore.ValidateHash(identity.CertificateHash);
        return identity;
    }

    internal static async Task ConfigureAsync(NodeSshEndpoint endpoint, NodeIdentity local, string fingerprint,
        IEnumerable<string> members, CancellationToken cancellation)
    {
        NodeIdentity.ValidateId(local.NodeId);
        NodeIdentity.ValidateId(local.LogicalHostId);
        PackageArtifactStore.ValidateHash(fingerprint);
        var enrolled = members.Where(id => id != local.NodeId).ToArray();
        foreach (var id in enrolled) NodeIdentity.ValidateId(id);
        var listen = endpoint.Kind == "docker" ? "0.0.0.0" : "127.0.0.1";
        var command = $"vulcan.node.configure group={local.LogicalHostId} peer={local.NodeId} fingerprint={fingerprint}"
            + $" host=127.0.0.1 port={endpoint.Port} listen={listen} listenPort={endpoint.Port} syncPackages=false";
        if (enrolled.Length > 0)
            command += " members=" + string.Join(',', enrolled);
        await CliAsync(endpoint, command, cancellation, approve: true).ConfigureAwait(false);
    }

    private static async Task<JsonElement> CliAsync(NodeSshEndpoint endpoint, string command, CancellationToken cancellation, bool approve = false)
    {
        endpoint.Validate();
        var arguments = "--runtime --format json " + (approve ? "--approve " : "") + command;
        var remote = endpoint.Kind switch
        {
            "docker" => "docker exec " + endpoint.Container + " /opt/historyvulcan/HistoryVulcan.Cli " + arguments,
            "linux" => "if [ \"$(id -un)\" = root ]; then runuser -u historyvulcan -- env HISTORYVULCAN_LAB_ROOT=/var/lib/historyvulcan TMPDIR=/run/historyvulcan /opt/historyvulcan/HistoryVulcan.Cli "
                + arguments + "; else env HISTORYVULCAN_LAB_ROOT=/var/lib/historyvulcan TMPDIR=/run/historyvulcan /opt/historyvulcan/HistoryVulcan.Cli " + arguments + "; fi",
            _ => "powershell -NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(
                "$cli = $env:HISTORYVULCAN_CLI_PATH; if (!$cli) { $cli = (Get-Command HistoryVulcan.Cli.exe -ErrorAction Stop).Source }; & $cli "
                + arguments + "; exit $LASTEXITCODE")),
        };
        var (code, stdout) = await RunAsync(endpoint, remote, cancellation).ConfigureAwait(false);
        if (stdout.Length == 0)
            throw new IOException("SSH 未取得 Vulcan 回执。请确认主机密钥已信任、密钥登录可用，且远端宿主已运行。");
        using var document = JsonDocument.Parse(stdout);
        var reply = document.RootElement;
        if (code != 0 || !reply.GetProperty("success").GetBoolean())
        {
            var error = reply.TryGetProperty("diagnostics", out var diagnostics) && diagnostics.ValueKind == JsonValueKind.Array
                ? diagnostics.EnumerateArray().FirstOrDefault().ToString() : "";
            throw new InvalidOperationException("远端 Vulcan 操作失败。" + (error.Length <= 400 ? error : error[..400]));
        }
        return reply.Clone();
    }

    internal static async Task<Stream> OpenAsync(NodeSshEndpoint endpoint, CancellationToken cancellation)
    {
        endpoint.Validate();
        var address = "127.0.0.1";
        if (endpoint.Kind == "docker")
        {
            var (code, output) = await RunAsync(endpoint,
                "docker inspect --type container --format '{{range .NetworkSettings.Networks}}{{println .IPAddress}}{{end}}' " + endpoint.Container,
                cancellation).ConfigureAwait(false);
            var ip = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(text => IPAddress.TryParse(text, out var parsed) ? parsed : null)
                .FirstOrDefault(item => item?.AddressFamily == AddressFamily.InterNetwork);
            if (code != 0 || ip == null) throw new IOException("SSH 未能定位该 Vulcan 容器的 IPv4 地址。");
            address = ip.ToString();
        }
        return new SshStream(Start(endpoint, ["-W", $"{address}:{endpoint.Port}"], null));
    }

    private static async Task<(int Code, string Output)> RunAsync(NodeSshEndpoint endpoint, string command,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var process = Start(endpoint, [], command);
        using var stop = timeout.Token.Register(() => Stop(process));
        var error = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        var output = new char[16384];
        var size = 0;
        while (size < output.Length)
        {
            var read = await process.StandardOutput.ReadAsync(output.AsMemory(size), timeout.Token).ConfigureAwait(false);
            if (read == 0) break;
            size += read;
        }
        if (size == output.Length)
        {
            Stop(process);
            throw new InvalidDataException("SSH 回执过长。");
        }
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        await error.ConfigureAwait(false);
        return (process.ExitCode, new string(output, 0, size).Trim());
    }

    private static Process Start(NodeSshEndpoint endpoint, string[] options, string? command)
    {
        var path = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe") : "/usr/bin/ssh";
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        string[] security = ["-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "-o", "UpdateHostKeys=no",
            "-o", "PreferredAuthentications=publickey", "-o", "ConnectTimeout=8", "-o", "ServerAliveInterval=10",
            "-o", "ServerAliveCountMax=2", "-o", "ClearAllForwardings=yes", "-o", "ControlMaster=no"];
        foreach (var arg in security.Concat(options).Append(endpoint.Alias))
            start.ArgumentList.Add(arg);
        if (command != null) start.ArgumentList.Add(command);
        return Process.Start(start) ?? throw new IOException("无法启动 OpenSSH。");
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
    }

    private sealed class SshStream : Stream
    {
        private readonly Process _process;
        private readonly Stream _input;
        private readonly Stream _output;
        private readonly Task _stderr;
        private int _closed;

        internal SshStream(Process process)
        {
            _process = process;
            _input = process.StandardOutput.BaseStream;
            _output = process.StandardInput.BaseStream;
            _stderr = process.StandardError.BaseStream.CopyToAsync(Null);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) { _output.Write(buffer, offset, count); _output.Flush(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _input.ReadAsync(buffer, cancellationToken);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _output.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        public override void Flush() => _output.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _output.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
            {
                Stop(_process);
                _output.Dispose();
                _input.Dispose();
                _process.Dispose();
            }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            Dispose();
            try { await _stderr.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
    }
}
