using System.Collections.Concurrent;
using System.Text.Json;
using HistoryVulcan.Services.Modules;

namespace HistoryVulcan.Services.Nodes;

internal sealed record OwnershipChange(string Id, string Module, string? Target, string[] Heads, string Mode, string DataPolicy);

internal sealed partial class NodeRuntime
{
    private readonly ConcurrentDictionary<string, bool> _suspended = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _ownershipChange = new(1, 1);

    internal async Task<OwnershipState> ChangeOwnershipAsync(string module, string? target, string[] heads,
        string mode, string dataPolicy, Func<string, bool> approve, CancellationToken cancellation, bool requireConnected = false)
    {
        await _ownershipChange.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await ChangeOwnershipCoreAsync(module, target, heads, mode, dataPolicy, approve, cancellation, requireConnected).ConfigureAwait(false);
        }
        finally { _ownershipChange.Release(); }
    }

    private async Task<OwnershipState> ChangeOwnershipCoreAsync(string module, string? target, string[] heads,
        string mode, string dataPolicy, Func<string, bool> approve, CancellationToken cancellation, bool requireConnected)
    {
        if (target == "local") target = _identity.NodeId;
        if (target == "preload") target = null;
        var destination = FindPeer(target);
        if (target != null && target != _identity.NodeId && destination == null)
            throw new InvalidOperationException("目标节点未登记。");
        if (mode is not ("assign" or "adopt" or "migrate" or "takeover" or "resolve") || dataPolicy != "follow-load")
            throw new InvalidOperationException("必须指定有效模式及 data=follow-load。模块数据随装载转到执行节点，项目库不动。");
        var initial = _ownership.State(module);
        var currentPeers = _ownership.Read().Where(item => initial.Heads.Contains(item.Id))
            .Select(item => FindPeer(item.OwnerNodeId)).OfType<PeerSession>();
        var involved = currentPeers.Append(destination).OfType<PeerSession>().Distinct().ToArray();
        if (requireConnected && involved.Any(peer => !peer.Connected))
            throw new InvalidOperationException("涉及的设备尚未连通，模块归属保持原状。");
        foreach (var peer in involved.Where(peer => peer.Connected))
            await ExchangeSnapshotAsync(peer, cancellation).ConfigureAwait(false);
        var before = _ownership.State(module);
        if (!before.Heads.SequenceEqual(heads.Order(StringComparer.Ordinal)))
            throw new InvalidOperationException("归属修订已改变，请重新读取节点状态并审核。");
        if (target != null && UnownedInstanceNode(module) is { } node)
            throw new InvalidOperationException($"{node} 仍在运行未纳入归属账本的 {module}，请先统一宿主版本和运行归属。");
        if (before.Conflict && mode != "resolve") throw new InvalidOperationException("并发归属必须显式 resolve。");
        if (mode == "assign" && before.Heads.Length > 0) throw new InvalidOperationException("已有归属，不能首次分配。");
        if (mode == "adopt" && (before.OwnerNodeId != null || target != _identity.NodeId
            || !_modules.InstalledModuleNames().Contains(module, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidOperationException("adopt 只收录没有运行归属且本机已有安装包的模块。");
        if (mode == "takeover" && (involved.Any(peer => peer.Connected) || target != _identity.NodeId))
            throw new InvalidOperationException("takeover 只用于对端离线时显式接管到本机。");
        if (before.OwnerNodeId is { } previous && previous != _identity.NodeId && previous != target && destination != null)
            throw new InvalidOperationException("跨两个远端的模块迁移须由当前执行节点发起，并直接连接目标节点。");
        if (destination != null && _ownership.Read().Any(item =>
            item.Module.Equals(module, StringComparison.OrdinalIgnoreCase) && !PeerKnows(destination, item)))
            throw new InvalidOperationException("目标节点须登记该模块历史涉及的成员并完成握手。");
        var warning = involved.Any(peer => !peer.Connected) ? "相关节点当前不在线，这次执行将在连接后同步。" : "";
        var dataSummary = mode == "adopt" ? "使用现有本机数据。" : "模块数据跟着走，项目库不动。";
        if (!approve($"{warning}确认 {module} 改由 {target ?? "不装载"} 执行？{dataSummary}"))
            throw new InvalidOperationException("归属变更未获批准。");
        var change = new OwnershipChange(Guid.NewGuid().ToString("N"), module, target, before.Heads, mode, dataPolicy);
        try
        {
            if (!requireConnected) StopForOwnership(module);
            foreach (var peer in involved.Where(peer => mode != "takeover" && (requireConnected || peer.Connected)))
            {
                peer.OwnershipApprovals[change.Id] = change;
                await peer.RequestAsync("ownership.stop", change, cancellation).ConfigureAwait(false);
            }
            if (requireConnected) StopForOwnership(module);
            _ownership.Decide(module, target, _identity.NodeId, before.Heads, mode);
            _suspended.TryRemove(module, out _);
            foreach (var peer in involved.Where(peer => peer.Connected))
                await SynchronizeAsync(peer, cancellation).ConfigureAwait(false);
            return _ownership.State(module);
        }
        finally
        {
            foreach (var peer in involved) peer.OwnershipApprovals.TryRemove(change.Id, out _);
        }
    }

    private bool NeedsOwnershipRetirement(string module)
    {
        var state = _ownership.State(module);
        return state.Conflict || state.OwnerNodeId != _identity.NodeId;
    }

    private void StopForOwnership(string module)
    {
        _suspended[module] = true;
        var loaded = _modules.Modules.FirstOrDefault(item => item.ModuleName.Equals(module, StringComparison.OrdinalIgnoreCase));
        if (loaded == null) return;
        if (!_modules.CanRetire(module))
            throw new InvalidOperationException("模块实例不能安全撤下，节点已禁止其总线执行；归属不迁移。需要另行安排宿主维护。");
        var result = _modules.Unload(module);
        if (!result.Success) throw new InvalidOperationException(result.Message);
    }

    private async Task<JsonElement> HandleOwnershipAsync(PeerSession peer, string operation, JsonElement payload, CancellationToken cancellation)
    {
        var change = Decode<OwnershipChange>(payload);
        if (operation == "ownership.approve")
            return Encode(peer.OwnershipApprovals.TryGetValue(change.Id, out var approved)
                && JsonSerializer.Serialize(approved) == JsonSerializer.Serialize(change));
        if (operation != "ownership.stop") throw new InvalidOperationException("未知归属操作。");
        if (!(await peer.RequestAsync("ownership.approve", change, cancellation).ConfigureAwait(false)).GetBoolean())
            throw new InvalidOperationException("归属操作未获发起端批准。");
        if (!_ownership.State(change.Module).Heads.SequenceEqual(change.Heads))
            throw new InvalidOperationException("归属修订已改变。");
        StopForOwnership(change.Module);
        return Encode(new { stopped = true });
    }
}
