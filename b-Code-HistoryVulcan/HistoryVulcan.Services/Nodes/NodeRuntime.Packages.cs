using System.Text.Json;
using HistoryVulcan.Services.Modules;

namespace HistoryVulcan.Services.Nodes;

internal sealed record PackageTransferStart(PackageArtifact Artifact);
internal sealed record NodeInstallCall(string CallId, PackageArtifact Artifact, string OwnershipHead, bool RecoverOnly = false);
internal sealed record PackageDelivery(
    PackageArtifact Artifact, string Target, string[] PendingSync, bool Cached, bool Preloaded,
    NodeInstallation? Installation, string? Error)
{
    public bool Success => Error == null && (Target == "preload" ? Preloaded : Installation is { Installed: true, Attached: true, Error: null });
}

internal sealed partial class NodeRuntime
{
    private readonly SemaphoreSlim _delivery = new(1, 1);
    internal PackageArtifactStore? PreloadStore { get; set; }

    internal async Task<PackageDelivery> DeliverAsync(
        string path, string? target, Func<string, bool> approve, CancellationToken cancellation = default)
    {
        await _delivery.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var artifact = await _cache.ImportAsync(path, cancellation).ConfigureAwait(false);
            Remember(artifact);
            var state = _ownership.State(artifact.Module);
            target = string.IsNullOrWhiteSpace(target) ? state.OwnerNodeId ?? _identity.NodeId : target;
            if (target == "local")
                target = _identity.NodeId;
            if (state.Conflict)
                return new PackageDelivery(artifact, target, [], true, false, null, "装载归属存在冲突，请先明确归属。");
            var destination = FindPeer(target);
            if (target != "preload" && target != _identity.NodeId && destination == null)
                return new PackageDelivery(artifact, target, [], true, false, null, "目标节点未登记。");
            if (target != "preload" && UnownedInstanceNode(artifact.Module) is { } node)
                return new PackageDelivery(artifact, target, [], true, false, null,
                    $"{node} 仍在运行未纳入归属账本的 {artifact.Module}，请先统一宿主版本和运行归属。");
            if (target != "preload" && state.OwnerNodeId != null && state.OwnerNodeId != target)
                return new PackageDelivery(artifact, target, [], true, false, null, "更换运行节点属于迁移，不能通过发布直接修改归属。");
            var preloaded = false;
            if (PreloadStore != null)
            {
                await using var content = File.OpenRead(_cache.PathFor(artifact.Hash));
                await PreloadStore.ImportAsync(content, artifact.Hash, cancellation).ConfigureAwait(false);
                preloaded = true;
            }
            if (target == "preload" && !preloaded)
                return new PackageDelivery(artifact, target, [], true, false, null, "预装载区尚未配置。");

            // Other peers replicate this cached artifact on their own links.
            var pending = _peers.Values.Where(peer => peer != destination && peer.SyncPackages && !peer.Artifacts.Contains(artifact))
                .Select(peer => peer.Id).Order(StringComparer.Ordinal).ToList();
            if (destination is { Connected: false })
                pending.Add(destination.Id);
            else if (destination != null)
            {
                try { await PushPackageAsync(destination, artifact, cancellation).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    pending.Add(destination.Id);
                }
            }
            if (target == "preload")
                return new PackageDelivery(artifact, target, pending.ToArray(), true, true, null, null);
            if (destination != null && pending.Contains(destination.Id, StringComparer.Ordinal))
                return new PackageDelivery(artifact, target, pending.ToArray(), true, preloaded, null, "目标节点交付未完成；未改成本机部署。");
            if (!approve($"确认将 {artifact.Module} {artifact.Version} 装载到节点 {target}？"))
                return new PackageDelivery(artifact, target, pending.ToArray(), true, preloaded, null, "用户未批准目标安装。");
            if (state.Heads.Length == 0)
            {
                _ownership.Decide(artifact.Module, target, _identity.NodeId, [], "initial-install");
                state = _ownership.State(artifact.Module);
            }
            if (destination is { Connected: true })
                await ExchangeSnapshotAsync(destination, cancellation).ConfigureAwait(false);
            NodeInstallation installation;
            if (target == _identity.NodeId)
            {
                installation = InstallLocal(artifact, state.Heads.Single(),
                    requireData: _peers.Values.Any(peer => peer.Connected && peer.SharedChunkTransfers));
            }
            else
            {
                var id = Guid.NewGuid().ToString("N");
                var installCall = new NodeInstallCall(id, artifact, state.Heads.Single());
                destination!.InstallApprovals[id] = installCall;
                try
                {
                    installation = Decode<NodeInstallation>(await destination.RequestAsync("package.install",
                        installCall, cancellation).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException)
                {
                    return new PackageDelivery(artifact, target, pending.ToArray(), true, preloaded, null,
                        "目标安装结果未知；可按同一制品重新核对。" + ex.Message);
                }
                finally { destination.InstallApprovals.TryRemove(id, out _); }
            }
            if (destination is { Connected: true })
                await ExchangeSnapshotAsync(destination, cancellation).ConfigureAwait(false);
            return new PackageDelivery(artifact, target, pending.ToArray(), true, preloaded, installation, installation.Error);
        }
        finally { _delivery.Release(); }
    }

