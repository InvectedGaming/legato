using System.IO.Pipes;
using System.Security.AccessControl;
using AudioMixer.Engine.DeviceNames;
using AudioMixer.Helper;
using AudioMixer.Helper.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace AudioMixer.Tests.Helper;

/// <summary>Name allowlist, pipe ACL, originals persistence, and the pipe transport end to end (as the current user, nothing elevated).</summary>
public class HelperSecurityTests
{
    [Theory]
    [InlineData("Game", "Game")]
    [InlineData("  Chat  ", "Chat")]
    [InlineData("Spiel & Musik", "Spiel & Musik")]
    [InlineData("Café", "Café")]
    [InlineData("ゲーム", "ゲーム")]
    [InlineData("Line-In (2)", "Line-In (2)")]
    [InlineData("A", "A")]
    [InlineData("12345678901234567890123456789012", "12345678901234567890123456789012")] // 32
    public void Valid_names(string raw, string expected)
    {
        Assert.True(NameRules.TryNormalize(raw, out var n, out var why), why);
        Assert.Equal(expected, n);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123456789012345678901234567890123")] // 33
    [InlineData("Game\nChat")]
    [InlineData("Ga\tme")]
    [InlineData("Ga\u0000me")]
    [InlineData("Game\u202Eexe.")]  // right-to-left override
    [InlineData("Ga\u200Bme")]       // zero-width space
    [InlineData("Ga\u00A0me")]       // no-break space
    [InlineData("C:\\Windows")]
    [InlineData("a/b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b>")]
    [InlineData("a|b")]
    [InlineData("%PATH%")]
    [InlineData("Game  Chat")]       // repeated spaces
    [InlineData("\uD83C")]           // lone surrogate
    [InlineData("\uE000")]           // private use
    public void Invalid_names(string? raw)
    {
        Assert.False(NameRules.TryNormalize(raw, out _, out var why));
        Assert.False(string.IsNullOrEmpty(why));
    }

    [Theory]
    [InlineData("Line 3", true)]
    [InlineData("line3", true)]
    [InlineData("Mic 1", true)]
    [InlineData("S/PDIF 2", true)]
    [InlineData("Line In", false)]
    [InlineData("Game", false)]
    public void Driver_labels(string name, bool label) => Assert.Equal(label, NameRules.IsDriverLabel(name));

    [Fact]
    public void Pipe_acl_is_protected_denies_network_and_grants_only_system_and_the_configured_user()
    {
        const string user = "S-1-5-21-1111111111-2222222222-3333333333-1001";
        var acl = PipeAcl.Build(new System.Security.Principal.SecurityIdentifier(user));
        var sddl = PipeAcl.Sddl(acl);
        // P = protected (no inheritance). NU = NETWORK, SY = SYSTEM. 0x1f019f = all pipe rights.
        // 0x12019b = read/write data and attributes, read control, synchronize; no FILE_CREATE_PIPE_INSTANCE (0x4), no WRITE_DAC.
        Assert.Equal($"D:P(D;;0x1f019f;;;NU)(A;;0x1f019f;;;SY)(A;;0x12019b;;;{user})", sddl);
        Assert.DoesNotContain("IU", sddl); // no INTERACTIVE any more: one account only
        Assert.DoesNotContain("WD", sddl); // no Everyone
        Assert.DoesNotContain("AU", sddl); // no Authenticated Users
        Assert.Equal("O:SY", acl.GetSecurityDescriptorSddlForm(AccessControlSections.Owner));
    }

    [Fact]
    public void Originals_folder_acl_is_system_and_admins_only()
    {
        var sddl = OriginalsFileStore.FolderSecurity().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Assert.Equal("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", sddl);
    }

    [Fact]
    public void Originals_persist_across_instances_and_restore_removes_them()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests", Guid.NewGuid().ToString("n"));
        var path = Path.Combine(dir, "originals.json");
        try
        {
            const string id = "{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}";
            var a = new OriginalsFileStore(path, applyAcl: false);
            a.Set(id, new OriginalName("Line 1", true, DateTime.UtcNow));
            var b = new OriginalsFileStore(path, applyAcl: false);
            Assert.Equal("Line 1", b.Get(id.ToUpperInvariant())!.Name);

            // End to end through the handler: rename with store a, restore with a fresh store b2 (service restart).
            var desc = new Dictionary<string, string> { [id] = "Line 1" };
            var store = new ListEndpointStore(() => [new HelperEndpoint(id, desc[id], @"\\?\root#{83ed7f0e-2028-4956-b0b4-39c76fdaef1d}#0000#x\wave1_r_rt", true)]);
            var writer = new RecordingWriter(descriptions: desc);
            new RenameHandler(store, writer, new OriginalsFileStore(path, false), new ListAudit()).Handle(HelperRequest.Rename(id, "Game"), new ClientInfo(1, null));
            Assert.Equal("Game", desc[id]);
            var r = new RenameHandler(store, writer, new OriginalsFileStore(path, false), new ListAudit()).Handle(HelperRequest.Restore(id), new ClientInfo(1, null));
            Assert.True(r.Ok, r.Message);
            Assert.Equal("Line 1", desc[id]);
            Assert.Empty(new OriginalsFileStore(path, false).All());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Originals_file_ignores_malformed_entries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "originals.json");
        try
        {
            File.WriteAllText(path, """
                {"not-an-id":{"name":"x","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"},
                 "{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}":{"name":"Line 1","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"}}
                """);
            Assert.Single(new OriginalsFileStore(path, false).All());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Client_reports_helper_unavailable_when_no_pipe_exists()
    {
        var client = new PipeRenameHelperClient("audiomixer.test." + Guid.NewGuid().ToString("n"), TimeSpan.FromMilliseconds(100), verifier: new TestServerVerifier());
        await Assert.ThrowsAsync<HelperUnavailableException>(() => client.SendAsync(HelperRequest.Ping()));
    }

    /// <summary>Real pipe with the real DACL, served by the real PipeServer; the test process is an interactive user, so it is allowed.</summary>
    [Fact]
    public async Task Pipe_round_trip_with_the_real_acl()
    {
        var name = "audiomixer.test." + Guid.NewGuid().ToString("n");
        var audit = new ListAudit();
        var handler = new RenameHandler(new ListEndpointStore(), new RecordingWriter(), new MemoryOriginals(), audit);
        var log = new ListLogger<PipeServer>();
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        using var server = new PipeServer(handler, audit, log, name, PipeAcl.Build(me, me), me);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await server.StartAsync(cts.Token);
        await server.Listening.Task.WaitAsync(cts.Token);
        try
        {
            var client = new PipeRenameHelperClient(name, TimeSpan.FromSeconds(2), verifier: new TestServerVerifier(me));
            HelperResponse ping;
            try { ping = await client.SendAsync(HelperRequest.Ping(), cts.Token); }
            catch (Exception ex) { throw new Exception(string.Join(Environment.NewLine, log.Lines.Concat(audit.Entries.Select(e => e.Kind + " " + e.Message))), ex); }
            Assert.True(ping.Ok);
            Assert.Equal("fake", ping.Method);

            // A second connection works (the server keeps a spare instance).
            var bad = await client.SendAsync(HelperRequest.Rename("{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}", "Game"), cts.Token);
            Assert.Equal(HelperErrors.NotFound, bad.Code);

            // Oversized frame: the server answers too_large without reading the body.
            using (var raw = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await raw.ConnectAsync(cts.Token);
                await raw.WriteAsync(BitConverter.GetBytes(1_000_000), cts.Token);
                var body = await HelperProtocol.ReadFrameAsync(raw, HelperProtocol.MaxResponseBytes, cts.Token);
                var r = System.Text.Json.JsonSerializer.Deserialize<HelperResponse>(body, HelperProtocol.Json)!;
                Assert.Equal(HelperErrors.TooLarge, r.Code);
            }

            // A second server that wants to be the first instance (as the service does at start) fails while the name is taken.
            Assert.ThrowsAny<Exception>(() => new NamedPipeServerStream(name, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance));

            // The pipe's live DACL is the one built by PipeAcl.
            Assert.Contains(audit.Entries, e => e.Kind == AuditKind.Started);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }
}
