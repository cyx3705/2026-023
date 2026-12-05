using System.Text.Json;
using System.Threading.Channels;
using System.Collections.Concurrent;
using HistoryVulcan.Core.Modules;

namespace HistoryVulcan.Services.Nodes;

internal sealed record NodeEvent(long Sequence, string Topic, string Module, JsonElement Payload, long Session);

internal sealed partial class NodeRuntime
{
    private readonly CancellationTokenSource _eventStop = new();
    internal long EventGaps => _peers.Values.Sum(peer => Interlocked.Read(ref peer.EventGaps));

    private sealed class PeerSession(string id, string label, bool syncPackages)
    {
        internal string Id { get; } = id;
        internal string Label { get; } = label;
        internal bool SyncPackages { get; } = syncPackages;
        internal object Gate { get; } = new();
        internal SemaphoreSlim CatchUp { get; } = new(1, 1);
        internal SemaphoreSlim SendModuleData { get; } = new(1, 1);
        internal volatile NodeConnection? Connection;
        internal volatile bool Ready;
        internal volatile bool Enabled = true;
        internal volatile bool MultiNode;
        internal volatile bool HostedPages;
        internal volatile bool SharedChunkTransfers;
        internal volatile string? ReceivedSnapshotRevision;
        internal volatile HashSet<string> Members = new(StringComparer.Ordinal);
        internal bool Connected => Enabled && Ready && Connection?.Connected == true;
        internal volatile NodeCommandInfo[] Commands = [];
        internal volatile NodeModuleSummary[] Modules = [];
        internal volatile HashSet<string> UnownedModules = new(StringComparer.OrdinalIgnoreCase);
        internal volatile PackageArtifact[] Artifacts = [];
        internal volatile Dictionary<string, string> Running = new(StringComparer.OrdinalIgnoreCase);
        internal volatile string HostVersion = "";
        internal volatile string? LastError;
        internal ConcurrentDictionary<string, Func<string, bool>> Confirmations { get; } = new();
        internal ConcurrentDictionary<string, NodeInstallCall> InstallApprovals { get; } = new();
        internal ConcurrentDictionary<string, OwnershipChange> OwnershipApprovals { get; } = new();
        internal Dictionary<string, IncomingTransfer> Incoming { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> PlacementErrors { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Channel<NodeEvent> Events { get; } = Channel.CreateBounded<NodeEvent>(128);
        internal Task? EventPump;
        internal long Session;
        internal long EventSequence;
        internal long ReceivedSequence;
        internal long EventGaps;

        internal Task<JsonElement> RequestAsync(string operation, object payload, CancellationToken cancellation, TimeSpan? timeout = null)
            => Connection?.RequestAsync(operation, payload, timeout ?? TimeSpan.FromSeconds(60), cancellation)
                ?? throw new IOException("节点未连接。");
    }

    private void Published(BusEvent value)
    {
        if (!Connected || !value.Source.StartsWith("module:", StringComparison.Ordinal)) return;
        var module = value.Source[7..];
        if (!OwnsModule(module)) return;
        foreach (var peer in _peers.Values)
        {
            lock (peer.Gate)
                if (peer.Connected && !peer.Events.Writer.TryWrite(
                    new NodeEvent(++peer.EventSequence, value.Topic, module, value.Payload, peer.Session)))
                    Interlocked.Increment(ref peer.EventGaps);
        }
    }

    private async Task SendEventsAsync(PeerSession peer)
    {
        try
        {
            await foreach (var value in peer.Events.Reader.ReadAllAsync(_eventStop.Token).ConfigureAwait(false))
            {
                try
                {
                    var connection = peer.Connection;
                    if (peer.Connected && connection != null && value.Session == Volatile.Read(ref peer.Session))
                        await connection.RequestAsync("event", value, TimeSpan.FromSeconds(60), _eventStop.Token).ConfigureAwait(false);
                    else Interlocked.Increment(ref peer.EventGaps);
                }
                catch (Exception) { if (_eventStop.IsCancellationRequested) break; Interlocked.Increment(ref peer.EventGaps); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void ReceiveEvent(PeerSession peer, NodeEvent value)
    {
        var state = _ownership.State(value.Module);
        if (state.Conflict || state.OwnerNodeId != peer.Id)
            throw new InvalidDataException("事件发布节点不拥有该模块。");
        lock (peer.Gate)
        {
            if (value.Sequence <= peer.ReceivedSequence) throw new InvalidDataException("事件序号倒退。");
            if (value.Sequence != peer.ReceivedSequence + 1) Interlocked.Increment(ref peer.EventGaps);
            peer.ReceivedSequence = value.Sequence;
        }
        using var scope = new HistoryVulcan.Core.Commands.NodeExecutionScope(_ => false);
        _bus.Events.Publish(value.Topic, "node:" + peer.Id + ":module:" + value.Module, value.Payload);
    }
}