    private NodeInstallation InstallLocal(PackageArtifact artifact, string ownershipHead,
        bool requireData = false, bool recoverOnly = false)
    {
        var state = _ownership.State(artifact.Module);
        var cached = _cache.Inspect(artifact.Hash);
        if (cached != artifact)
            throw new InvalidDataException("交付制品元数据与缓存不一致。");
        if (state.Conflict || state.OwnerNodeId != _identity.NodeId || !state.Heads.Contains(ownershipHead))
            return new NodeInstallation(artifact.Module, artifact.Version, artifact.Hash, _identity.NodeId,
                "", false, false, 0, "目标归属已改变，拒绝安装。");
        if (requireData && !Moved(artifact.Module + "\n" + ownershipHead))
        {
            var head = RequireHead(artifact.Module, ownershipHead, state);
            // 仅当数据来源节点当前在线并启用分块续传时等待同步；离线来源不阻断在线节点继续交付，重连后再补同步。
            if (head.Reason == "migrate" && DataSource(head) is { } source
                && FindPeer(source) is { Connected: true, SharedChunkTransfers: true })
                return new NodeInstallation(artifact.Module, artifact.Version, artifact.Hash, _identity.NodeId,
                    "", false, false, 0, "模块数据尚未传完，待同步完成后装载。");
        }
        // 迁入前对端会先撤下实例，撤下期间禁止装载。归属已经核对为本节点后，这次安装就是落点。
        _suspended.TryRemove(artifact.Module, out _);
        var current = _modules.Modules.FirstOrDefault(item => item.ModuleName == artifact.Module);
        if (current is { Attached: true } && current.PackageHash == artifact.Hash)
            return new NodeInstallation(artifact.Module, artifact.Version, artifact.Hash, _identity.NodeId,
                current.InstanceId, true, true, current.CommandCount, null);
        var result = _modules.InstallPackage(_cache.PathFor(artifact.Hash), recoverOnly);
        var module = _modules.Modules.FirstOrDefault(item => item.ModuleName.Equals(artifact.Module, StringComparison.OrdinalIgnoreCase));
        var attached = result.Success && module is { Attached: true } && module.Version == artifact.Version
            && module.PackageHash == artifact.Hash && module.InstanceId.Length > 0;
        return new NodeInstallation(artifact.Module, artifact.Version, artifact.Hash, _identity.NodeId,
            module?.InstanceId ?? "", result.Success, attached, module?.CommandCount ?? 0,
            attached ? null : result.Success ? "安装已返回，但未证实目标实例附着。" : result.Message);
    }

    private async Task PushPackageAsync(PeerSession peer, PackageArtifact artifact, CancellationToken cancellation)
    {
        if ((await peer.RequestAsync("package.has", artifact, cancellation).ConfigureAwait(false)).GetBoolean()) return;
        await using var stream = File.OpenRead(_cache.PathFor(artifact.Hash));
        JsonElement reply;
        if (peer.SharedChunkTransfers)
            reply = await SendTransferAsync(peer, new TransferOffer(Package: artifact), stream, cancellation).ConfigureAwait(false);
        else
        {
            var transferId = (await peer.RequestAsync("package.begin", new PackageTransferStart(artifact), cancellation)
                .ConfigureAwait(false)).GetString() ?? throw new InvalidDataException("对端未返回模块包传输编号。");
            await SendChunksAsync(peer, transferId, stream, "package.chunk", cancellation).ConfigureAwait(false);
            reply = await peer.RequestAsync("package.complete", transferId, cancellation)
                .ConfigureAwait(false);
        }
        var received = Decode<PackageArtifact>(reply);
        if (received != artifact)
            throw new InvalidDataException("对端包接收回执与制品不一致。");
    }

