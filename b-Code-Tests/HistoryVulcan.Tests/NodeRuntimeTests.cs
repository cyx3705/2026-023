using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using HistoryVulcan.Core.Commands;
using HistoryVulcan.Services.Modules;
using HistoryVulcan.Services.Nodes;
using Xunit;

namespace HistoryVulcan.Tests;

[Collection(RuntimeModulePackageCollection.Name)]
public sealed class NodeRuntimeTests
{
    [Fact]
    public async Task CacheDistinguishesSameVersionAndRejectsCorruptOrPartialContent()
    {
        using var temp = new TemporaryDirectory();
        var store = new PackageArtifactStore(Path.Combine(temp.Path, "cache"));
        var first = RuntimeModulePackageTests.CreatePackage(temp.Path, "first", "contextfixture", "v1.0.0", marker: "one");
        var second = RuntimeModulePackageTests.CreatePackage(temp.Path, "second", "contextfixture", "v1.0.0", marker: "two");
        var a = await store.ImportAsync(first);
        var b = await store.ImportAsync(second);
        Assert.NotEqual(a.Hash, b.Hash);
        Assert.Equal(a.Version, b.Version);
        Assert.Equal(a, await store.ImportAsync(first));
        await using var corrupt = new MemoryStream("broken"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ImportAsync(corrupt, a.Hash));
        Assert.Equal(2, Directory.GetFiles(store.Root).Length);
        Assert.Empty(new RuntimeModuleDiscoverySource(Path.Combine(temp.Path, "Modules")).Discover().Modules);
    }

