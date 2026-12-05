using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using HistoryVulcan.Core.Commands;
using HistoryVulcan.Core.Logging;
using HistoryVulcan.Services.Modules;

namespace HistoryVulcan.Services.Nodes;

/// <summary>Owns independently reconnecting, mutually authenticated node links.</summary>
internal sealed class NodeService : IAsyncDisposable
{
    private readonly string _root;
    private readonly CommandBus _bus;
    private readonly ModuleHost _modules;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private sealed record LinkWorker(CancellationTokenSource Stop, Task Completion);
    private readonly Dictionary<string, LinkWorker> _links = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NodeLink> _configured = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _connectionChange = new(1, 1);
    private readonly SemaphoreSlim _pairing = new(1, 1);
    private X509Certificate2? _certificate;
    internal NodeRuntime? Runtime { get; private set; }
    internal NodeIdentity Identity { get; private set; }
    internal string? LastError => Runtime?.LastError;
    internal bool Running { get; private set; }
    private string OptionsPath => Path.Combine(_root, "options.json");
    private string PausedPath => Path.Combine(_root, "paused-peers.json");

    internal NodeService(string dataRoot, CommandBus bus, ModuleHost modules)
    {
        _root = Path.Combine(dataRoot, "Nodes");
        _bus = bus;
        _modules = modules;
        Identity = NodeIdentity.Load(_root);
    }

    internal object PairingIdentity()
    {
        _certificate ??= NodeCertificateStore.Load(_root, Identity.NodeId);
        return new { Identity.NodeId, Identity.LogicalHostId, certificateHash = NodeTlsTransport.Fingerprint(_certificate) };
    }

    internal void Configure(NodeOptions options, bool? syncPackages = null, bool adoptLocal = false)
    {
        NodeIdentity.ValidateId(options.LogicalHostId);
        var link = options.PrimaryLink();
        ValidateLink(link);
        foreach (var id in options.Members) NodeIdentity.ValidateId(id);
        lock (_gate)
        {
            var existing = File.Exists(OptionsPath);
            if (!existing)
            {
                if (!adoptLocal && _modules.Modules.Count > 0)
                    throw new InvalidOperationException("首次配对前需为已装载模块分配归属。");
                var ownership = new ModuleOwnershipLedger(_root);
                if (ownership.Read().Length > 0 && Identity.LogicalHostId != options.LogicalHostId)
                    throw new InvalidOperationException("已有归属历史，不能更换逻辑宿主。");
                Identity = Identity with { LogicalHostId = options.LogicalHostId };
                options = options with { SyncPackages = syncPackages ?? options.SyncPackages };
                ValidateOptions(options);
                if (adoptLocal)
                {
                    var modules = _modules.Modules.Where(module => module.Attached).ToArray();
                    foreach (var module in modules)
                    {
                        var state = ownership.State(module.ModuleName);
                        if (state.Heads.Length == 0)
                            ownership.Decide(module.ModuleName, Identity.NodeId, Identity.NodeId, [], "ssh-adopt-local");
                        else if (state.Conflict || state.OwnerNodeId != Identity.NodeId)
                            throw new InvalidOperationException("本机模块的装载与已有归属不一致。");
                    }
                }
                NodeStateFile.Update(Path.Combine(_root, "identity.json"), () => Identity, _ => Identity);
            }
            var saved = NodeStateFile.Update(OptionsPath, () => options, current =>
            {
                if (current.LogicalHostId != options.LogicalHostId)
                    throw new InvalidOperationException("追加配对必须使用现有逻辑宿主。");
                if (existing && options.PreloadDirectory != null && options.PreloadDirectory != current.PreloadDirectory)
                    throw new InvalidOperationException("追加配对不能变更预装载目录。");
                var match = current.Links().SingleOrDefault(item => item.Peer.NodeId == link.Peer.NodeId);
                if (match != null && (match.Peer != link.Peer || match.Ssh != link.Ssh || match.ListenAddress != link.ListenAddress
                    || match.ListenPort != link.ListenPort || (syncPackages.HasValue && match.SyncPackages != syncPackages)))
                    throw new InvalidOperationException("该节点已经登记；端点或证书变更须另行安排维护。");
                var updated = current with
                {
                    AdditionalLinks = match == null
                        ? [.. current.AdditionalLinks, link with { SyncPackages = syncPackages ?? false }]
                        : current.AdditionalLinks,
                    Members = current.Members.Concat(options.Members).Distinct(StringComparer.Ordinal).ToArray(),
                };
                ValidateOptions(updated);
                return updated;
            });
            if (Running) StartRuntime(saved);
        }
    }

