using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using HistoryVulcan.Core.Commands;
using HistoryVulcan.Core.Logging;
using HistoryVulcan.Services.Modules;

namespace HistoryVulcan.Services.Nodes;

/// <summary>Shared node catalog and command routing. Each authenticated peer has its own session.</summary>
internal sealed partial class NodeRuntime : IAsyncDisposable
{
    private readonly CommandBus _bus;
    private readonly ModuleHost _modules;
    private readonly NodeIdentity _identity;
    private readonly ModuleOwnershipLedger _ownership;
    private readonly PackageArtifactStore _cache;
    private readonly ConcurrentDictionary<string, (PeerSession Peer, NodeCommandInfo Command)> _remote = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PeerSession> _peers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _members = new(StringComparer.Ordinal);
    private readonly object _catalogGate = new();
    private readonly string _stateRoot;
    private readonly string _selfLabel = Environment.GetEnvironmentVariable("HISTORYVULCAN_NODE_LABEL")?.Trim() is { Length: > 0 } label
        ? label : "本机";

    internal static string LocalHostVersion { get; } =
        typeof(NodeRuntime).Assembly.GetName().Version is { } version ? version.ToString(3) : "";

    internal NodeRuntime(CommandBus bus, ModuleHost modules, NodeIdentity identity, string peerId, string stateRoot, string cacheRoot)
        : this(bus, modules, identity, peerId == identity.NodeId ? [] : [peerId], stateRoot, cacheRoot)
    {
    }

    internal NodeRuntime(CommandBus bus, ModuleHost modules, NodeIdentity identity, IEnumerable<string> peerIds,
        string stateRoot, string cacheRoot, IEnumerable<string>? members = null)
    {
        NodeIdentity.ValidateId(identity.NodeId);
        NodeIdentity.ValidateId(identity.LogicalHostId);
        _bus = bus;
        _modules = modules;
        _identity = identity;
        _stateRoot = stateRoot;
        _ownership = new ModuleOwnershipLedger(stateRoot);
        _cache = new PackageArtifactStore(cacheRoot);
        modules.CanLoad = CanLoad;
        modules.RequireDeclaredFrontendRole = true;
        bus.NodeRoute = name => _remote.ContainsKey(name);
        bus.NodeExecutor = ExecuteRemoteAsync;
        bus.Events.Published += Published;
        _members.TryAdd(identity.NodeId, 0);
        foreach (var member in members ?? [])
            AddMember(member);
        foreach (var peer in peerIds)
            AddPeer(peer);
        bus.NodeLocalAllowed = name =>
        {
            var source = bus.Registry.GetSource(name);
            if (!source.StartsWith("module:", StringComparison.Ordinal)) return true;
            return OwnsModule(source[7..]);
        };
    }

    internal NodeIdentity Identity => _identity;
    internal ModuleOwnershipLedger Ownership => _ownership;
    internal PackageArtifactStore Cache => _cache;
    internal bool Connected => _peers.Values.Any(peer => peer.Connected);
    internal NodeCommandInfo[] RemoteCommands => _remote.Values.Select(route => route.Command).ToArray();
    internal NodeModuleInventory[] RemoteModules => _peers.Values.SelectMany(peer => peer.Modules
        .Select(module => new NodeModuleInventory(peer.Id, module))).ToArray();
    internal PackageArtifact[] KnownArtifacts => Artifacts();
    internal string[] MemberIds => _members.Keys.ToArray();
    internal string? LastError => _peers.Values.Select(peer => peer.LastError).FirstOrDefault(error => error != null);

    internal IReadOnlyList<NodeDevice> Devices()
    {
        var devices = new List<NodeDevice> { new(_identity.NodeId, _selfLabel, LocalHostVersion, true, true) };
        devices.AddRange(_peers.Values.OrderBy(peer => peer.Id, StringComparer.Ordinal)
            .Select(peer => new NodeDevice(peer.Id, peer.Label, peer.HostVersion, peer.Connected, false)
            {
                LastError = peer.LastError,
                Enabled = peer.Enabled,
            }));
        return devices;
    }
    internal string[] PendingPackages => Artifacts().Where(item => _peers.Values.Any(peer => peer.SyncPackages && !peer.Artifacts.Contains(item)))
        .Select(item => item.Hash).ToArray();

