using System.Security.Cryptography;
using System.Text.Json;

namespace HistoryVulcan.Services.Nodes;

internal sealed record TransferOffer(PackageArtifact? Package = null, ModuleDataTransfer? ModuleData = null);
internal sealed record TransferOfferReply(string? TransferId);
internal sealed record TransferChunk(string TransferId, long Offset, byte[] Bytes);
internal sealed record ModuleDataTransfer(string Module, string Head, long Length, string Hash);

internal sealed partial class NodeRuntime
{
    private const int TransferChunkBytes = 256 * 1024;
    private const int MaxIncomingTransfers = 4;
    private static readonly TimeSpan TransferIdleLimit = TimeSpan.FromMinutes(2);

    private sealed record IncomingTransfer(TransferOffer Offer, long Length, FileStream Stream) : IDisposable
    {
        internal long LastActivity { get; set; } = Environment.TickCount64;
        public void Dispose() => Stream.Dispose();
    }

    private async Task<JsonElement> SendTransferAsync(PeerSession peer, TransferOffer offer, Stream content,
        CancellationToken cancellation)
    {
        var reply = Decode<TransferOfferReply>(await peer.RequestAsync("transfer.begin", offer, cancellation).ConfigureAwait(false));
        if (reply.TransferId is not { } id)
            return Encode(true);
        try
        {
            await SendChunksAsync(peer, id, content, "transfer.chunk", cancellation).ConfigureAwait(false);
            return await peer.RequestAsync("transfer.complete", id, cancellation).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (peer.Connected)
            {
                using var abort = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await peer.RequestAsync("transfer.abort", id, abort.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            }
            throw;
        }
    }

    private static async Task SendChunksAsync(PeerSession peer, string id, Stream content, string operation,
        CancellationToken cancellation)
    {
        var buffer = new byte[TransferChunkBytes];
        long offset = 0;
        int read;
        while ((read = await content.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            await peer.RequestAsync(operation, new TransferChunk(id, offset, buffer[..read]), cancellation).ConfigureAwait(false);
            offset += read;
        }
    }

    private async Task<JsonElement> HandleTransferAsync(PeerSession peer, string operation, JsonElement payload,
        CancellationToken cancellation)
    {
        switch (operation)
        {
            case "transfer.begin":
                return Encode(new TransferOfferReply(BeginTransfer(peer, Decode<TransferOffer>(payload))));
            case "transfer.chunk":
                ReceiveChunk(peer, Decode<TransferChunk>(payload));
                return Encode(true);
            case "transfer.complete":
                return await CompleteTransferAsync(peer, payload.GetString(), cancellation).ConfigureAwait(false);
            case "transfer.abort":
                lock (peer.Incoming)
                    if (payload.GetString() is { } id && peer.Incoming.Remove(id, out var abandoned))
                        abandoned.Dispose();
                return Encode(true);
            default:
                throw new InvalidOperationException("未知的分块传输操作。");
        }
    }

    private string? BeginTransfer(PeerSession peer, TransferOffer offer)
    {
        long length;
        if (offer is { Package: { } artifact, ModuleData: null })
        {
            PackageArtifactStore.ValidateHash(artifact.Hash);
            if (artifact.Length is <= 0 or > PackageArtifactStore.MaximumPackageBytes)
                throw new InvalidDataException("模块包大小无效。");
            length = artifact.Length;
        }
        else if (offer is { Package: null, ModuleData: { } data })
        {
            ValidateModuleDataReceiver(peer, data.Module, data.Head);
            PackageArtifactStore.ValidateHash(data.Hash);
            if (data.Length is <= 0 or > MaximumModuleArchiveBytes)
                throw new InvalidDataException("模块数据归档大小无效。");
            if (Moved(data.Module + "\n" + data.Head))
                return null;
            length = data.Length;
        }
        else
            throw new InvalidDataException("传输必须指定一种内容。");

        lock (peer.Incoming)
        {
            foreach (var stale in peer.Incoming.Where(item =>
                Environment.TickCount64 - item.Value.LastActivity > TransferIdleLimit.TotalMilliseconds)
                .Select(item => item.Key).ToArray())
                if (peer.Incoming.Remove(stale, out var abandoned)) abandoned.Dispose();
            if (peer.Incoming.Count >= MaxIncomingTransfers)
                throw new InvalidOperationException("节点并发传输过多。");

            Directory.CreateDirectory(_cache.Root);
            var id = Guid.NewGuid().ToString("N");
            var temporary = Path.Combine(_cache.Root, ".transfer-" + id);
            var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            peer.Incoming.Add(id, new IncomingTransfer(offer, length, stream));
            return id;
        }
    }

    private static void ReceiveChunk(PeerSession peer, TransferChunk chunk)
    {
        lock (peer.Incoming)
        {
            if (!peer.Incoming.TryGetValue(chunk.TransferId, out var transfer))
                throw new InvalidDataException("传输会话不存在。");
            if (chunk.Offset != transfer.Stream.Position || chunk.Bytes.Length is <= 0 or > TransferChunkBytes
                || chunk.Bytes.Length > transfer.Length - chunk.Offset)
                throw new InvalidDataException("传输分块的偏移或长度不正确。");
            transfer.Stream.Write(chunk.Bytes);
            transfer.LastActivity = Environment.TickCount64;
        }
    }

    private async Task<JsonElement> CompleteTransferAsync(PeerSession peer, string? id, CancellationToken cancellation)
    {
        IncomingTransfer? transfer = null;
        lock (peer.Incoming)
            if (id != null) peer.Incoming.Remove(id, out transfer);
        if (transfer == null)
            throw new InvalidDataException("传输会话不存在。");
        using (transfer)
        {
            cancellation.ThrowIfCancellationRequested();
            if (transfer.Stream.Length != transfer.Length)
                throw new InvalidDataException("传输内容未完整接收。");
            transfer.Stream.Position = 0;
            if (transfer.Offer.Package is { } artifact)
            {
                var saved = await _cache.ImportAsync(transfer.Stream, artifact.Hash, cancellation).ConfigureAwait(false);
                if (saved != artifact)
                    throw new InvalidDataException("包元数据与制品记录不一致。");
                Remember(saved);
                return Encode(saved);
            }

            var data = transfer.Offer.ModuleData!;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(transfer.Stream, cancellation).ConfigureAwait(false));
            if (!hash.Equals(data.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("模块数据归档的 SHA-256 不一致。");
            transfer.Stream.Position = 0;
            var shipment = ReadModuleDataArchive(data, transfer.Stream);
            cancellation.ThrowIfCancellationRequested();
            AcceptShipment(peer, shipment);
            return Encode(true);
        }
    }

    private static void ClearTransfers(PeerSession peer)
    {
        lock (peer.Incoming)
        {
            foreach (var transfer in peer.Incoming.Values) transfer.Dispose();
            peer.Incoming.Clear();
        }
    }
}