    internal void Start()
    {
        lock (_gate)
        {
            Running = true;
            if (File.Exists(OptionsPath))
                StartRuntime(NodeStateFile.Read<NodeOptions>(OptionsPath, () => throw new InvalidDataException("未配置配对。")));
        }
    }

    private void ValidateLink(NodeLink link)
    {
        NodeIdentity.ValidateId(link.Peer.NodeId);
        PackageArtifactStore.ValidateHash(link.Peer.CertificateHash);
        if (link.Peer.NodeId == Identity.NodeId || !IPAddress.TryParse(link.ListenAddress, out _)
            || link.ListenPort is < 0 or > 65535 || link.Peer.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(link.Peer.Host)
            || link.Label is { Length: > 80 })
            throw new InvalidDataException("配对地址、标签或节点身份无效。");
        link.Ssh?.Validate();
    }

    private void ValidateOptions(NodeOptions options)
    {
        var links = options.Links().ToArray();
        if (links.Length > 32 || options.Members.Length > 64)
            throw new InvalidDataException("配对节点超出容量。");
        foreach (var link in links) ValidateLink(link);
        if (links.Select(link => link.Peer.NodeId).Distinct(StringComparer.Ordinal).Count() != links.Length)
            throw new InvalidDataException("配对节点身份重复。");
        var listeners = links.Where(link => link.ListenPort > 0);
        if (listeners.GroupBy(link => link.ListenPort).Any(group => group.Count() > 1))
            throw new InvalidDataException("每个监听节点必须使用不同的本机端口。");
        foreach (var id in options.Members) NodeIdentity.ValidateId(id);
    }