    internal void SetError(string peerId, string? error)
    {
        if (FindPeer(peerId) is { } peer) peer.LastError = error;
    }

    internal void SetEnabled(string peerId, bool enabled)
    {
        if (FindPeer(peerId) is { } peer)
        {
            peer.Enabled = enabled;
            if (!enabled) peer.LastError = null;
        }
    }

    internal bool IsConnected(string peerId) => FindPeer(peerId)?.Connected == true;

    internal void AddMember(string nodeId)
    {
        NodeIdentity.ValidateId(nodeId);
        _members.TryAdd(nodeId, 0);
    }

    internal void AddPeer(string nodeId, string? label = null, bool syncPackages = true)
    {
        AddMember(nodeId);
        if (nodeId == _identity.NodeId) throw new InvalidOperationException("不能连接本机节点。");
        var peer = new PeerSession(nodeId, label ?? "对端", syncPackages);
        if (!_peers.TryAdd(nodeId, peer)) throw new InvalidOperationException("节点已登记。");
    }

    private PeerSession? FindPeer(string? nodeId) => nodeId != null && _peers.TryGetValue(nodeId, out var peer) ? peer : null;

    internal NodeConnection Attach(Stream authenticatedStream) => Attach(_peers.Keys.Single(), authenticatedStream);

