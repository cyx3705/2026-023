using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HistoryVulcan.Core.Logging;
using HistoryVulcan.Services.Modules;

namespace HistoryVulcan.Services.Nodes;

internal sealed record ModuleDataFile(string Path, byte[] Bytes);

internal sealed record ModuleDataShipment(string Module, string Head, bool Present, ModuleDataFile[] Files);

internal sealed record ModuleDataRequest(string Module, string Head);

internal sealed partial class NodeRuntime
{
    private const long MaximumModuleDataBytes = 32L * 1024 * 1024;
    private const long MaximumModuleArchiveBytes = MaximumModuleDataBytes + 4L * 1024 * 1024;
    private const int MaximumModuleDataFiles = 4096;

    private string MovedPath => Path.Combine(_stateRoot, "module-data-moved.json");

    private async Task CatchUpPlacementAsync(PeerSession peer, CancellationToken cancellation)
    {
        if (!peer.Connected)
            return;
        foreach (var module in _ownership.Read().Select(item => item.Module).Distinct(StringComparer.OrdinalIgnoreCase).ToArray())
        {
            try
            {
                await CatchUpModuleAsync(peer, module, cancellation).ConfigureAwait(false);
                peer.PlacementErrors.Remove(module);
            }
            catch (Exception ex) when (peer.Connected && !cancellation.IsCancellationRequested
                && ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                var detail = ex.GetType().Name + "：" + ex.Message;
                if (!peer.PlacementErrors.TryGetValue(module, out var previous) || previous != detail)
                    _bus.Log.Warn("node", $"模块 {module} 向 {peer.Label} 同步未完成：{detail}");
                peer.PlacementErrors[module] = detail;
            }
        }
    }

    private async Task CatchUpModuleAsync(PeerSession peer, string module, CancellationToken cancellation)
    {
        var state = _ownership.State(module);
        if (state.Conflict || state.Heads.Length != 1 || state.OwnerNodeId == null)
            return;
        var head = RequireHead(module, state.Heads[0], state);
        if (_ownership.Read().Any(item => item.Module.Equals(module, StringComparison.OrdinalIgnoreCase) && !PeerKnows(peer, item)))
            return;
        var source = DataSource(head);
        await MoveModuleDataAsync(peer, module, state, head, source, cancellation).ConfigureAwait(false);
        if (state.OwnerNodeId == _identity.NodeId && (source == null || Moved(module + "\n" + head.Id)))
            await EnsureLocalInstalledAsync(module, head.Id, cancellation).ConfigureAwait(false);
        else if (state.OwnerNodeId == peer.Id && !peer.Running.ContainsKey(module)
            && (source == null || (source == _identity.NodeId && Moved(module + "\n" + head.Id))))
            await EnsurePeerInstalledAsync(peer, module, head.Id, cancellation).ConfigureAwait(false);
    }

    private async Task MoveModuleDataAsync(PeerSession peer, string module, OwnershipState state, OwnershipDecision head,
        string? source, CancellationToken cancellation)
    {
        var key = module + "\n" + head.Id;
        if (source == null || Moved(key))
            return;
        if (source == _identity.NodeId && state.OwnerNodeId == peer.Id)
            await SendPlacementDataAsync(peer, new ModuleDataRequest(module, head.Id), cancellation).ConfigureAwait(false);
        else if (source == peer.Id && state.OwnerNodeId == _identity.NodeId)
        {
            if (peer.SharedChunkTransfers)
            {
                await peer.RequestAsync("module.data.send", new ModuleDataRequest(module, head.Id), cancellation).ConfigureAwait(false);
                return;
            }
            var shipment = Decode<ModuleDataShipment>(await peer.RequestAsync("module.data.offer",
                new ModuleDataRequest(module, head.Id), cancellation).ConfigureAwait(false));
            if (shipment.Module != module || shipment.Head != head.Id)
                throw new InvalidDataException("模块数据回执与装载修订不一致。");
            if (shipment.Present)
                ReplaceModuleData(shipment);
            MarkMoved(key);
            await peer.RequestAsync("module.data.taken", new ModuleDataRequest(module, head.Id), cancellation).ConfigureAwait(false);
        }
    }