    private void StartRuntime(NodeOptions options)
    {
        ValidateOptions(options);
        if (options.LogicalHostId != Identity.LogicalHostId) throw new InvalidDataException("节点配置与逻辑身份不一致。");
        _certificate ??= NodeCertificateStore.Load(_root, Identity.NodeId);
        if (Runtime == null)
        {
            PackageArtifactStore? preload = null;
            if (!string.IsNullOrWhiteSpace(options.PreloadDirectory))
            {
                var path = Path.GetFullPath(options.PreloadDirectory);
                var modulesPath = Path.GetFullPath(_modules.ModulesDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if ((path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).StartsWith(modulesPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("预装载区不能位于 Modules 发现目录内。");
                preload = new PackageArtifactStore(path);
            }
            Runtime = new NodeRuntime(_bus, _modules, Identity, Array.Empty<string>(), _root, Path.Combine(_root, "Cache"));
            Runtime.PreloadStore = preload;
        }
        var links = options.Links().ToArray();
        foreach (var id in options.Members.Concat(links.Select(link => link.Peer.NodeId))) Runtime.AddMember(id);
        var newLinks = links.Where(link => !_configured.ContainsKey(link.Peer.NodeId)).ToArray();
        foreach (var link in newLinks)
        {
            _configured.Add(link.Peer.NodeId, link);
            Runtime.AddPeer(link.Peer.NodeId, link.Label, link.SyncPackages);
        }
        if (newLinks.Length == 0) return;
        var paused = NodeStateFile.Read(PausedPath, () => Array.Empty<string>());
        foreach (var link in newLinks)
        {
            var enabled = !paused.Contains(link.Peer.NodeId, StringComparer.Ordinal);
            Runtime.SetEnabled(link.Peer.NodeId, enabled);
            if (enabled) StartLink(link);
        }
    }

    private void StartLink(NodeLink link)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        using (ExecutionContext.SuppressFlow())
            _links.Add(link.Peer.NodeId, new LinkWorker(stop, Task.Run(() => RunAsync(link, stop.Token))));
    }

    internal async Task SetConnectionAsync(string nodeId, bool enabled, CancellationToken cancellation)
    {
        await _connectionChange.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            LinkWorker? previous = null;
            lock (_gate)
            {
                if (!Running || Runtime == null || !_configured.TryGetValue(nodeId, out var link))
                    throw new InvalidOperationException("对端节点尚未登记。");
                NodeStateFile.Update(PausedPath, () => Array.Empty<string>(), items => enabled
                    ? items.Where(id => id != nodeId).ToArray()
                    : items.Append(nodeId).Distinct(StringComparer.Ordinal).ToArray());
                Runtime.SetEnabled(nodeId, enabled);
                if (enabled && _links.TryGetValue(nodeId, out var completed) && completed.Completion.IsCompleted)
                {
                    _links.Remove(nodeId);
                    completed.Stop.Dispose();
                }
                if (enabled && !_links.ContainsKey(nodeId)) StartLink(link);
                if (!enabled && _links.Remove(nodeId, out previous)) previous.Stop.Cancel();
            }
            if (previous != null)
            {
                await previous.Completion.ConfigureAwait(false);
                previous.Stop.Dispose();
            }
        }
        finally { _connectionChange.Release(); }
    }

    internal async Task EnsureConnectedAsync(string nodeId, CancellationToken cancellation)
    {
        if (nodeId == "local" || nodeId == Identity.NodeId || Runtime?.IsConnected(nodeId) == true) return;
        await SetConnectionAsync(nodeId, true, cancellation).ConfigureAwait(false);
        var until = Environment.TickCount64 + 18000;
        while (Environment.TickCount64 < until)
        {
            if (Runtime?.IsConnected(nodeId) == true) return;
            await Task.Delay(250, cancellation).ConfigureAwait(false);
        }
        throw new InvalidOperationException("目标设备尚未连通，请检查设备是否在线及配对设置。");
    }

    internal async Task<string> PairSshAsync(NodeSshEndpoint endpoint, string? label, CancellationToken cancellation)
    {
        await _pairing.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!Running) throw new InvalidOperationException("SSH 配对须由正在运行的宿主发起。");
            var remote = await NodeSsh.IdentityAsync(endpoint, cancellation).ConfigureAwait(false);
            var local = Identity;
            if (remote.NodeId == local.NodeId)
                throw new InvalidOperationException("SSH 已指向当前 Vulcan 节点。");
            if (remote.LogicalHostId != remote.NodeId && remote.LogicalHostId != local.LogicalHostId)
                throw new InvalidOperationException("目标节点已属于其他逻辑宿主。");
            NodeLink? existing;
            lock (_gate) _configured.TryGetValue(remote.NodeId, out existing);
            if (existing != null)
            {
                if (!remote.CertificateHash.Equals(existing.Peer.CertificateHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("目标节点证书已变化，请核对原配对。");
            }
            else
            {
                var options = new NodeOptions(local.LogicalHostId, "127.0.0.1", 0,
                    new NodePeer(remote.NodeId, remote.CertificateHash, "127.0.0.1", endpoint.Port))
                {
                    Ssh = endpoint,
                    Label = string.IsNullOrWhiteSpace(label) ? endpoint.Alias : label,
                };
                ValidateLink(options.PrimaryLink());
                var certificate = _certificate ??= NodeCertificateStore.Load(_root, local.NodeId);
                await NodeSsh.ConfigureAsync(endpoint, local, NodeTlsTransport.Fingerprint(certificate),
                    Runtime?.MemberIds ?? [], cancellation).ConfigureAwait(false);
                Configure(options, syncPackages: false, adoptLocal: true);
            }
            await EnsureConnectedAsync(remote.NodeId, cancellation).ConfigureAwait(false);
            return remote.NodeId;
        }
        finally { _pairing.Release(); }
    }

    private async Task RunAsync(NodeLink options, CancellationToken stop)
    {
        TcpListener? listener = null;
        try
        {
            if (options.ListenPort != 0)
            {
                listener = new TcpListener(IPAddress.Parse(options.ListenAddress), options.ListenPort);
                listener.Start(4);
            }
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    System.Net.Security.SslStream stream;
                    if (listener != null)
                    {
                        var client = await listener.AcceptTcpClientAsync(stop).ConfigureAwait(false);
                        handshake.CancelAfter(TimeSpan.FromSeconds(10));
                        stream = await NodeTlsTransport.AcceptAsync(client, options.Peer, _certificate!, handshake.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        handshake.CancelAfter(TimeSpan.FromSeconds(14));
                        if (options.Ssh is { } ssh)
                        {
                            var transport = await NodeSsh.OpenAsync(ssh, handshake.Token).ConfigureAwait(false);
                            stream = await NodeTlsTransport.ConnectAsync(transport, options.Peer, _certificate!, handshake.Token).ConfigureAwait(false);
                        }
                        else
                            stream = await NodeTlsTransport.ConnectAsync(options.Peer, _certificate!, handshake.Token).ConfigureAwait(false);
                    }
                    await using var authenticated = stream;
                    await using var connection = Runtime!.Attach(options.Peer.NodeId, authenticated);
                    await RunSessionAsync(options.Peer.NodeId, connection, stop).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    var error = "节点连接或同步失败：" + ex.GetType().Name;
                    Runtime!.SetError(options.Peer.NodeId, error);
                    _bus.Log.Warn("node", $"{options.Peer.NodeId} {error}：{ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(3), stop).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var error = "节点监听失败：" + ex.GetType().Name;
            Runtime!.SetError(options.Peer.NodeId, error);
        }
        finally { listener?.Stop(); }
    }

    private async Task RunSessionAsync(string peerId, NodeConnection connection, CancellationToken stop)
    {
        var runtime = Runtime!;
        await runtime.ExchangeSnapshotAsync(peerId, stop).ConfigureAwait(false);
        runtime.SetError(peerId, null);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var maintenance = MaintainPlacementAndPackagesAsync(peerId, connection, session.Token);
        try
        {
            while (connection.Connected && !stop.IsCancellationRequested)
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(3), session.Token);
                if (await Task.WhenAny(connection.Completion, delay, maintenance).ConfigureAwait(false) != delay)
                    break;
                stop.ThrowIfCancellationRequested();
                await runtime.ExchangeSnapshotAsync(peerId, stop).ConfigureAwait(false);
            }
        }
        finally
        {
            session.Cancel();
            try { await maintenance.ConfigureAwait(false); }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
        }
    }

    private async Task MaintainPlacementAndPackagesAsync(string peerId, NodeConnection connection, CancellationToken stop)
    {
        string? lastFailure = null;
        while (connection.Connected && !stop.IsCancellationRequested)
        {
            try
            {
                await Runtime!.SynchronizePlacementAsync(peerId, stop).ConfigureAwait(false);
                await Runtime.SynchronizePackagesAsync(peerId, stop).ConfigureAwait(false);
                lastFailure = null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                if (!connection.Connected || stop.IsCancellationRequested) return;
                if (lastFailure != ex.Message)
                    _bus.Log.Warn("node", $"{peerId} 节点包或装载同步待重试：{ex.Message}");
                lastFailure = ex.Message;
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stop).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        LinkWorker[] links;
        lock (_gate)
        {
            Running = false;
            _stop.Cancel();
            links = _links.Values.ToArray();
        }
        await Task.WhenAll(links.Select(link => link.Completion)).ConfigureAwait(false);
        foreach (var link in links) link.Stop.Dispose();
        if (Runtime != null) await Runtime.DisposeAsync().ConfigureAwait(false);
        _certificate?.Dispose();
    }
}