    [Fact]
    public void OwnershipDecisionHashesAcceptLegacyLineEndingsAndPreserveParents()
    {
        using var temp = new TemporaryDirectory();
        const string node = "0123456789abcdef0123456789abcdef";
        var first = new ModuleOwnershipLedger(Path.Combine(temp.Path, "first"));
        var second = new ModuleOwnershipLedger(Path.Combine(temp.Path, "second"));
        var decision = first.Decide("sample", node, node, [], "assign");
        var serialized = JsonSerializer.Serialize(decision with { Id = "" }, NodeStateFile.Json);
        string HashWithNewlines(string newline) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(serialized.ReplaceLineEndings(newline))));
        Assert.Equal(HashWithNewlines("\r\n"), decision.Id);
        var legacyLinux = decision with { Id = HashWithNewlines("\n") };
        Assert.NotEqual(decision.Id, legacyLinux.Id);

        second.Merge([legacyLinux]);
        var next = second.Decide("sample", null, node, [legacyLinux.Id], "migrate");
        var fresh = new ModuleOwnershipLedger(Path.Combine(temp.Path, "fresh"));
        fresh.Merge(second.Read());
        Assert.Equal(legacyLinux.Id, Assert.Single(next.Parents));
        Assert.Equal(next.Id, Assert.Single(fresh.State("sample").Heads));
    }

    [Fact]
    public void ConcurrentOwnershipRemainsConflictUntilCausallyResolved()
    {
        using var temp = new TemporaryDirectory();
        var a = new ModuleOwnershipLedger(Path.Combine(temp.Path, "a"));
        var b = new ModuleOwnershipLedger(Path.Combine(temp.Path, "b"));
        var left = Guid.NewGuid().ToString("N");
        var right = Guid.NewGuid().ToString("N");
        a.Decide("sample", left, left, [], "initial");
        b.Merge(a.Read());
        a.Decide("sample", null, left, a.State("sample").Heads, "park");
        b.Decide("sample", right, right, b.State("sample").Heads, "takeover");
        a.Merge(b.Read());
        Assert.True(a.State("sample").Conflict);
        Assert.Null(a.State("sample").OwnerNodeId);
        Assert.Throws<InvalidOperationException>(() => a.Decide("sample", left, left, [], "stale"));
        a.Decide("sample", right, left, a.State("sample").Heads, "resolve");
        b.Merge(a.Read());
        Assert.False(b.State("sample").Conflict);
        Assert.Equal(right, b.State("sample").OwnerNodeId);
        var bad = a.Read()[0] with { OwnerNodeId = right };
        Assert.Throws<InvalidDataException>(() => b.Merge([bad]));
    }

    [Fact]
    public async Task BidirectionalTlsCallbacksDoNotBlockTheReaderAndWritesAreNotReplayed()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        var calls = 0;
        NodeConnection? left = null;
        await using var right = new NodeConnection(pair.RightStream, async (operation, _, cancellation) =>
        {
            Interlocked.Increment(ref calls);
            if (operation == "hang") await Task.Delay(1000, cancellation);
            return JsonSerializer.SerializeToElement(true);
        });
        left = new NodeConnection(pair.LeftStream, (_, _, _) => Task.FromResult(JsonSerializer.SerializeToElement(true)));
        await using (left)
        {
            Assert.True((await left.RequestAsync("write", new { }, TimeSpan.FromSeconds(3))).GetBoolean());
            Assert.True((await right.RequestAsync("reverse", new { }, TimeSpan.FromSeconds(3))).GetBoolean());
            var exception = await Assert.ThrowsAsync<IOException>(() => left.RequestAsync("hang", new { }, TimeSpan.FromMilliseconds(100)));
            Assert.Contains("未知", exception.Message);
            Assert.Equal(2, calls);
        }
    }

    [Fact]
    public async Task OversizedReplyFailsPromptlyWithoutInterruptingOtherCommands()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        var executions = 0;
        await using var server = new NodeConnection(pair.RightStream, (operation, _, _) =>
        {
            if (operation == "large")
            {
                Interlocked.Increment(ref executions);
                return Task.FromResult(JsonSerializer.SerializeToElement(new string('a', 4 * 1024 * 1024)));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(true));
        });
        await using var client = new NodeConnection(pair.LeftStream, (_, _, _) => Task.FromResult(
            JsonSerializer.SerializeToElement(true)));
        var deadline = TimeSpan.FromSeconds(3);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.RequestAsync("large", new { }, deadline));
        Assert.Contains("4 MiB", error.Message);
        Assert.Equal(1, executions);
        Assert.True((await client.RequestAsync("next", new { }, deadline)).GetBoolean());
        Assert.True(client.Connected && server.Connected);
    }

    [Fact]
    public async Task NodeServiceKeepsCheckingCatalogDuringPackageSyncAndReconnects()
    {
        using var temp = new TemporaryDirectory();
        var stateRoot = Path.Combine(temp.Path, "Nodes");
        var log = new RecordingLog();
        var bus = new CommandBus(new CommandRegistry(), log);
        using var modules = new ModuleHost(new RuntimeModuleDiscoverySource(Path.Combine(temp.Path, "Modules")), log)
        { EnableFileWatching = false };
        modules.Attach(bus.Registry, bus);
        await using var service = new NodeService(temp.Path, bus, modules);
        var clientId = service.Identity.NodeId;
        using var clientCertificate = NodeCertificateStore.Load(stateRoot, clientId);
        var serverId = Guid.NewGuid().ToString("N");
        using var serverCertificate = NodeTlsTransport.CreateCertificate(serverId);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "pending", "contextfixture", "v1.0.0");
        var store = new PackageArtifactStore(Path.Combine(stateRoot, "Cache"));
        var artifact = await store.ImportAsync(package);
        NodeStateFile.Update(Path.Combine(stateRoot, "artifacts.json"), () => Array.Empty<PackageArtifact>(), _ => new[] { artifact });
        service.Configure(new NodeOptions(clientId, "127.0.0.1", 0,
            new NodePeer(serverId, NodeTlsTransport.Fingerprint(serverCertificate), "127.0.0.1", port)), syncPackages: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        service.Start();
        var snapshot = JsonSerializer.SerializeToElement(new NodeSnapshot(serverId, clientId, [], [], []));
        var packageCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalogWhileWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverPeer = new NodePeer(clientId, NodeTlsTransport.Fingerprint(clientCertificate), "127.0.0.1", port);
        async Task<Stream> AcceptAsync()
        {
            var tcp = await listener.AcceptTcpClientAsync(deadline.Token);
            return await NodeTlsTransport.AcceptAsync(tcp, serverPeer, serverCertificate, deadline.Token);
        }

        await using (var server = new NodeConnection(await AcceptAsync(), async (operation, _, stopping) =>
        {
            if (operation == "package.has")
            {
                packageCheck.TrySetResult();
                await Task.Delay(Timeout.Infinite, stopping);
            }
            Assert.Equal("snapshot", operation);
            if (packageCheck.Task.IsCompleted) catalogWhileWaiting.TrySetResult();
            return snapshot;
        }))
        {
            await packageCheck.Task.WaitAsync(deadline.Token);
            await catalogWhileWaiting.Task.WaitAsync(deadline.Token);
            Assert.True(service.Runtime!.IsConnected(serverId));
        }

        await using var reconnected = new NodeConnection(await AcceptAsync(), (operation, _, _) => Task.FromResult(
            operation == "package.has" ? JsonSerializer.SerializeToElement(true) : snapshot));
        await service.EnsureConnectedAsync(serverId, deadline.Token);
        Assert.True(service.Runtime!.IsConnected(serverId));
    }

    [Fact]
    public async Task TlsRejectsUnpairedCertificate()
    {
        using var a = NodeTlsTransport.CreateCertificate(Guid.NewGuid().ToString("N"));
        using var b = NodeTlsTransport.CreateCertificate(Guid.NewGuid().ToString("N"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = NodeTlsTransport.ConnectAsync(new NodePeer(b.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false),
            new string('0', 64), "127.0.0.1", port), a, deadline.Token);
        using var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
        var server = NodeTlsTransport.AcceptAsync(accepted, new NodePeer(a.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false),
            NodeTlsTransport.Fingerprint(a), "127.0.0.1", port), b, deadline.Token);
        await Assert.ThrowsAnyAsync<Exception>(async () => await client);
        try { await using var ignored = await server; } catch (Exception) { }
    }

    [Fact]
    public async Task RemoteDeliveryRoutesCommandsConfirmationAndEventsWithoutLoadingTheCache()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        a.Runtime.Attach(pair.LeftStream);
        b.Runtime.Attach(pair.RightStream);
        await a.Runtime.SynchronizeAsync();
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var delivery = await a.Runtime.DeliverAsync(package, pair.B.NodeId, _ => true);
        Assert.True(delivery.Success, delivery.Error);
        Assert.Empty(a.Modules.Modules);
        Assert.True(Assert.Single(b.Modules.Modules).Attached);
        Assert.Equal(delivery.Artifact.Hash, Assert.Single(b.Modules.Modules).PackageHash);
        var inventory = Assert.Single(a.Runtime.RemoteModules);
        Assert.Equal(pair.B.NodeId, inventory.NodeId);
        Assert.Equal("contextfixture", inventory.Module.Name);
        Assert.Equal("v1.0.0", inventory.Module.Version);
        Assert.True((await a.Bus.ExecuteAsync("contextfixture.context-probe", "test")).Success);

        var confirmed = 0;
        var callerSession = new AsyncLocal<string?>();
        a.Bus.Confirmation = new TestConfirmation(_ =>
        {
            if (callerSession.Value != "originating browser") return false;
            confirmed++;
            return true;
        });
        b.Bus.Registry.Register(new CommandDescriptor
        {
            Name = "contextfixture.confirm",
            Level = CommandLevel.Ask,
            Summary = "confirm",
            Handler = CommandDescriptor.Sync(_ => CommandResult.Ok(b.Bus.RequestConfirmation("nested") ? "approved" : "denied")),
        }, "module:contextfixture");
        // The instance has acquired a command after installation; refresh the advertised metadata.
        await a.Runtime.SynchronizeAsync();
        callerSession.Value = "originating browser";
        var asked = await a.Bus.InvokeAsync("contextfixture.confirm", "test").WaitAsync(TimeSpan.FromSeconds(10));
        callerSession.Value = null;
        Assert.True(asked.Success, asked.Message);
        Assert.Equal("approved", asked.Message);
        Assert.Equal(2, confirmed);

        var evt = new TaskCompletionSource<HistoryVulcan.Core.Modules.BusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = a.Bus.Events.Subscribe("contextfixture.changed", "test", item => evt.TrySetResult(item));
        Assert.True((await a.Bus.InvokeAsync("contextfixture.context-publish topic=contextfixture.changed", "test")).Success);
        var received = await evt.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("node:" + pair.B.NodeId, received.Source);
        Assert.True((await a.Runtime.VerifyDeliveryAsync(delivery, default)).Success);
        var repeat = await a.Runtime.DeliverAsync(package, pair.B.NodeId, _ => true);
        Assert.Equal(delivery.Installation!.InstanceId, repeat.Installation!.InstanceId);
    }

    [Fact]
    public async Task HostedPageContractsFollowTheOwnerAndKeepOtherInternalCommandsPrivate()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        await using var link = a.Runtime.Attach(pair.LeftStream);
        await using var ownerLink = b.Runtime.Attach(pair.RightStream);
        await a.Runtime.SynchronizeAsync();
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0", ui: true);
        var delivered = await a.Runtime.DeliverAsync(package, pair.B.NodeId, _ => true);
        Assert.True(delivered.Success, delivered.Error);
        var installation = Assert.IsType<NodeInstallation>(delivered.Installation);

        void Register(string name, bool readOnly = true)
            => b.Bus.Registry.Register(new CommandDescriptor
            {
                Name = name,
                CommandClass = "ui",
                Summary = "test page protocol",
                HiddenReason = "local UI",
                Readonly = readOnly,
                Handler = CommandDescriptor.Sync(_ => CommandResult.Ok("on owner", new { node = pair.B.NodeId })),
            }, "module:contextfixture");

        foreach (var name in new[] { "describe", "actions", "data", "private" })
            Register("contextfixture.ui." + name);
        Register("unrelated.ui.describe");

        var changed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = a.Bus.Events.Subscribe("vulcan.node.pages.changed", "test", evt => changed.TrySetResult(evt.Payload));
        await a.Runtime.SynchronizeAsync();
        var notice = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("contextfixture", Assert.Single(notice.GetProperty("domains").EnumerateArray()).GetString());
        foreach (var operation in new[] { "describe", "actions", "data" })
        {
            var name = "contextfixture.ui." + operation;
            Assert.True(a.Bus.Registry.TryGet(name, out var descriptor));
            Assert.NotNull(descriptor.HiddenReason);
            Assert.True(descriptor.Readonly);
            var response = await a.Bus.InvokeAsync(name, "test");
            Assert.True(response.Success, response.Message);
            Assert.Equal(pair.B.NodeId, Assert.IsType<JsonElement>(response.Data).GetProperty("node").GetString());
        }
        Assert.False(a.Bus.Registry.TryGet("contextfixture.ui.private", out _));
        Assert.False(a.Bus.Registry.TryGet("unrelated.ui.describe", out _));

        var head = Assert.Single(a.Runtime.Ownership.State("contextfixture").Heads);
        async Task<bool> InvokeOverWire(string name, bool hostedPage)
        {
            var call = new NodeCommandCall(Guid.NewGuid().ToString("N"), name, installation.Module,
                installation.InstanceId, installation.PackageHash, head, true) { HostedPage = hostedPage };
            return (await link.RequestAsync("execute", call, TimeSpan.FromSeconds(10))).GetProperty("success").GetBoolean();
        }
        Assert.False(await InvokeOverWire("contextfixture.ui.describe", hostedPage: false));
        Assert.False(await InvokeOverWire("contextfixture.ui.private", hostedPage: true));

        b.Bus.Registry.Unregister("contextfixture.ui.data");
        Register("contextfixture.ui.data", readOnly: false);
        Assert.False(await InvokeOverWire("contextfixture.ui.data", hostedPage: true));
        await a.Runtime.SynchronizeAsync();
        Assert.False(a.Bus.Registry.TryGet("contextfixture.ui.data", out _));

        await link.DisposeAsync();
        await ownerLink.DisposeAsync();
        var unavailable = await a.Bus.InvokeAsync("contextfixture.ui.describe", "test");
        Assert.False(unavailable.Success);
        Assert.Contains("离线", unavailable.Message);

        await using var resumedPair = await Pair.Connect(pair.A, pair.B);
        await using var resumedLink = a.Runtime.Attach(resumedPair.LeftStream);
        await using var resumedOwnerLink = b.Runtime.Attach(resumedPair.RightStream);
        var resumed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumedSubscription = a.Bus.Events.Subscribe(
            "vulcan.node.pages.changed", "resumed-test", evt => resumed.TrySetResult(evt.Payload));
        await a.Runtime.SynchronizeAsync();
        var resumedNotice = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("contextfixture", Assert.Single(resumedNotice.GetProperty("domains").EnumerateArray()).GetString());
        Assert.True((await a.Bus.InvokeAsync("contextfixture.ui.describe", "test")).Success);
        Assert.Equal(installation.InstanceId, Assert.Single(b.Modules.Modules).InstanceId);
    }

    [Fact]
    public async Task ThreeNodesKeepPeerSessionsIndependentAndDeliverOnlyToTheSelectedNode()
    {
        using var temp = new TemporaryDirectory();
        await using var first = await Pair.Create(temp.Path);
        var cId = new NodeIdentity(Guid.NewGuid().ToString("N"), first.A.LogicalHostId);
        await using var second = await Pair.Connect(first.A, cId);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), first.A, first.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), first.B, first.A);
        await using var c = new TestNode(Path.Combine(temp.Path, "c"), cId, first.A);
        a.Runtime.Attach(first.LeftStream);
        b.Runtime.Attach(first.RightStream);
        await a.Runtime.SynchronizeAsync();

        a.Runtime.AddPeer(cId.NodeId, "云端", syncPackages: false);
        c.Runtime.AddMember(first.B.NodeId);
        await using var cloud = a.Runtime.Attach(cId.NodeId, second.LeftStream);
        c.Runtime.Attach(second.RightStream);
        await a.Runtime.SynchronizeAsync();
        Assert.Equal(3, a.Runtime.Devices().Count(device => device.Connected));
        Assert.Equal("云端", a.Runtime.Devices().Single(device => device.Id == cId.NodeId).Label);
        Assert.Empty(c.Runtime.KnownArtifacts);

        await first.DisposeAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (a.Runtime.Devices().Single(device => device.Id == first.B.NodeId).Connected)
            await Task.Delay(10, timeout.Token);

        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var delivered = await a.Runtime.DeliverAsync(package, cId.NodeId, _ => true, timeout.Token);
        Assert.True(delivered.Success, delivered.Error);
        Assert.Equal(cId.NodeId, delivered.Installation?.NodeId);
        Assert.Contains(first.B.NodeId, delivered.PendingSync);
        Assert.Empty(a.Modules.Modules);
        Assert.Empty(b.Modules.Modules);
        Assert.Empty(b.Runtime.KnownArtifacts);
        Assert.True(Assert.Single(c.Modules.Modules).Attached);
        Assert.True((await a.Bus.InvokeAsync("contextfixture.context-probe", "test")).Success);
        Assert.True((await a.Runtime.VerifyDeliveryAsync(delivered, timeout.Token)).Success);
    }

    [Fact]
    public async Task PlaceOnThePeerInstallsAfterThePeerStopsThePreviousInstance()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        a.Runtime.Attach(pair.LeftStream);
        b.Runtime.Attach(pair.RightStream);
        await a.Runtime.SynchronizeAsync();
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var installed = await a.Runtime.DeliverAsync(package, pair.A.NodeId, _ => true);
        Assert.True(installed.Success, installed.Error);
        Assert.True(Assert.Single(a.Modules.Modules).Attached);

        var moved = await a.Runtime.PlaceAsync("contextfixture", pair.B.NodeId, CancellationToken.None);

        Assert.Contains("已装到所选设备", moved, StringComparison.Ordinal);
        Assert.Empty(a.Modules.Modules);
        Assert.True(Assert.Single(b.Modules.Modules).Attached);
        Assert.Equal(pair.B.NodeId, a.Runtime.Ownership.State("contextfixture").OwnerNodeId);
    }

    [Fact]
    public async Task FrontendCapabilityUsesTheSameOwnerForInstallMigrationRoutingAndRemoval()
    {
        const string module = "contextfixture";
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var source = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var target = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        source.Runtime.Attach(pair.LeftStream);
        target.Runtime.Attach(pair.RightStream);
        await source.Runtime.SynchronizeAsync();
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "frontend", module, "v1.0.0", ui: true, frontend: true);
        var prior = Environment.GetEnvironmentVariable(ContextAwareFixture.FrontendVariable);
        Environment.SetEnvironmentVariable(ContextAwareFixture.FrontendVariable, "1");
        try
        {
            var first = await source.Runtime.DeliverAsync(package, "local", _ => true);
            Assert.True(first.Success, first.Error);
            Assert.Equal(pair.A.NodeId, source.Runtime.Ownership.State(module).OwnerNodeId);
            Assert.Equal(module, source.Bus.FrontendOwner);
            Assert.Null(target.Bus.FrontendOwner);
            var duplicate = await source.Runtime.DeliverAsync(package, pair.B.NodeId, _ => true);
            Assert.False(duplicate.Success);
            Assert.Contains("迁移", duplicate.Error);
            var originalData = Path.Combine(temp.Path, "a", "ModuleData", module, "settings.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(originalData)!);
            File.WriteAllText(originalData, "settings");
            var placement = await source.Runtime.PlaceAsync(module, pair.B.NodeId, default, requireConnected: true);
            Assert.Contains("已装到所选设备", placement);
            Assert.Empty(source.Modules.Modules);
            Assert.Null(source.Bus.FrontendOwner);
            Assert.Equal(module, target.Bus.FrontendOwner);
            Assert.Equal(pair.B.NodeId, target.Runtime.Ownership.State(module).OwnerNodeId);
            Assert.False(File.Exists(originalData));
            Assert.Equal("settings", File.ReadAllText(Path.Combine(temp.Path, "b", "ModuleData", module, "settings.txt")));
            Assert.False((await source.Runtime.VerifyDeliveryAsync(first, default)).Success);
            Assert.Equal("node:" + pair.B.NodeId, source.Bus.Registry.GetSource(module + ".context-probe"));
            Assert.True((await source.Bus.InvokeAsync(module + ".context-probe", "test")).Success);

            Assert.Contains("已装到所选设备",
                await target.Runtime.PlaceAsync(module, pair.A.NodeId, default, requireConnected: true));
            Assert.Empty(target.Modules.Modules);
            Assert.Equal(module, source.Bus.FrontendOwner);
            Assert.Equal("settings", File.ReadAllText(originalData));
            Assert.Contains("不装载", await source.Runtime.PlaceAsync(module, "none", default));
            Assert.Empty(source.Modules.Modules);
            Assert.Null(source.Bus.FrontendOwner);
            Assert.Null(source.Runtime.Ownership.State(module).OwnerNodeId);
            Assert.False((await target.Bus.InvokeAsync(module + ".context-probe", "test")).Success);
        }
        finally { Environment.SetEnvironmentVariable(ContextAwareFixture.FrontendVariable, prior); }
    }

    [Fact]
    public async Task StablePeerChecksRevisionsAndResendsFullCatalogWhenEitherSideChanges()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var current = new TestNode(Path.Combine(temp.Path, "current"), pair.A, pair.B);
        current.Runtime.Attach(pair.LeftStream);
        var remote = new NodeSnapshot(pair.B.NodeId, pair.B.LogicalHostId, [], [], [])
        {
            SnapshotRevisions = true,
            MultiNode = true,
        };
        static string Revision(NodeSnapshot snapshot, string lineEnding)
        {
            var pretty = JsonSerializer.Serialize(snapshot, NodeStateFile.Json).ReplaceLineEndings(lineEnding);
            using var wire = JsonDocument.Parse(pretty);
            var compact = JsonSerializer.SerializeToUtf8Bytes(wire.RootElement);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(compact));
        }
        Assert.Equal(Revision(remote, "\n"), Revision(remote, "\r\n"));
        var fullSnapshots = 0;
        var probes = 0;
        string? accepted = null;
        await using var peer = new NodeConnection(pair.RightStream, (operation, request, _) =>
        {
            if (operation == "snapshot")
            {
                fullSnapshots++;
                accepted = Revision(request.Deserialize<NodeSnapshot>(NodeStateFile.Json)!, "\r\n");
                return Task.FromResult(JsonSerializer.SerializeToElement(remote, NodeStateFile.Json));
            }
            Assert.Equal("snapshot.probe", operation);
            Assert.True(request.GetRawText().Length < 250);
            probes++;
            var check = request.Deserialize<NodeSnapshotProbe>(NodeStateFile.Json)!;
            return Task.FromResult(JsonSerializer.SerializeToElement(
                check.LocalRevision == accepted && check.RemoteRevision == Revision(remote, "\n")));
        });

        await current.Runtime.SynchronizeAsync();
        var handshakeCount = fullSnapshots;
        var handshakeProbes = probes;
        await current.Runtime.SynchronizeAsync();
        Assert.Equal(handshakeCount, fullSnapshots);
        Assert.True(probes > handshakeProbes);

        var decision = current.Runtime.Ownership.Decide("sample", pair.A.NodeId, pair.A.NodeId, [], "assign");
        await current.Runtime.SynchronizeAsync();
        Assert.Equal(handshakeCount + 1, fullSnapshots);

        remote = remote with { Ownership = [decision], HostVersion = "8.0.5" };
        await current.Runtime.SynchronizeAsync();
        Assert.Equal(handshakeCount + 2, fullSnapshots);
    }

    [Fact]
    public async Task OldPeerAdvertisingAnUnownedRunningModuleCannotCauseAnotherCopyToStart()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var current = new TestNode(Path.Combine(temp.Path, "current"), pair.A, pair.B);
        var oldCatalog = new NodeSnapshot(pair.B.NodeId, pair.B.LogicalHostId, [], [], [])
        {
            Modules = [new NodeModuleSummary("contextfixture", "v1.0.0", "old running instance")],
        };
        current.Runtime.Attach(pair.LeftStream);
        await using var legacy = new NodeConnection(pair.RightStream, (operation, _, _) =>
            Task.FromResult(operation == "snapshot" ? JsonSerializer.SerializeToElement(oldCatalog, NodeStateFile.Json)
                : throw new InvalidOperationException(operation)));
        await current.Runtime.SynchronizeAsync();
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var delivery = await current.Runtime.DeliverAsync(package, "local", _ => true);
        Assert.False(delivery.Success);
        Assert.Contains("未纳入归属账本", delivery.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => current.Runtime.PlaceAsync("contextfixture", "local", default));
        Assert.Empty(current.Modules.Modules);
        Assert.Empty(current.Runtime.Ownership.State("contextfixture").Heads);
    }

    [Fact]
    public async Task AdoptUsesExistingLocalStateInsteadOfAnOutdatedHistoricalOwner()
    {
        const string module = "contextfixture";
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var current = new TestNode(Path.Combine(temp.Path, "current"), pair.A, pair.B);
        await using var previous = new TestNode(Path.Combine(temp.Path, "previous"), pair.B, pair.A);
        var historical = current.Runtime.Ownership.Decide(module, pair.B.NodeId, pair.B.NodeId, [], "initial-install");
        var unowned = current.Runtime.Ownership.Decide(module, null, pair.B.NodeId, [historical.Id], "migrate");
        current.Runtime.Attach(pair.LeftStream);
        previous.Runtime.Attach(pair.RightStream);
        await current.Runtime.SynchronizeAsync();
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", module, "v1.0.0");
        Directory.CreateDirectory(current.Modules.ModulesDirectory);
        File.Copy(package, Path.Combine(current.Modules.ModulesDirectory, module + ".nupkg"));
        var currentData = Path.Combine(temp.Path, "current", "ModuleData", module, "settings.txt");
        var oldData = Path.Combine(temp.Path, "previous", "ModuleData", module, "settings.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(currentData)!);
        Directory.CreateDirectory(Path.GetDirectoryName(oldData)!);
        File.WriteAllText(currentData, "live");
        File.WriteAllText(oldData, "historical");

        Assert.Empty(current.Modules.Modules);
        var owned = await current.Runtime.ChangeOwnershipAsync(module, "local", [unowned.Id],
            "adopt", "follow-load", _ => true, default);
        Assert.Equal(pair.A.NodeId, owned.OwnerNodeId);
        var delivery = await current.Runtime.DeliverAsync(package, "local", _ => true);
        Assert.True(delivery.Success, delivery.Error);
        await current.Runtime.SynchronizeAsync();
        Assert.True(Assert.Single(current.Modules.Modules).Attached);
        Assert.Empty(previous.Modules.Modules);
        Assert.Equal("live", File.ReadAllText(currentData));
        Assert.Equal("historical", File.ReadAllText(oldData));
    }

    [Fact]
    public void ExecutionReconcileFollowsTheExecutingPartyAndDoesNotPreferAComputer()
    {
        using var temp = new TemporaryDirectory();
        var left = Guid.NewGuid().ToString("N");
        var right = Guid.NewGuid().ToString("N");
        var parked = new ModuleOwnershipLedger(Path.Combine(temp.Path, "parked"));
        var loaded = new ModuleOwnershipLedger(Path.Combine(temp.Path, "loaded"));
        parked.Decide("sample", left, left, [], "initial");
        loaded.Merge(parked.Read());
        parked.Decide("sample", null, left, parked.State("sample").Heads, "park");
        loaded.Decide("sample", right, right, loaded.State("sample").Heads, "takeover");
        parked.Merge(loaded.Read());
        Assert.True(parked.TryReconcileExecution("sample"));
        Assert.Equal(right, parked.State("sample").OwnerNodeId);
        loaded.Merge(parked.Read());
        Assert.False(loaded.State("sample").Conflict);
        Assert.Equal(right, loaded.State("sample").OwnerNodeId);

        var again = new ModuleOwnershipLedger(Path.Combine(temp.Path, "again"));
        var other = new ModuleOwnershipLedger(Path.Combine(temp.Path, "other"));
        again.Decide("sample", left, left, [], "initial");
        other.Merge(again.Read());
        again.Decide("sample", left, left, again.State("sample").Heads, "stay");
        other.Decide("sample", right, right, other.State("sample").Heads, "take");
        again.Merge(other.Read());
        Assert.False(again.TryReconcileExecution("sample"));
        Assert.True(again.State("sample").Conflict);
        Assert.Null(again.State("sample").OwnerNodeId);
    }

    [Fact]
    public async Task OfflinePlaceFollowsTheExecutorAndMovesModuleDataWithoutTouchingTheProjectLibrary()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var installed = await a.Runtime.DeliverAsync(package, "local", _ => true);
        Assert.True(installed.Success, installed.Error);
        var library = Path.Combine(temp.Path, "library", "sample", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(library)!);
        File.WriteAllText(library, "project-library");
        var data = Path.Combine(temp.Path, "a", "ModuleData", "contextfixture", "state.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(data)!);
        File.WriteAllText(data, "module-state");

        var moved = await a.Runtime.PlaceAsync("contextfixture", pair.B.NodeId, CancellationToken.None);

        Assert.Contains("对端起来后同步", moved, StringComparison.Ordinal);
        Assert.Empty(a.Modules.Modules);
        Assert.Equal(pair.B.NodeId, a.Runtime.Ownership.State("contextfixture").OwnerNodeId);
        Assert.Equal("module-state", File.ReadAllText(data));
        Assert.Equal("project-library", File.ReadAllText(library));
        Assert.Equal(pair.B.NodeId, Assert.Single(a.Runtime.Scenes()).ExecutionNodeId);

        a.Runtime.Attach(pair.LeftStream);
        b.Runtime.Attach(pair.RightStream);
        await a.Runtime.SynchronizeAsync();

        Assert.Empty(a.Modules.Modules);
        Assert.True(Assert.Single(b.Modules.Modules).Attached);
        Assert.Equal("module-state", File.ReadAllText(Path.Combine(temp.Path, "b", "ModuleData", "contextfixture", "state.txt")));
        Assert.False(File.Exists(data));
        Assert.Equal("project-library", File.ReadAllText(library));
        Assert.False(File.Exists(Path.Combine(temp.Path, "b", "library", "sample", "keep.txt")));
        Assert.Equal(pair.B.NodeId, Assert.Single(a.Runtime.Scenes()).ExecutionNodeId);
        Assert.Equal(a.Runtime.Scenes(), b.Runtime.Scenes());
        Assert.True((await a.Bus.InvokeAsync("contextfixture.context-probe", "test")).Success);
    }

    [Fact]
    public async Task ModuleDataBeyondOneFrameRetriesAfterDisconnectAndUsesTheSameLinkAsModulePackages()
    {
        using var temp = new TemporaryDirectory();
        await using var interrupted = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), interrupted.A, interrupted.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), interrupted.B, interrupted.A);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var path = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        Assert.True((await a.Runtime.DeliverAsync(path, "local", _ => true, token)).Success);
        var source = Path.Combine(temp.Path, "a", "ModuleData", "contextfixture", "data.bin");
        var destination = Path.Combine(temp.Path, "b", "ModuleData", "contextfixture", "data.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var bytes = new byte[8 * 1024 * 1024];
        new Random(415).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        Assert.Contains("对端起来后同步", await a.Runtime.PlaceAsync("contextfixture", interrupted.B.NodeId, token));
        var head = a.Runtime.Ownership.State("contextfixture").Heads.Single();

        var receiving = b.Runtime.Attach(interrupted.RightStream);
        await using (var sender = new NodeConnection(interrupted.LeftStream, (_, _, _) => Task.FromResult(
            JsonSerializer.SerializeToElement(true))))
        {
            var snapshot = new NodeSnapshot(interrupted.A.NodeId, interrupted.A.LogicalHostId, a.Runtime.Ownership.Read(), [], [])
            { MultiNode = true, SharedChunkTransfers = true };
            await sender.RequestAsync("snapshot", snapshot, TimeSpan.FromSeconds(10), token);
            var offer = new TransferOffer(ModuleData: new ModuleDataTransfer("contextfixture", head, bytes.Length, new string('A', 64)));
            var started = await sender.RequestAsync("transfer.begin", offer, TimeSpan.FromSeconds(10), token);
            var id = started.GetProperty("transferId").GetString()!;
            await sender.RequestAsync("transfer.chunk", new TransferChunk(id, 0, bytes[..262144]), TimeSpan.FromSeconds(10), token);
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(destination));
        }
        await receiving.Completion.WaitAsync(token);

        await using var retry = await Pair.Connect(interrupted.A, interrupted.B);
        a.Runtime.Attach(retry.LeftStream);
        b.Runtime.Attach(retry.RightStream);
        await b.Runtime.SynchronizeAsync(token);
        await a.Runtime.SynchronizeAsync(token);
        Assert.True(a.Runtime.Connected && b.Runtime.Connected);
        Assert.False(File.Exists(source));
        Assert.True(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(destination)));
        Assert.True(Assert.Single(b.Modules.Modules).Attached);
        Assert.True((await a.Bus.InvokeAsync("contextfixture.context-probe", "test", token)).Success);
    }

    [Fact]
    public async Task RejectedModuleDataKeepsThePeerConnectionAvailable()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        var path = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        Assert.True((await a.Runtime.DeliverAsync(path, "local", _ => true)).Success);
        var file = Path.Combine(temp.Path, "a", "ModuleData", "contextfixture", "too-large");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using (var output = File.Create(file)) output.SetLength(32L * 1024 * 1024 + 1);
        await a.Runtime.PlaceAsync("contextfixture", pair.B.NodeId, CancellationToken.None);
        a.Runtime.Attach(pair.LeftStream);
        b.Runtime.Attach(pair.RightStream);
        await a.Runtime.SynchronizeAsync();
        Assert.True(a.Runtime.Connected && b.Runtime.Connected);
        Assert.True(File.Exists(file));
        Assert.Empty(b.Modules.Modules);
    }

    [Fact]
    public async Task ContradictoryOfflineLoadsDoNotPreferAComputer()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var installed = await a.Runtime.DeliverAsync(package, "local", _ => true);
        Assert.True(installed.Success, installed.Error);
        b.Runtime.Ownership.Merge(a.Runtime.Ownership.Read());
        var installedPackage = Assert.Single(Directory.GetFiles(a.Modules.ModulesDirectory, "*.nupkg"));
        Directory.CreateDirectory(b.Modules.ModulesDirectory);
        File.Copy(installedPackage, Path.Combine(b.Modules.ModulesDirectory, Path.GetFileName(installedPackage)));

        Assert.Contains("不装载", await a.Runtime.PlaceAsync("contextfixture", "none", CancellationToken.None), StringComparison.Ordinal);
        Assert.Contains("已装到所选设备", await a.Runtime.PlaceAsync("contextfixture", "local", CancellationToken.None), StringComparison.Ordinal);
        Assert.Contains("已装到所选设备", await b.Runtime.PlaceAsync("contextfixture", "local", CancellationToken.None), StringComparison.Ordinal);
        Assert.Single(a.Modules.Modules);
        Assert.Single(b.Modules.Modules);

        a.Runtime.Attach(pair.LeftStream);
        b.Runtime.Attach(pair.RightStream);
        await a.Runtime.SynchronizeAsync();

        Assert.Empty(a.Modules.Modules);
        Assert.Empty(b.Modules.Modules);
        Assert.True(a.Runtime.Ownership.State("contextfixture").Conflict);
        Assert.True(b.Runtime.Ownership.State("contextfixture").Conflict);
        Assert.Empty(a.Runtime.Scenes());
        Assert.Empty(b.Runtime.Scenes());
    }

    [Fact]
    public async Task PreloadSuccessCannotMaskFailedRuntimeDeliveryAndOfflineDoesNotMoveOwnership()
    {
        using var temp = new TemporaryDirectory();
        var aId = new NodeIdentity(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        var bId = new NodeIdentity(Guid.NewGuid().ToString("N"), aId.LogicalHostId);
        await using var a = new TestNode(temp.Path, aId, bId);
        a.Runtime.PreloadStore = new PackageArtifactStore(Path.Combine(temp.Path, "preload"));
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        a.Runtime.Ownership.Decide("contextfixture", bId.NodeId, aId.NodeId, [], "initial");
        var failed = await a.Runtime.DeliverAsync(package, null, _ => true);
        Assert.False(failed.Success);
        Assert.True(failed.Preloaded);
        Assert.Equal(bId.NodeId, failed.Target);
        Assert.Empty(a.Modules.Modules);
        var stored = await a.Runtime.DeliverAsync(package, "preload", _ => true);
        Assert.True(stored.Success);
        Assert.Null(stored.Installation);
        Assert.Equal(bId.NodeId, a.Runtime.Ownership.State("contextfixture").OwnerNodeId);
    }

    [Fact]
    public async Task ReconnectRetiresOldOwnerAfterExplicitOfflineTakeover()
    {
        using var temp = new TemporaryDirectory();
        await using var pair = await Pair.Create(temp.Path);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), pair.A, pair.B);
        await using var b = new TestNode(Path.Combine(temp.Path, "b"), pair.B, pair.A);
        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var original = await a.Runtime.DeliverAsync(package, "local", _ => true);
        Assert.True(original.Success, original.Error);
        b.Runtime.Ownership.Merge(a.Runtime.Ownership.Read());
        await b.Runtime.ChangeOwnershipAsync("contextfixture", "local", b.Runtime.Ownership.State("contextfixture").Heads,
            "takeover", "follow-load", _ => true, default);
        var takeover = await b.Runtime.DeliverAsync(package, "local", _ => true);
        Assert.True(takeover.Success, takeover.Error);
        Assert.Single(a.Modules.Modules);
        a.Runtime.Attach(pair.LeftStream);
        b.Runtime.Attach(pair.RightStream);
        await a.Runtime.SynchronizeAsync();
        Assert.Empty(a.Modules.Modules);
        Assert.Single(b.Modules.Modules);
        Assert.True((await a.Bus.InvokeAsync("contextfixture.context-probe", "test")).Success);
    }

    [Fact]
    public async Task RefreshReplacesARunningLocalPackageWithTheModulesDirectory()
    {
        using var temp = new TemporaryDirectory();
        var self = new NodeIdentity(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
        var peer = new NodeIdentity(Guid.NewGuid().ToString("N"), self.LogicalHostId);
        await using var node = new TestNode(temp.Path, self, peer);
        var previous = Environment.GetEnvironmentVariable(ContextFixtureModuleInfo.VersionVariable);
        try
        {
            Environment.SetEnvironmentVariable(ContextFixtureModuleInfo.VersionVariable, "v1.0.0");
            var original = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0", marker: "one");
            var installed = await node.Runtime.DeliverAsync(original, "local", _ => true);
            Assert.True(installed.Success, installed.Error);
            var before = node.Modules.Modules.Single();
            Assert.Equal("v1.0.0", before.Version);

            Environment.SetEnvironmentVariable(ContextFixtureModuleInfo.VersionVariable, "v1.0.1");
            var newer = RuntimeModulePackageTests.CreatePackage(temp.Path, "newer", "contextfixture", "v1.0.1", marker: "two");
            File.Copy(newer, Path.Combine(node.Modules.ModulesDirectory, "contextfixture.nupkg"), overwrite: true);
            var message = await node.Runtime.RefreshDevicesAsync(CancellationToken.None);

            Assert.Contains("v1.0.1", message, StringComparison.Ordinal);
            var after = node.Modules.Modules.Single();
            Assert.Equal("v1.0.1", after.Version);
            Assert.NotEqual(before.PackageHash, after.PackageHash);
            Assert.Contains(node.Runtime.Devices(), device => device.Self && device.Id == self.NodeId && device.Label == "本机");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ContextFixtureModuleInfo.VersionVariable, previous);
        }
    }

    [Fact]
    public async Task OfflineDataSourceDoesNotBlockOnlineDeliveryWhenAnotherPeerIsConnected()
    {
        using var temp = new TemporaryDirectory();
        await using var first = await Pair.Create(temp.Path);
        var onlineId = new NodeIdentity(Guid.NewGuid().ToString("N"), first.A.LogicalHostId);
        await using var second = await Pair.Connect(first.A, onlineId);
        await using var a = new TestNode(Path.Combine(temp.Path, "a"), first.A, first.B);
        await using var onlinePeer = new TestNode(Path.Combine(temp.Path, "online"), onlineId, first.A);
        a.Runtime.AddPeer(onlineId.NodeId, "在线节点");
        await using var cloud = a.Runtime.Attach(onlineId.NodeId, second.LeftStream);
        onlinePeer.Runtime.Attach(second.RightStream);
        await a.Runtime.SynchronizeAsync();
        Assert.True(a.Runtime.Devices().Single(device => device.Id == onlineId.NodeId).Connected);
        Assert.False(a.Runtime.Devices().Single(device => device.Id == first.B.NodeId).Connected);

        var assigned = a.Runtime.Ownership.Decide("contextfixture", first.A.NodeId, first.A.NodeId, [], "assign");
        var movedOut = a.Runtime.Ownership.Decide("contextfixture", first.B.NodeId, first.A.NodeId, [assigned.Id], "migrate");
        a.Runtime.Ownership.Decide("contextfixture", first.A.NodeId, first.A.NodeId, [movedOut.Id], "migrate");

        var package = RuntimeModulePackageTests.CreatePackage(temp.Path, "candidate", "contextfixture", "v1.0.0");
        var delivered = await a.Runtime.DeliverAsync(package, "local", _ => true);
        Assert.True(delivered.Success, delivered.Error);
        Assert.Contains(first.B.NodeId, delivered.PendingSync);
        Assert.True(Assert.Single(a.Modules.Modules).Attached);
    }

    [Fact]
    public async Task AuthenticatedContextSurvivesUiDispatchAndCannotBecomeLocalApproval()
    {
        var bus = new CommandBus(new CommandRegistry(), new NullLog());
        bus.UiContext = new UnflowedContext();
        bus.Registry.Register(new CommandDescriptor
        {
            Name = "sample.inspect",
            RequiresUiThread = true,
            Summary = "inspect",
            Handler = CommandDescriptor.Sync(_ => CommandResult.Ok(NodeExecutionScope.Current != null && !LocalActionApproval.Approved ? "remote" : "wrong")),
        });
        using var approval = new LocalActionApproval(true);
        using var scope = new NodeExecutionScope(_ => false);
        var result = await bus.InvokeAsync("sample.inspect", "module:sample:local");
        Assert.Equal("remote", result.Message);
    }

    private sealed class UnflowedContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => ThreadPool.UnsafeQueueUserWorkItem(_ => callback(state), null);
    }
    private sealed class TestConfirmation(Func<string, bool> callback) : IConfirmationService
    {
        public bool Confirm(string prompt) => callback(prompt);
    }
    private sealed class TestNode : IAsyncDisposable
    {
        internal CommandBus Bus { get; } = new(new CommandRegistry(), new NullLog());
        internal ModuleHost Modules { get; }
        internal NodeRuntime Runtime { get; }
        internal TestNode(string root, NodeIdentity identity, NodeIdentity peer)
        {
            Modules = new ModuleHost(new RuntimeModuleDiscoverySource(Path.Combine(root, "Modules")), new NullLog())
            { EnableFileWatching = false, ModuleDataRoot = Path.Combine(root, "ModuleData") };
            Modules.Attach(Bus.Registry, Bus);
            Runtime = new NodeRuntime(Bus, Modules, identity, peer.NodeId, Path.Combine(root, "Nodes"), Path.Combine(root, "Cache"));
            Modules.Start();
        }
        public async ValueTask DisposeAsync() { await Runtime.DisposeAsync(); Modules.Dispose(); }
    }
    private sealed class Pair : IAsyncDisposable
    {
        internal required NodeIdentity A { get; init; }
        internal required NodeIdentity B { get; init; }
        internal required Stream LeftStream { get; init; }
        internal required Stream RightStream { get; init; }
        internal static async Task<Pair> Create(string root)
        {
            var group = Guid.NewGuid().ToString("N");
            var a = new NodeIdentity(Guid.NewGuid().ToString("N"), group);
            var b = new NodeIdentity(Guid.NewGuid().ToString("N"), group);
            return await Connect(a, b);
        }
        internal static async Task<Pair> Connect(NodeIdentity a, NodeIdentity b)
        {
            using var ca = NodeTlsTransport.CreateCertificate(a.NodeId);
            using var cb = NodeTlsTransport.CreateCertificate(b.NodeId);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var connecting = NodeTlsTransport.ConnectAsync(new NodePeer(b.NodeId, NodeTlsTransport.Fingerprint(cb), "127.0.0.1", port), ca, deadline.Token);
            var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
            var right = await NodeTlsTransport.AcceptAsync(accepted, new NodePeer(a.NodeId, NodeTlsTransport.Fingerprint(ca), "127.0.0.1", port), cb, deadline.Token);
            return new Pair { A = a, B = b, LeftStream = await connecting, RightStream = right };
        }
        public async ValueTask DisposeAsync() { await LeftStream.DisposeAsync(); await RightStream.DisposeAsync(); }
    }
}