    private async Task SendPlacementDataAsync(PeerSession peer, ModuleDataRequest request, CancellationToken cancellation)
    {
        await peer.SendModuleData.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var shipment = OfferShipment(peer, request);
            var key = request.Module + "\n" + request.Head;
            if (Moved(key)) return;
            var accepted = peer.SharedChunkTransfers
                ? await SendModuleDataAsync(peer, shipment, cancellation).ConfigureAwait(false)
                : (await peer.RequestAsync("module.data.accept", shipment, cancellation).ConfigureAwait(false)).GetBoolean();
            if (!accepted)
                throw new IOException("目标未确认模块数据，保留源数据。");
            TakeShipment(peer, request);
        }
        finally { peer.SendModuleData.Release(); }
    }

    private async Task<bool> SendModuleDataAsync(PeerSession peer, ModuleDataShipment shipment, CancellationToken cancellation)
    {
        using var content = new MemoryStream();
        using (var archive = new ZipArchive(content, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in shipment.Files)
            {
                cancellation.ThrowIfCancellationRequested();
                using var entry = archive.CreateEntry(SafeRelative(file.Path), CompressionLevel.Fastest).Open();
                await entry.WriteAsync(file.Bytes, cancellation).ConfigureAwait(false);
            }
        }
        if (content.Length > MaximumModuleArchiveBytes)
            throw new InvalidDataException("模块数据归档超过传输上限。");
        content.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(content, cancellation).ConfigureAwait(false));
        content.Position = 0;
        var data = new ModuleDataTransfer(shipment.Module, shipment.Head, content.Length, hash);
        return (await SendTransferAsync(peer, new TransferOffer(ModuleData: data), content, cancellation)
            .ConfigureAwait(false)).GetBoolean();
    }

    private static ModuleDataShipment ReadModuleDataArchive(ModuleDataTransfer data, Stream content)
    {
        using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > MaximumModuleDataFiles)
            throw new InvalidDataException("模块数据文件数超过上限。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ModuleDataFile>(archive.Entries.Count);
        long remaining = MaximumModuleDataBytes;
        foreach (var entry in archive.Entries)
        {
            var path = SafeRelative(entry.FullName);
            if (!names.Add(path) || entry.Length < 0 || entry.Length > remaining)
                throw new InvalidDataException("模块数据归档路径重复或展开大小超过上限。");
            var bytes = new byte[(int)entry.Length];
            using var stream = entry.Open();
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("模块数据文件与记录长度不一致。");
            files.Add(new ModuleDataFile(path, bytes));
            remaining -= bytes.Length;
        }
        return new ModuleDataShipment(data.Module, data.Head, files.Count > 0, files.ToArray());
    }

    private async Task EnsureLocalInstalledAsync(string module, string head, CancellationToken cancellation)
    {
        if (_modules.Modules.Any(item => item.ModuleName.Equals(module, StringComparison.OrdinalIgnoreCase) && item.Attached))
            return;
        var artifact = await ArtifactForAsync(module, cancellation).ConfigureAwait(false);
        if (artifact != null)
            InstallLocal(artifact, head, recoverOnly: true);
    }

    private async Task EnsurePeerInstalledAsync(PeerSession peer, string module, string head, CancellationToken cancellation)
    {
        var artifact = await ArtifactForAsync(module, cancellation).ConfigureAwait(false);
        if (artifact == null)
            return;
        var noted = await InstallOnPeerAsync(peer, module, artifact, head, cancellation, recoverOnly: true)
            .ConfigureAwait(false);
        if (noted.Contains("未能", StringComparison.Ordinal) || noted.Contains("失败", StringComparison.Ordinal))
            throw new IOException(noted);
    }

    private async Task<PackageArtifact?> ArtifactForAsync(string module, CancellationToken cancellation)
    {
        var file = Path.Combine(_modules.ModulesDirectory, module + ModuleNupkg.Extension);
        if (File.Exists(file))
            return await _cache.ImportAsync(file, cancellation).ConfigureAwait(false);
        return Artifacts().FirstOrDefault(item => item.Module.Equals(module, StringComparison.OrdinalIgnoreCase)
            && File.Exists(_cache.PathFor(item.Hash)));
    }

    private async Task<JsonElement> HandleModuleDataAsync(PeerSession peer, string operation, JsonElement payload, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        switch (operation)
        {
            case "module.data.send" when peer.SharedChunkTransfers:
                await SendPlacementDataAsync(peer, Decode<ModuleDataRequest>(payload), cancellation).ConfigureAwait(false);
                return Encode(true);
            case "module.data.accept":
                AcceptShipment(peer, Decode<ModuleDataShipment>(payload));
                return Encode(true);
            case "module.data.offer":
                return Encode(OfferShipment(peer, Decode<ModuleDataRequest>(payload)));
            case "module.data.taken":
                TakeShipment(peer, Decode<ModuleDataRequest>(payload));
                return Encode(true);
            default:
                throw new InvalidOperationException("未知模块数据操作。");
        }
    }

    private void AcceptShipment(PeerSession peer, ModuleDataShipment shipment)
    {
        ValidateModuleDataReceiver(peer, shipment.Module, shipment.Head);
        if (Moved(shipment.Module + "\n" + shipment.Head))
            return;
        if (shipment.Present)
            ReplaceModuleData(shipment);
        MarkMoved(shipment.Module + "\n" + shipment.Head);
    }

    private void ValidateModuleDataReceiver(PeerSession peer, string module, string headId)
    {
        var state = _ownership.State(module);
        var head = RequireHead(module, headId, state);
        if (state.OwnerNodeId != _identity.NodeId || DataSource(head) != peer.Id)
            throw new InvalidOperationException("只有执行节点接收上一个装载机的模块数据。");
    }

    private ModuleDataShipment OfferShipment(PeerSession peer, ModuleDataRequest request)
    {
        var state = _ownership.State(request.Module);
        var head = RequireHead(request.Module, request.Head, state);
        if (state.OwnerNodeId != peer.Id || DataSource(head) != _identity.NodeId)
            throw new InvalidOperationException("模块数据只从原来的执行节点交出。");
        if (Moved(request.Module + "\n" + request.Head))
            return new ModuleDataShipment(request.Module, request.Head, false, []);
        return ReadShipment(request.Module, request.Head);
    }

    private void TakeShipment(PeerSession peer, ModuleDataRequest request)
    {
        var state = _ownership.State(request.Module);
        var head = RequireHead(request.Module, request.Head, state);
        if (state.OwnerNodeId != peer.Id || DataSource(head) != _identity.NodeId)
            throw new InvalidOperationException("模块数据只从原来的执行节点交出。");
        var key = request.Module + "\n" + request.Head;
        if (Moved(key)) return;
        MarkMoved(key);
        DeleteModuleData(request.Module);
    }

    private OwnershipDecision RequireHead(string module, string head, OwnershipState state)
    {
        if (state.Conflict || state.Heads.Length != 1 || !string.Equals(state.Heads[0], head, StringComparison.Ordinal))
            throw new InvalidOperationException("模块装载修订已改变，未转移数据。");
        return _ownership.Read().Single(item => item.Id == head && item.Module.Equals(module, StringComparison.OrdinalIgnoreCase));
    }

    private string? DataSource(OwnershipDecision head)
    {
        if (head.Reason == "adopt")
            return null;
        var history = _ownership.Read().Where(item => item.Module.Equals(head.Module, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<(string Id, int Distance)>(head.Parents.Select(id => (id, 1)));
        var found = new HashSet<string>(StringComparer.Ordinal);
        var bestDistance = int.MaxValue;
        while (pending.Count > 0)
        {
            var (id, distance) = pending.Dequeue();
            if (distance > bestDistance) break;
            if (!seen.Add(id) || !history.TryGetValue(id, out var decision))
                continue;
            if (decision.OwnerNodeId != null)
            {
                found.Add(decision.OwnerNodeId);
                bestDistance = distance;
                continue;
            }
            foreach (var parent in decision.Parents)
                pending.Enqueue((parent, distance + 1));
        }
        if (found.Count > 1)
            throw new InvalidOperationException("模块数据有多个来源，须先确认保留哪一份。");
        var source = found.SingleOrDefault();
        return source == head.OwnerNodeId ? null : source;
    }

    private void ReplaceModuleData(ModuleDataShipment shipment)
    {
        var root = ModuleDataDirectoryChecked(shipment.Module);
        var attached = _modules.Modules.Any(item =>
            item.ModuleName.Equals(shipment.Module, StringComparison.OrdinalIgnoreCase) && item.Attached);
        if (attached)
        {
            if (!_modules.CanRetire(shipment.Module))
                throw new InvalidOperationException("模块实例不能安全卸下，模块数据还留在原执行节点。");
            var unloaded = _modules.Unload(shipment.Module);
            if (!unloaded.Success)
                throw new InvalidOperationException(unloaded.Message);
        }
        WriteDirectory(root, shipment.Files);
        if (!attached)
            return;
        var file = Path.Combine(_modules.ModulesDirectory, shipment.Module + ModuleNupkg.Extension);
        if (!File.Exists(file))
            return;
        _suspended.TryRemove(shipment.Module, out _);
        var installed = _modules.InstallPackage(file);
        if (!installed.Success)
            throw new InvalidOperationException(installed.Message);
    }

    private ModuleDataShipment ReadShipment(string module, string head)
    {
        var root = ModuleDataDirectoryChecked(module);
        if (!Directory.Exists(root))
            return new ModuleDataShipment(module, head, false, []);
        var files = new List<ModuleDataFile>();
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = new DirectoryInfo(pending.Pop());
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            foreach (var child in directory.EnumerateDirectories())
            {
                if (!child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    pending.Push(child.FullName);
            }
            foreach (var file in directory.EnumerateFiles())
            {
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                total += file.Length;
                if (total > MaximumModuleDataBytes || files.Count >= MaximumModuleDataFiles)
                    throw new InvalidDataException("模块数据超过可随装载转移的上限。");
                var relative = Path.GetRelativePath(root, file.FullName).Replace('\\', '/');
                SafeRelative(relative);
                files.Add(new ModuleDataFile(relative, File.ReadAllBytes(file.FullName)));
            }
        }
        return new ModuleDataShipment(module, head, files.Count > 0, files.ToArray());
    }

    private void DeleteModuleData(string module)
    {
        var root = ModuleDataDirectoryChecked(module);
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private string ModuleDataDirectoryChecked(string module)
    {
        if (!RuntimeModulePackageStore.IsSafeModuleName(module) || string.IsNullOrWhiteSpace(_modules.ModuleDataRoot))
            throw new InvalidDataException("模块数据目录无效。");
        var root = Path.GetFullPath(_modules.ModuleDataDirectory(module));
        var parent = Path.GetFullPath(_modules.ModuleDataRoot!);
        var prefix = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(root), module, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模块数据目录不在 ModuleData 下。");
        return root;
    }

    private static void WriteDirectory(string root, ModuleDataFile[] files)
    {
        var fullRoot = Path.GetFullPath(root);
        var staging = fullRoot + ".incoming-" + Guid.NewGuid().ToString("N");
        var backup = fullRoot + ".previous-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        var movedAside = false;
        try
        {
            foreach (var file in files)
            {
                var relative = SafeRelative(file.Path);
                var target = Path.GetFullPath(Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar)));
                var prefix = staging.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("模块数据路径无效。");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, file.Bytes);
            }
            if (Directory.Exists(fullRoot))
            {
                Directory.Move(fullRoot, backup);
                movedAside = true;
            }
            Directory.Move(staging, fullRoot);
            if (movedAside)
                Directory.Delete(backup, recursive: true);
        }
        catch
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            if (movedAside && !Directory.Exists(fullRoot) && Directory.Exists(backup))
                Directory.Move(backup, fullRoot);
            throw;
        }
    }

    private static string SafeRelative(string relative)
    {
        var normalized = relative.Replace('\\', '/');
        if (normalized.Length == 0 || normalized.StartsWith('/') || normalized.Contains(':'))
            throw new InvalidDataException("模块数据路径无效。");
        foreach (var part in normalized.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidDataException("模块数据路径无效。");
        }
        return normalized;
    }

    private bool Moved(string key)
        => NodeStateFile.Read(MovedPath, () => Array.Empty<string>()).Contains(key, StringComparer.Ordinal);

    private void MarkMoved(string key)
        => NodeStateFile.Update(MovedPath, () => Array.Empty<string>(),
            items => items.Contains(key, StringComparer.Ordinal) ? items : items.Append(key).ToArray());
}