    private async Task<JsonElement> HandlePackageAsync(PeerSession peer, string operation, JsonElement payload, CancellationToken cancellation)
    {
        switch (operation)
        {
            case "package.verify":
                var delivery = Decode<PackageDelivery>(payload);
                if (delivery.Target != _identity.NodeId) return Encode(false);
                var module = _modules.Modules.FirstOrDefault(item => item.ModuleName == delivery.Artifact.Module);
                return Encode(OwnsModule(delivery.Artifact.Module) && module is { Attached: true }
                    && module.PackageHash == delivery.Artifact.Hash && module.InstanceId == delivery.Installation?.InstanceId);
            case "package.has":
                var expected = Decode<PackageArtifact>(payload);
                return Encode(File.Exists(_cache.PathFor(expected.Hash)) && _cache.Inspect(expected.Hash) == expected);
            case "approve.install":
                var requested = Decode<NodeInstallCall>(payload);
                return Encode(peer.InstallApprovals.TryGetValue(requested.CallId, out var approvedCall) && approvedCall == requested);
            case "package.begin":
                return Encode(BeginTransfer(peer, new TransferOffer(Package: Decode<PackageTransferStart>(payload).Artifact))!);
            case "package.chunk":
                ReceiveChunk(peer, Decode<TransferChunk>(payload));
                return Encode(new { });
            case "package.complete":
                return await CompleteTransferAsync(peer, payload.GetString(), cancellation).ConfigureAwait(false);
            case "package.install":
            case "package.recover":
                {
                    var call = Decode<NodeInstallCall>(payload);
                    if (call.RecoverOnly != (operation == "package.recover"))
                        throw new InvalidOperationException("跨节点安装请求模式不匹配。");
                    var approved = await peer.RequestAsync("approve.install", call, cancellation).ConfigureAwait(false);
                    if (!approved.GetBoolean())
                        throw new InvalidOperationException("跨节点安装未获批准。");
                    using var remoteInstall = new HistoryVulcan.Core.Commands.NodeExecutionScope(_ => false);
                    return Encode(InstallLocal(call.Artifact, call.OwnershipHead,
                        requireData: peer.SharedChunkTransfers, recoverOnly: call.RecoverOnly));
                }
            default:
                throw new InvalidOperationException("不支持的节点操作。");
        }
    }

    private PackageArtifact[] Artifacts() => NodeStateFile.Read(Path.Combine(_stateRoot, "artifacts.json"), () => Array.Empty<PackageArtifact>());

    private void Remember(PackageArtifact artifact) => NodeStateFile.Update(Path.Combine(_stateRoot, "artifacts.json"),
        () => Array.Empty<PackageArtifact>(), artifacts => artifacts.Append(artifact).DistinctBy(item => item.Hash).ToArray());

    internal async Task<string> RefreshDevicesAsync(CancellationToken cancellation)
    {
        var notes = new List<string>();
        foreach (var peer in _peers.Values)
        {
            if (!peer.Connected)
            {
                notes.Add($"{peer.Label}未连接。");
                continue;
            }
            await SynchronizeAsync(peer, cancellation).ConfigureAwait(false);
            if (peer.HostVersion.Length > 0 && !string.Equals(peer.HostVersion, LocalHostVersion, StringComparison.Ordinal))
                notes.Add($"{peer.Label}宿主 {peer.HostVersion} 与本机 {LocalHostVersion} 不一致。");
        }

        if (!Directory.Exists(_modules.ModulesDirectory))
            return notes.Count == 0 ? "没有模块目录。" : string.Join("\n", notes);

        foreach (var file in Directory.EnumerateFiles(_modules.ModulesDirectory, "*" + ModuleNupkg.Extension))
        {
            if (RuntimeModuleDiscoverySource.IsTransientPackageDirectory(Path.GetFileName(file)))
                continue;
            if (!ModuleNupkg.TryRead(file, out var entry, out _, out _))
                continue;
            var artifact = await _cache.ImportAsync(file, cancellation).ConfigureAwait(false);
            var loaded = _modules.Modules.FirstOrDefault(item =>
                item.ModuleName.Equals(entry.Name, StringComparison.OrdinalIgnoreCase));
            var state = _ownership.State(entry.Name);
            if (loaded is { Attached: true }
                && !string.Equals(loaded.PackageHash, artifact.Hash, StringComparison.OrdinalIgnoreCase))
            {
                if (state.OwnerNodeId == _identity.NodeId && state.Heads.Length == 1)
                    notes.Add(DescribeInstall(entry.Name, InstallLocal(artifact, state.Heads.Single())));
                else
                {
                    var replaced = _modules.InstallPackage(_cache.PathFor(artifact.Hash));
                    notes.Add(replaced.Success
                        ? $"{entry.Name} 已按本机最新包装上 {artifact.Version}。"
                        : $"{entry.Name} 未能按本机最新包装上：{replaced.Message}");
                }
            }

            foreach (var peer in _peers.Values.Where(peer => peer.Connected && (peer.SyncPackages || state.OwnerNodeId == peer.Id)))
            {
                var peerRunning = peer.Running.TryGetValue(entry.Name, out var running) ? running : "";
                var peerHasPackage = peer.Artifacts.Any(item =>
                    item.Module.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.Hash, artifact.Hash, StringComparison.OrdinalIgnoreCase));
                if (peerRunning.Length > 0
                    && !string.Equals(peerRunning, artifact.Hash, StringComparison.OrdinalIgnoreCase)
                    && state.OwnerNodeId == peer.Id && state.Heads.Length == 1)
                {
                    notes.Add(await InstallOnPeerAsync(peer, entry.Name, artifact, state.Heads[0], cancellation)
                        .ConfigureAwait(false));
                }
                else if (!peerHasPackage)
                {
                    try
                    {
                        await PushPackageAsync(peer, artifact, cancellation).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException)
                    {
                        notes.Add($"{peer.Label}还没有 {entry.Name} 的本机包：{ex.Message}");
                    }
                }
            }
        }