    internal NodeConnection Attach(string peerId, Stream authenticatedStream)
    {
        var peer = FindPeer(peerId) ?? throw new InvalidOperationException("节点未登记。");
        lock (peer.Gate)
        {
            if (peer.Connection?.Connected == true)
                throw new InvalidOperationException("节点已有连接。");
            peer.Ready = false;
            peer.ReceivedSnapshotRevision = null;
            var session = Interlocked.Increment(ref peer.Session);
            peer.ReceivedSequence = 0;
            peer.EventSequence = 0;
            ClearTransfers(peer);
            peer.EventPump ??= Task.Run(() => SendEventsAsync(peer));
            return peer.Connection = new NodeConnection(authenticatedStream, (operation, payload, cancellation) =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (session != Volatile.Read(ref peer.Session)) throw new IOException("节点会话已替换。");
                return HandleAsync(peer, operation, payload, cancellation);
            });
        }
    }

    internal Task SynchronizeAsync(CancellationToken cancellation = default)
        => Task.WhenAll(_peers.Values.Where(peer => peer.Connection?.Connected == true)
            .Select(peer => SynchronizeAsync(peer, cancellation)));

    internal Task ExchangeSnapshotAsync(string peerId, CancellationToken cancellation)
        => ExchangeSnapshotAsync(FindPeer(peerId)!, cancellation);

    internal Task SynchronizePlacementAsync(string peerId, CancellationToken cancellation)
        => SynchronizePlacementAsync(FindPeer(peerId)!, cancellation);

    private async Task SynchronizeAsync(PeerSession peer, CancellationToken cancellation)
    {
        await ExchangeSnapshotAsync(peer, cancellation).ConfigureAwait(false);
        await SynchronizePlacementAsync(peer, cancellation).ConfigureAwait(false);
        await ExchangeSnapshotAsync(peer, cancellation).ConfigureAwait(false);
    }

    private async Task SynchronizePlacementAsync(PeerSession peer, CancellationToken cancellation)
    {
        if (!await peer.CatchUp.WaitAsync(0, cancellation).ConfigureAwait(false))
            return;
        try
        {
            await CatchUpPlacementAsync(peer, cancellation).ConfigureAwait(false);
        }
        finally
        {
            peer.CatchUp.Release();
        }
    }

    private async Task ExchangeSnapshotAsync(PeerSession peer, CancellationToken cancellation)
    {
        var local = Snapshot(peer);
        // Only peers that advertised revision checks on this connection can receive this request.
        if (peer.Ready && peer.ReceivedSnapshotRevision is { } remoteRevision)
        {
            var probe = new NodeSnapshotProbe(SnapshotRevision(local), remoteRevision);
            if ((await peer.RequestAsync("snapshot.probe", probe, cancellation, TimeSpan.FromSeconds(8)).ConfigureAwait(false)).GetBoolean())
                return;
        }
        var snapshot = Decode<NodeSnapshot>(await peer.RequestAsync("snapshot", local, cancellation, TimeSpan.FromSeconds(15)).ConfigureAwait(false));
        ApplySnapshot(peer, snapshot);
    }

    private static readonly JsonSerializerOptions SnapshotRevisionJson = new(NodeStateFile.Json)
    {
        WriteIndented = false,
    };

    private static string SnapshotRevision(NodeSnapshot snapshot)
        // Windows and Linux indent the persisted JSON with different line endings.
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot, SnapshotRevisionJson)));

    internal IReadOnlyList<ModuleSceneView> Scenes()
        => _ownership.Read()
            .Select(item => item.Module)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(module => _ownership.State(module))
            .Where(state => !state.Conflict && state.OwnerNodeId != null)
            .Select(state => new ModuleSceneView(state.Module, state.OwnerNodeId!))
            .OrderBy(item => item.Module, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private bool CanLoad(ModuleDiscoveryEntry entry) => OwnsModule(entry.Name);

    private bool OwnsModule(string module)
        => !_suspended.ContainsKey(module)
            && _ownership.State(module) is { Conflict: false } state && state.OwnerNodeId == _identity.NodeId;

    private string? UnownedInstanceNode(string module)
        => _peers.Values.FirstOrDefault(peer => peer.Connected && peer.UnownedModules.Contains(module))?.Label;

    private NodeSnapshot Snapshot(PeerSession peer)
    {
        var ownership = _ownership.Read();
        var localModules = _modules.Modules.Where(module => module.Attached
            && !_suspended.ContainsKey(module.ModuleName)
            && ModuleOwnershipLedger.State(ownership, module.ModuleName) is { Conflict: false } state
            && state.OwnerNodeId == _identity.NodeId)
            .ToDictionary(module => module.ModuleName, StringComparer.OrdinalIgnoreCase);
        var commands = new List<NodeCommandInfo>();
        foreach (var descriptor in _bus.Registry.All())
        {
            var source = _bus.Registry.GetSource(descriptor.Name);
            if (!source.StartsWith("module:", StringComparison.Ordinal))
                continue;
            var moduleName = source["module:".Length..];
            if (!localModules.TryGetValue(moduleName, out var module))
                continue;
            var domain = _bus.Registry.GetDomain(descriptor.Name);
            var commandClass = _bus.Registry.GetCommandClass(descriptor.Name);
            var hostedPage = descriptor.HiddenReason != null && peer.HostedPages && module.Ui
                && IsHostedPageContract(descriptor.Name, domain, commandClass, descriptor.Readonly, descriptor.Level == CommandLevel.Ask);
            if (descriptor.HiddenReason != null && !hostedPage)
                continue;
            commands.Add(new NodeCommandInfo(descriptor.Name, domain, commandClass, descriptor.Summary, descriptor.Example,
                descriptor.Parameters.ToArray(), descriptor.Readonly, descriptor.Level == CommandLevel.Ask,
                descriptor.RequiresUiThread, descriptor.AllowUnspecifiedParameters,
                new Dictionary<string, string>(descriptor.Annotations), module.ModuleName, module.InstanceId,
                module.PackageHash) { HostedPage = hostedPage });
        }
        // Do not send a partial causal history for modules involving a member the receiver has not registered.
        var otherModules = ownership.Where(item => !PeerKnows(peer, item))
            .Select(item => item.Module).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ownership = ownership.Where(item => !otherModules.Contains(item.Module)).ToArray();
        commands.RemoveAll(item => otherModules.Contains(item.Module));
        var modules = localModules.Values
            .Where(module => !otherModules.Contains(module.ModuleName))
            .Select(module => new NodeModuleSummary(module.ModuleName, module.Version, module.Description))
            .OrderBy(module => module.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new NodeSnapshot(_identity.NodeId, _identity.LogicalHostId, ownership, commands.ToArray(), Artifacts())
        {
            HostVersion = LocalHostVersion,
            MultiNode = true,
            HostedPages = true,
            SharedChunkTransfers = true,
            SnapshotRevisions = true,
            Members = _members.Keys.Order(StringComparer.Ordinal).ToArray(),
            Modules = modules,
        };
    }

    private static bool IsHostedPageContract(string name, string domain, string commandClass, bool readOnly, bool asks)
    {
        if (!readOnly || asks || !commandClass.Equals("ui", StringComparison.OrdinalIgnoreCase))
            return false;
        return name.Equals(domain + ".ui.describe", StringComparison.OrdinalIgnoreCase)
            || name.Equals(domain + ".ui.actions", StringComparison.OrdinalIgnoreCase)
            || name.Equals(domain + ".ui.data", StringComparison.OrdinalIgnoreCase);
    }

    private bool PeerKnows(PeerSession peer, OwnershipDecision item)
        => PeerKnows(peer, item.ActorNodeId) && (item.OwnerNodeId == null || PeerKnows(peer, item.OwnerNodeId));

    private bool PeerKnows(PeerSession peer, string nodeId)
        => nodeId == peer.Id || nodeId == _identity.NodeId || (peer.MultiNode && peer.Members.Contains(nodeId));

    private void ApplySnapshot(PeerSession peer, NodeSnapshot snapshot)
    {
        lock (_catalogGate) ApplySnapshotCore(peer, snapshot);
    }

    private void ApplySnapshotCore(PeerSession peer, NodeSnapshot snapshot)
    {
        if (snapshot.NodeId != peer.Id || snapshot.LogicalHostId != _identity.LogicalHostId)
            throw new InvalidDataException("对端身份或逻辑宿主不匹配。");
        if (snapshot.Ownership.Any(item => !_members.ContainsKey(item.ActorNodeId)
            || (item.OwnerNodeId != null && !_members.ContainsKey(item.OwnerNodeId))))
            throw new InvalidDataException("归属记录包含未登记的节点。");
        if (snapshot.Members.Length > 128)
            throw new InvalidDataException("对端成员目录超出容量。");
        foreach (var member in snapshot.Members) NodeIdentity.ValidateId(member);
        peer.Members = snapshot.Members.ToHashSet(StringComparer.Ordinal);
        peer.MultiNode = snapshot.MultiNode;
        peer.HostedPages = snapshot.HostedPages;
        peer.SharedChunkTransfers = snapshot.SharedChunkTransfers;
        _ownership.Merge(snapshot.Ownership);
        foreach (var module in _ownership.Read().Select(item => item.Module).Distinct(StringComparer.OrdinalIgnoreCase))
            _ownership.TryReconcileExecution(module);
        foreach (var name in _suspended.Keys.ToArray())
        {
            var owned = _ownership.State(name);
            if (!owned.Conflict && owned.OwnerNodeId == _identity.NodeId)
                _suspended.TryRemove(name, out _);
        }
        peer.Commands = snapshot.Commands.Where(item => !item.HostedPage || (peer.HostedPages
            && item.Domain.Equals(ModuleDomainNaming.ToDomain(item.Module), StringComparison.OrdinalIgnoreCase)
            && IsHostedPageContract(item.Name, item.Domain, item.CommandClass, item.Readonly, item.RequiresConfirmation))).ToArray();
        var advertised = snapshot.Modules ?? peer.Commands
            .GroupBy(item => item.Module, StringComparer.OrdinalIgnoreCase)
            .Select(group => new NodeModuleSummary(group.Key, "", "")).ToArray();
        bool PeerOwns(string module) => _ownership.State(module) is { Conflict: false } state && state.OwnerNodeId == peer.Id;
        // Older runtimes can advertise an attached module without an ownership decision.
        peer.UnownedModules = advertised.Where(module => !PeerOwns(module.Name))
            .Select(module => module.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inventory = advertised.Where(module => PeerOwns(module.Name))
            .DistinctBy(module => module.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(module => module.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var inventoryChanged = !peer.Modules.SequenceEqual(inventory);
        peer.Modules = inventory;
        peer.Artifacts = snapshot.Artifacts;
        peer.HostVersion = snapshot.HostVersion ?? "";
        peer.Running = peer.Commands
            .GroupBy(item => item.Module, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().PackageHash, StringComparer.OrdinalIgnoreCase);
        foreach (var module in _modules.Modules)
        {
            if (!NeedsOwnershipRetirement(module.ModuleName))
                continue;
            // A package install can release the old registration before publishing its replacement.
            // An observation from that interval must not retire the replacement by name.
            var retired = _modules.RetireIfCurrent(module, () =>
            {
                if (!NeedsOwnershipRetirement(module.ModuleName)) return false;
                _suspended[module.ModuleName] = true;
                return true;
            });
            if (!retired.Success) throw new InvalidOperationException(retired.Message);
        }

        var valid = _peers.Values.SelectMany(session => session.Commands
            .Where(item => _ownership.State(item.Module) is { Conflict: false } state && state.OwnerNodeId == session.Id)
            .Select(command => (Peer: session, Command: command)))
            .GroupBy(route => route.Command.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        var resumed = !peer.Ready && Volatile.Read(ref peer.Session) > 1;
        var pageChanges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in _remote.Keys)
        {
            if (_remote.TryGetValue(name, out var old) && (!valid.TryGetValue(name, out var next) || next.Peer != old.Peer))
            {
                if (_bus.Registry.GetSource(name) == "node:" + old.Peer.Id)
                    _bus.Registry.Unregister(name);
                _remote.TryRemove(name, out _);
                if (old.Command.HostedPage) pageChanges.Add(old.Command.Domain);
            }
        }
        foreach (var (name, route) in valid)
        {
            var (owner, info) = route;
            var source = "node:" + owner.Id;
            if (_remote.TryGetValue(name, out var previous) && previous.Command.InstanceId == info.InstanceId
                && previous.Command.PackageHash == info.PackageHash && previous.Command.HostedPage == info.HostedPage)
            {
                if (resumed && owner == peer && info.HostedPage) pageChanges.Add(info.Domain);
                continue;
            }
            if (_bus.Registry.TryGet(name, out _) && _bus.Registry.GetSource(name) != source)
                continue;
            if (_bus.Registry.GetSource(name) == source)
                _bus.Registry.Unregister(name);
            _remote[name] = route;
            _bus.Registry.Register(new CommandDescriptor
            {
                Name = name,
                Domain = info.Domain,
                CommandClass = info.CommandClass,
                Summary = info.Summary,
                Example = info.Example,
                Parameters = info.Parameters,
                Readonly = info.Readonly,
                Level = info.RequiresConfirmation ? CommandLevel.Ask : CommandLevel.Run,
                RequiresUiThread = info.RequiresUiThread,
                AllowUnspecifiedParameters = info.AllowUnspecifiedParameters,
                HiddenReason = info.HostedPage ? "已配对节点的页面内部协议" : null,
                Annotations = new Dictionary<string, string>(info.Annotations) { ["executionNode"] = owner.Id },
                Handler = CommandDescriptor.Sync(_ => CommandResult.Fail("远端命令必须经过节点路由。")),
            }, source);
            if (info.HostedPage || previous.Command?.HostedPage == true) pageChanges.Add(info.Domain);
        }
        peer.ReceivedSnapshotRevision = snapshot.SnapshotRevisions ? SnapshotRevision(snapshot) : null;
        peer.Ready = true;
        if (pageChanges.Count > 0)
            _bus.Events.Publish("vulcan.node.pages.changed", "host", new { domains = pageChanges.Order(StringComparer.Ordinal).ToArray() });
        if (inventoryChanged || resumed)
            _bus.Events.Publish("vulcan.node.modules.changed", "host", new { nodeId = peer.Id });
    }

    private async Task<CommandResult> ExecuteRemoteAsync(string text, string source, bool quiet, CancellationToken cancellation)
    {
        var request = CommandRequest.Create(text, _bus.Registry);
        if (request.SyntaxError != null)
            return CommandResult.Fail(request.SyntaxError);
        if (!_remote.TryGetValue(request.Name, out var route))
            return CommandResult.Fail("远端目录已改变。");
        var (peer, command) = route;
        if (!peer.Connected)
            return CommandResult.Fail("模块所属节点离线；未在本机装载替代实例。");
        var ownership = _ownership.State(command.Module);
        if (ownership.Conflict || ownership.OwnerNodeId != peer.Id)
            return CommandResult.Fail("模块归属已改变或存在冲突，请刷新目录。");
        var id = Guid.NewGuid().ToString("N");
        peer.Confirmations[id] = CaptureConfirmation();
        try
        {
            var result = Decode<NodeExecutionResult>(await peer.RequestAsync("execute", new NodeCommandCall(
                id, text, command.Module, command.InstanceId, command.PackageHash,
                ownership.Heads.Single(), quiet) { HostedPage = command.HostedPage }, cancellation).ConfigureAwait(false));
            return new CommandResult { Success = result.Success, Message = result.Message, Data = result.Data };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            return new CommandResult
            {
                Success = false,
                Message = ex.Message,
                Data = new { nodeId = peer.Id, outcome = "unknown", replayed = false }
            };
        }
        finally
        {
            peer.Confirmations.TryRemove(id, out _);
        }
    }

    private async Task<JsonElement> HandleAsync(PeerSession peer, string operation, JsonElement payload, CancellationToken cancellation)
    {
        if (operation != "snapshot" && !peer.Ready)
            throw new InvalidOperationException("逻辑宿主握手尚未完成。");
        switch (operation)
        {
            case "event":
                ReceiveEvent(peer, Decode<NodeEvent>(payload));
                return Encode(new { });
            case "snapshot":
                ApplySnapshot(peer, Decode<NodeSnapshot>(payload));
                return Encode(Snapshot(peer));
            case "snapshot.probe":
                var probe = Decode<NodeSnapshotProbe>(payload);
                return Encode(probe.LocalRevision == peer.ReceivedSnapshotRevision
                    && probe.RemoteRevision == SnapshotRevision(Snapshot(peer)));
            case "execute":
                return Encode(await ExecuteLocalAsync(peer, Decode<NodeCommandCall>(payload), cancellation).ConfigureAwait(false));
            case "confirm":
                var callback = Decode<NodeCallback>(payload);
                return Encode(peer.Confirmations.TryGetValue(callback.CallId, out var confirm) && confirm(callback.Message));
            case "progress":
                var progress = Decode<NodeCallback>(payload);
                if (peer.Confirmations.ContainsKey(progress.CallId))
                    _bus.Log.Info("cmd:progress:node", progress.Message);
                return Encode(new { });
            default:
                if (operation.StartsWith("transfer.", StringComparison.Ordinal) && peer.SharedChunkTransfers)
                    return await HandleTransferAsync(peer, operation, payload, cancellation).ConfigureAwait(false);
                if (operation.StartsWith("module.data.", StringComparison.Ordinal))
                    return await HandleModuleDataAsync(peer, operation, payload, cancellation).ConfigureAwait(false);
                if (operation.StartsWith("ownership.", StringComparison.Ordinal))
                    return await HandleOwnershipAsync(peer, operation, payload, cancellation).ConfigureAwait(false);
                return await HandlePackageAsync(peer, operation, payload, cancellation).ConfigureAwait(false);
        }
    }

    private Func<string, bool> CaptureConfirmation()
    {
        if (NodeExecutionScope.Current is { } origin)
            return origin.Confirm;
        var context = ExecutionContext.Capture();
        if (context == null)
            return _ => false;
        return prompt =>
        {
            var approved = false;
            ExecutionContext.Run(context, _ => approved = _bus.RequestConfirmation(prompt), null);
            return approved;
        };
    }

    private async Task<NodeExecutionResult> ExecuteLocalAsync(PeerSession peer, NodeCommandCall call, CancellationToken cancellation)
    {
        var request = CommandRequest.Create(call.Text, _bus.Registry);
        var state = _ownership.State(call.Module);
        var module = _modules.Modules.FirstOrDefault(item => item.ModuleName == call.Module);
        if (request.SyntaxError != null || request.Descriptor is not { } descriptor
            || _bus.Registry.GetSource(request.Name) != "module:" + call.Module
            || module is not { Attached: true } || module.InstanceId != call.InstanceId || module.PackageHash != call.PackageHash
            || _suspended.ContainsKey(call.Module) || state.Conflict || state.OwnerNodeId != _identity.NodeId
            || call.OwnershipHead == null || !state.Heads.Contains(call.OwnershipHead))
            return new NodeExecutionResult(false, "目标归属、实例或命令目录已改变，未执行。", null);
        if (descriptor.HiddenReason != null && (!call.HostedPage || !peer.HostedPages || !module.Ui
            || !IsHostedPageContract(request.Name, request.Domain, request.CommandClass, descriptor.Readonly, descriptor.Level == CommandLevel.Ask)))
            return new NodeExecutionResult(false, "此内部指令不属于可跨节点调用的页面协议。", null);
        using var scope = new NodeExecutionScope(prompt =>
        {
            try { return peer.RequestAsync("confirm", new NodeCallback(call.CallId, request.Mask(prompt)), cancellation).GetAwaiter().GetResult().GetBoolean(); }
            catch (Exception) { return false; }
        }, line =>
        {
            try { peer.RequestAsync("progress", new NodeCallback(call.CallId, line), cancellation).GetAwaiter().GetResult(); }
            catch (Exception) { /* A disconnected progress channel cannot replay the command. */ }
        });
        var result = call.Quiet
            ? await _bus.InvokeAsync(call.Text, "node:" + peer.Id, cancellation).ConfigureAwait(false)
            : await _bus.ExecuteAsync(call.Text, "node:" + peer.Id, cancellation).ConfigureAwait(false);
        result = request.RedactResult(result);
        try
        {
            return new NodeExecutionResult(result.Success, result.Message, result.Data == null ? null : Encode(result.Data));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return new NodeExecutionResult(false, "命令已执行，但结果包含无法跨节点传输的对象。", Encode(new { outcome = "executed-result-unavailable" }));
        }
    }

    private static T Decode<T>(JsonElement value) => value.Deserialize<T>(NodeStateFile.Json)
        ?? throw new InvalidDataException("节点载荷为空。");
    private static JsonElement Encode(object value) => JsonSerializer.SerializeToElement(value, NodeStateFile.Json);

    public async ValueTask DisposeAsync()
    {
        _bus.Events.Published -= Published;
        _eventStop.Cancel();
        foreach (var peer in _peers.Values)
        {
            if (peer.EventPump != null) await peer.EventPump.ConfigureAwait(false);
            if (peer.Connection != null) await peer.Connection.DisposeAsync().ConfigureAwait(false);
            ClearTransfers(peer);
        }
        _bus.NodeRoute = null;
        _bus.NodeExecutor = null;
        _bus.NodeLocalAllowed = null;
    }
}