        if (Connected)
            await SynchronizeAsync(cancellation).ConfigureAwait(false);
        return notes.Count == 0 ? "设备与模块已与本机最新版本一致。" : string.Join("\n", notes);
    }

    internal async Task<string> PlaceAsync(string module, string target, CancellationToken cancellation, bool requireConnected = false)
    {
        if (target == "local")
            target = _identity.NodeId;
        if (target is "none" or "preload")
            target = "preload";
        var destination = FindPeer(target);
        if (target != "preload" && target != _identity.NodeId && destination == null)
            throw new InvalidOperationException("目标节点未登记。");
        var state = _ownership.State(module);
        var desired = target == "preload" ? null : target;
        if (state.Conflict || state.OwnerNodeId != desired)
        {
            var mode = state.Conflict ? "resolve" : state.Heads.Length == 0 ? "assign" : "migrate";
            await ChangeOwnershipAsync(module, target, state.Heads, mode, "follow-load", _ => true, cancellation, requireConnected)
                .ConfigureAwait(false);
        }

        if (target == "preload")
            return module + " 已改为不装载。包还在，运行实例已撤下。";
        if (destination is { Connected: false })
        {
            if (requireConnected) throw new InvalidOperationException("目标在迁移期间断开，恢复连接后可继续核对。");
            return module + " 的装载已由本次执行改到对端。对端起来后同步；若对端还装着，会卸下。";
        }
        var file = Path.Combine(_modules.ModulesDirectory, module + ModuleNupkg.Extension);
        if (!File.Exists(file))
            return module + " 的归属已改到该设备，本机没有可交付的包。";
        var delivered = await DeliverAsync(file, target, _ => true, cancellation).ConfigureAwait(false);
        if (!delivered.Success)
            throw new InvalidOperationException(delivered.Error ?? "装载未完成。");
        return $"{module} {delivered.Artifact.Version} 已装到所选设备。";
    }

    private async Task<string> InstallOnPeerAsync(PeerSession peer, string module, PackageArtifact artifact, string ownershipHead, CancellationToken cancellation,
        bool recoverOnly = false)
    {
        try
        {
            await PushPackageAsync(peer, artifact, cancellation).ConfigureAwait(false);
            var id = Guid.NewGuid().ToString("N");
            var call = new NodeInstallCall(id, artifact, ownershipHead, recoverOnly);
            peer.InstallApprovals[id] = call;
            try
            {
                // A legacy receiver must reject recovery rather than treat it as an explicit install.
                var operation = recoverOnly ? "package.recover" : "package.install";
                var installation = Decode<NodeInstallation>(await peer.RequestAsync(operation, call, cancellation).ConfigureAwait(false));
                return DescribeInstall("对端 " + module, installation);
            }
            finally
            {
                peer.InstallApprovals.TryRemove(id, out _);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return $"对端 {module} 对齐失败：{ex.Message}";
        }
    }

    private static string DescribeInstall(string name, NodeInstallation installation)
        => installation.Error == null
            ? $"{name} 已按本机最新包装上 {installation.Version}。"
            : $"{name} 未能按本机最新包装上：{installation.Error}";

    internal async Task SynchronizePackagesAsync(string peerId, CancellationToken cancellation)
    {
        var peer = FindPeer(peerId)!;
        if (!peer.SyncPackages) return;
        foreach (var artifact in Artifacts())
            if (!peer.Artifacts.Any(item => item == artifact))
                await PushPackageAsync(peer, artifact, cancellation).ConfigureAwait(false);
    }
}
