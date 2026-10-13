using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using AudioMixer.Engine.DeviceNames;
using AudioMixer.Helper;
using AudioMixer.Helper.Protocol;

namespace AudioMixer.Tests.Helper;

/// <summary>
/// Security-review fixes: pipe concurrency and deadlines, client SID check, server identity check, audit flood control,
/// name confusables, originals validation, folder and registry trust checks. Nothing here needs elevation.
/// </summary>
public class HelperHardeningTests
{
    private const string OtherUser = "S-1-5-21-1111111111-2222222222-3333333333-1002";
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;

    private sealed class Server : IAsyncDisposable
    {
        public readonly string Name = "audiomixer.test." + Guid.NewGuid().ToString("n");
        public readonly ListAudit Audit = new();
        public readonly RecordingWriter Writer = new();
        public readonly ListLogger<PipeServer> Log = new();
        public readonly PipeServer Pipe;
        private bool _stopped;

        public Server(IPipeClientIdentity? identity = null, TimeSpan? deadline = null)
        {
            var handler = new RenameHandler(new ListEndpointStore(), Writer, new MemoryOriginals(), Audit);
            Pipe = new PipeServer(handler, Audit, Log, Name, PipeAcl.Build(Me, Me), Me, identity, deadline);
        }

        public async Task StartAsync()
        {
            await Pipe.StartAsync(CancellationToken.None);
            await Pipe.Listening.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public PipeRenameHelperClient Client(IHelperServerVerifier? verifier = null) =>
            new(Name, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), verifier ?? new TestServerVerifier(Me));

        public async Task<TimeSpan> StopAsync()
        {
            var sw = Stopwatch.StartNew();
            await Pipe.StopAsync(CancellationToken.None);
            _stopped = true;
            return sw.Elapsed;
        }

        public async ValueTask DisposeAsync()
        {
            if (!_stopped) await Pipe.StopAsync(CancellationToken.None);
            Pipe.Dispose();
        }
    }

    // ---- 1. Stalled clients, deadlines, prompt stop ----

    [Fact]
    public async Task A_stalled_client_does_not_block_another_client_and_stop_is_prompt()
    {
        // Long deadline: only concurrency (not the deadline) can let the second client through.
        await using var server = new Server(deadline: TimeSpan.FromSeconds(60));
        await server.StartAsync();

        // Client 1 connects and sends nothing.
        using var silent = new NamedPipeClientStream(".", server.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await silent.ConnectAsync(5000);
        // Client 2 sends a full request but never reads the reply and never closes.
        using var deaf = new NamedPipeClientStream(".", server.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await deaf.ConnectAsync(5000);
        await deaf.WriteAsync(HelperProtocol.Encode(HelperRequest.Ping()));
        await deaf.FlushAsync();

        // Client 3 is served at once.
        var sw = Stopwatch.StartNew();
        var ping = await server.Client().SendAsync(HelperRequest.Ping());
        Assert.True(ping.Ok);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"ping took {sw.Elapsed}");

        // Stop does not wait for the stalled clients (their deadline is a minute away).
        var stop = await server.StopAsync();
        Assert.True(stop < TimeSpan.FromSeconds(3), $"stop took {stop}");
    }

    [Fact]
    public async Task A_stalled_client_is_disconnected_at_the_deadline()
    {
        await using var server = new Server(deadline: TimeSpan.FromMilliseconds(500));
        await server.StartAsync();
        using var silent = new NamedPipeClientStream(".", server.Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await silent.ConnectAsync(5000);
        var sw = Stopwatch.StartNew();
        var buffer = new byte[16];
        int n;
        try { n = await silent.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (IOException) { n = 0; }
        Assert.Equal(0, n); // server closed its end
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"disconnect took {sw.Elapsed}");
        Assert.True((await server.Client().SendAsync(HelperRequest.Ping())).Ok); // and keeps serving
    }

    [Fact]
    public async Task Many_sequential_connections_keep_the_pipe_name()
    {
        await using var server = new Server();
        await server.StartAsync();
        var client = server.Client();
        for (var i = 0; i < 20; i++) Assert.True((await client.SendAsync(HelperRequest.Ping())).Ok);
    }

    // ---- 5. One account only ----

    [Fact]
    public async Task A_client_with_another_sid_is_refused_and_nothing_is_handled()
    {
        var identity = new FixedClientIdentity(new SecurityIdentifier(OtherUser));
        await using var server = new Server(identity);
        await server.StartAsync();
        var r = await server.Client().SendAsync(HelperRequest.Rename("{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}", "Game"));
        Assert.False(r.Ok);
        Assert.Equal(HelperErrors.Forbidden, r.Code);
        Assert.Equal(1, identity.Calls);
        Assert.Empty(server.Writer.Writes);
        Assert.Contains(server.Audit.Entries, e => e.Kind == AuditKind.Rejected && e.Message.Contains(OtherUser));
    }

    [Fact]
    public async Task A_client_whose_sid_cannot_be_read_is_refused()
    {
        await using var server = new Server(new FixedClientIdentity(null));
        await server.StartAsync();
        Assert.Equal(HelperErrors.Forbidden, (await server.Client().SendAsync(HelperRequest.Ping())).Code);
    }

    [Fact]
    public async Task The_real_identity_check_reads_this_users_sid()
    {
        await using var server = new Server(); // real ImpersonationClientIdentity, allowed = current user
        await server.StartAsync();
        var r = await server.Client().SendAsync(HelperRequest.Ping());
        Assert.True(r.Ok, r.Message);
    }

    [Fact]
    public void Client_sid_is_the_token_user_not_the_token_owner()
    {
        // For an elevated admin, TokenOwner is BUILTIN\Administrators; only TokenUser identifies the account.
        using var me = WindowsIdentity.GetCurrent();
        Assert.Equal(Me, ImpersonationClientIdentity.TokenUserSid(me.Token));
        Assert.Null(ImpersonationClientIdentity.TokenUserSid(IntPtr.Zero));
    }

    [Fact]
    public void Pipe_acl_allows_only_system_and_the_configured_sid()
    {
        var user = new SecurityIdentifier(OtherUser);
        var acl = PipeAcl.Build(user);
        var allows = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => ((SecurityIdentifier)r.IdentityReference).Value).ToList();
        Assert.Equal(new[] { "S-1-5-18", OtherUser }.OrderBy(x => x), allows.OrderBy(x => x));
        var userRule = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().Single(r => r.IdentityReference.Value == OtherUser);
        Assert.Equal(0, (int)userRule.PipeAccessRights & 0x4); // no FILE_CREATE_PIPE_INSTANCE
        Assert.Equal(0, (int)(userRule.PipeAccessRights & (PipeAccessRights.ChangePermissions | PipeAccessRights.TakeOwnership)));
    }

    [Theory]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1001", true)]
    [InlineData("S-1-12-1-1111111111-2222222222-3333333333-1444444444", true)]
    [InlineData("S-1-1-0", false)]       // Everyone
    [InlineData("S-1-5-4", false)]       // INTERACTIVE
    [InlineData("S-1-5-32-545", false)]  // Users
    [InlineData("S-1-5-18", false)]      // SYSTEM
    [InlineData("not a sid", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Allowed_user_must_be_one_user_account(string? value, bool ok)
    {
        if (ok) Assert.Equal(value, ServiceConfig.ParseAllowedUser(value).Value);
        else Assert.Throws<InvalidOperationException>(() => ServiceConfig.ParseAllowedUser(value));
    }

    [Fact]
    public void Config_key_must_be_admin_only()
    {
        var good = new RegistrySecurity();
        good.SetOwner(FolderTrust.Administrators);
        good.AddAccessRule(new RegistryAccessRule(FolderTrust.LocalSystem, RegistryRights.FullControl, AccessControlType.Allow));
        good.AddAccessRule(new RegistryAccessRule(FolderTrust.Administrators, RegistryRights.FullControl, AccessControlType.Allow));
        good.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier("S-1-5-32-545"), RegistryRights.ReadKey, AccessControlType.Allow));
        Assert.Empty(ServiceConfig.KeyProblems(good));

        var writable = new RegistrySecurity();
        writable.SetOwner(FolderTrust.Administrators);
        writable.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(OtherUser), RegistryRights.SetValue, AccessControlType.Allow));
        Assert.Single(ServiceConfig.KeyProblems(writable));

        var userOwned = new RegistrySecurity();
        userOwned.SetOwner(new SecurityIdentifier(OtherUser));
        Assert.Single(ServiceConfig.KeyProblems(userOwned));
    }

    // ---- 7. Clients check who serves the pipe ----

    private const string Exe = @"C:\Program Files\audiomixer\helper\AudioMixer.Helper.exe";
    private static readonly ServiceFacts GoodService = new(true, 4242, "LocalSystem", "\"" + Exe + "\"");
    private static readonly PipeServerFacts GoodPipe = new(4242, "S-1-5-18", null, null);

    [Fact]
    public void Server_check_accepts_the_installed_service()
    {
        Assert.Null(HelperServerCheck.Evaluate(GoodPipe, GoodService, Exe));
        Assert.Null(HelperServerCheck.Evaluate(GoodPipe with { PipeOwnerSid = "S-1-5-32-544" }, GoodService, Exe));
        Assert.Null(HelperServerCheck.Evaluate(GoodPipe with { ProcessUserSid = "S-1-5-18", ProcessImagePath = Exe }, GoodService, Exe));
    }

    [Fact]
    public void Server_check_rejects_impostors()
    {
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe, null, Exe)); // not installed
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe, GoodService with { Running = false }, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe, GoodService with { Account = @".\brad" }, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe, GoodService with { BinaryPath = @"C:\Users\brad\evil.exe" }, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe, GoodService with { BinaryPath = "\"" + Exe + "\" --evil" }, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe with { ServerProcessId = 999 }, GoodService, Exe)); // squatter process
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe with { ServerProcessId = 0 }, GoodService, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe with { PipeOwnerSid = OtherUser }, GoodService, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe with { PipeOwnerSid = null }, GoodService, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe with { ProcessUserSid = OtherUser }, GoodService, Exe));
        Assert.NotNull(HelperServerCheck.Evaluate(GoodPipe with { ProcessImagePath = @"C:\Temp\AudioMixer.Helper.exe" }, GoodService, Exe));
    }

    [Theory]
    [InlineData("\"" + Exe + "\"", true)]
    [InlineData(Exe, true)]
    [InlineData(@"\\?\" + Exe, true)]
    [InlineData(@"c:\program files\AUDIOMIXER\helper\audiomixer.helper.exe", true)]
    [InlineData("\"" + Exe + "\" -x", false)]
    [InlineData("\"" + Exe, false)]
    [InlineData(@"C:\Program Files\audiomixer\helper\..\evil\AudioMixer.Helper.exe", false)]
    [InlineData("", false)]
    public void Server_image_must_be_exactly_the_installed_exe(string path, bool same) =>
        Assert.Equal(same, HelperServerCheck.SameImage(path, Exe));

    [Fact]
    public async Task Client_sends_nothing_to_an_untrusted_server()
    {
        var identity = new FixedClientIdentity(Me);
        await using var server = new Server(identity);
        await server.StartAsync();
        var ex = await Assert.ThrowsAsync<HelperUnavailableException>(() => server.Client(new TestServerVerifier { Reject = true }).SendAsync(HelperRequest.Ping()));
        Assert.Contains("not the helper service", ex.Message);
        await Task.Delay(200);
        Assert.Equal(0, identity.Calls); // no request frame ever reached the server
    }

    [Fact]
    public async Task Client_reads_the_real_server_pid_and_pipe_owner()
    {
        await using var server = new Server();
        await server.StartAsync();
        var verifier = new TestServerVerifier(Me);
        Assert.True((await server.Client(verifier).SendAsync(HelperRequest.Ping())).Ok);
        Assert.Equal((uint)Environment.ProcessId, verifier.LastFacts!.ServerProcessId);
        Assert.Equal(Me.Value, verifier.LastFacts.PipeOwnerSid);
    }

    [Fact]
    public void Service_facts_for_a_missing_service_are_null()
    {
        Assert.Null(WindowsHelperServerVerifier.ReadService("audiomixer-test-" + Guid.NewGuid().ToString("n")));
    }

    // ---- 6. Audit flood control ----

    [Fact]
    public void Audit_rejections_are_capped_per_window_with_a_summary()
    {
        var now = new DateTime(2026, 10, 8, 12, 0, 0, DateTimeKind.Utc);
        var inner = new ListAudit();
        using var audit = new RateLimitedAudit(inner, maxPerWindow: 3, window: TimeSpan.FromMinutes(1), clock: () => now);
        for (var i = 0; i < 50; i++) audit.Write(AuditKind.Rejected, "bad " + i);
        audit.Write(AuditKind.RateLimited, "limited");
        Assert.Equal(3, inner.Entries.Count);

        // Changes are never dropped (they are bounded by the mutation limiter).
        audit.Write(AuditKind.Renamed, "renamed");
        Assert.Equal(AuditKind.Renamed, inner.Entries[^1].Kind);

        now = now.AddMinutes(1);
        audit.Tick();
        var summary = inner.Entries[^1];
        Assert.Equal(AuditKind.Suppressed, summary.Kind);
        Assert.Contains("Suppressed 48", summary.Message);
        Assert.Contains("47 Rejected", summary.Message);
        Assert.Contains("1 RateLimited", summary.Message);

        // New window: writes again.
        audit.Write(AuditKind.Rejected, "again");
        Assert.Equal("again", inner.Entries[^1].Message);
    }

    [Fact]
    public void Audit_summary_is_written_on_dispose()
    {
        var inner = new ListAudit();
        var audit = new RateLimitedAudit(inner, maxPerWindow: 1);
        audit.Write(AuditKind.Rejected, "1");
        audit.Write(AuditKind.Rejected, "2");
        audit.Dispose();
        Assert.Equal(AuditKind.Suppressed, inner.Entries[^1].Kind);
    }

    // ---- 8. Names ----

    [Theory]
    [InlineData("L\u0456ne 3")]             // Cyrillic i
    [InlineData("\u041Cic 1")]             // Cyrillic M
    [InlineData("Line \uFF13")]            // fullwidth 3
    [InlineData("\uFF2C\uFF49\uFF4E\uFF45 3")] // fullwidth Line
    [InlineData("L\u00EFne 3")]            // diaeresis
    [InlineData("Li\u0308ne 3")]           // combining diaeresis
    [InlineData("\u039Cic 2")]             // Greek Mu
    [InlineData("Line O")]                 // letter O for 0
    [InlineData("Line l")]                 // letter l for 1
    [InlineData("LINE3")]
    [InlineData("Line \u0663")]            // Arabic-Indic 3
    [InlineData("Line \u0969")]            // Devanagari 3
    [InlineData("Mic \u0661\u0662")]       // Arabic-Indic 12
    [InlineData("S/PDIF \u09E7")]          // Bengali 1
    [InlineData("Line \uFF11\uFF12")]      // fullwidth 12
    public void Driver_label_lookalikes_are_reserved(string name)
    {
        Assert.True(NameRules.IsDriverLabel(name), NameRules.Skeleton(name));
    }

    [Theory]
    [InlineData("Line In")]
    [InlineData("Game")]
    [InlineData("Linear 3")]
    [InlineData("Mic Check")]
    public void Ordinary_names_are_not_reserved(string name) => Assert.False(NameRules.IsDriverLabel(name));

    [Fact]
    public void Line_label_uses_ascii_digits_only()
    {
        Assert.True(NameRules.IsLineLabel("Line 12"));
        Assert.False(NameRules.IsLineLabel("Line \uFF11"));
        Assert.False(NameRules.IsLineLabel("Line \u0661"));
    }

    [Theory]
    [InlineData("Ga\u200Bme")]   // zero-width space
    [InlineData("Ga\u200Dme")]   // zero-width joiner
    [InlineData("Ga\u2060me")]   // word joiner
    [InlineData("Ga\uFEFFme")]   // BOM / zero-width no-break space
    [InlineData("Game\u202E")]   // RLO
    [InlineData("\u2066Game\u2069")] // LRI ... PDI
    [InlineData("Ga\u200Fme")]   // RLM
    [InlineData("Ga\u061Cme")]   // Arabic letter mark
    [InlineData("Ga\u034Fme")]   // combining grapheme joiner (a mark by category)
    [InlineData("Game\uFE0F")]   // variation selector (a mark by category)
    [InlineData("Ga\u3164me")]   // Hangul filler (a letter by category)
    [InlineData("Ga\u00ADme")]   // soft hyphen
    public void Invisible_and_bidi_characters_are_rejected(string name)
    {
        Assert.False(NameRules.TryNormalize(name, out _, out var why));
        Assert.Contains("U+", why);
    }

    [Fact]
    public void Length_is_checked_after_nfc()
    {
        // 32 base letters + 32 combining acute accents = 64 code units raw, 32 after NFC: allowed.
        var decomposed = string.Concat(Enumerable.Repeat("e\u0301", 32));
        Assert.True(NameRules.TryNormalize(decomposed, out var n, out var why), why);
        Assert.Equal(32, n.Length);
        Assert.True(n.IsNormalized(System.Text.NormalizationForm.FormC));
        // 33 after NFC: refused.
        Assert.False(NameRules.TryNormalize(string.Concat(Enumerable.Repeat("e\u0301", 33)), out _, out _));
    }

    [Fact]
    public void Fullwidth_digits_are_allowed_in_ordinary_names() =>
        Assert.True(NameRules.TryNormalize("Game \uFF12", out _, out _));

    // ---- 9. Originals validation on load ----

    [Fact]
    public void Originals_load_skips_and_reports_invalid_entries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audiomixer-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "originals.json");
        try
        {
            const string ok = "{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}";
            File.WriteAllText(path, """
                {"{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}":{"name":"Line 1","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"},
                 "{0.0.0.00000000}.{11111111-5753-410b-ae31-2814d1e0db72}":{"name":"Game","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"},
                 "{0.0.0.00000000}.{22222222-5753-410b-ae31-2814d1e0db72}":{"name":"Line\u202E 2","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"},
                 "{0.0.0.00000000}.{33333333-5753-410b-ae31-2814d1e0db72}":{"name":"Line \uFF13","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"},
                 "{0.0.0.00000000}.{44444444-5753-410b-ae31-2814d1e0db72}":{"name":"  Line 4","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"},
                 "not-an-id":{"name":"Line 5","isRender":true,"savedUtc":"2026-01-01T00:00:00Z"}}
                """);
            var reported = new List<string>();
            var all = new OriginalsFileStore(path, false, reported.Add).All();
            Assert.Equal(ok, Assert.Single(all).Key);
            Assert.Equal(5, reported.Count);
            Assert.DoesNotContain(reported, r => r.Contains("not-an-id")); // raw keys never reach the log
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---- 4. Trusted folders ----

    private static DirectoryInfo TempDir()
    {
        var d = new DirectoryInfo(Path.Combine(Path.GetTempPath(), "audiomixer-tests", Guid.NewGuid().ToString("n")));
        d.Create();
        return d;
    }

    private static void Cleanup(DirectoryInfo d)
    {
        try
        {
            // We own it, so we can always reset the DACL before deleting.
            var open = new DirectorySecurity();
            open.AddAccessRule(new FileSystemAccessRule(Me, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            d.SetAccessControl(open);
            d.Delete(true);
        }
        catch { }
    }

    private static DirectorySecurity Protected(params (SecurityIdentifier Sid, FileSystemRights Rights)[] entries)
    {
        var s = new DirectorySecurity();
        s.SetAccessRuleProtection(true, false);
        foreach (var (sid, rights) in entries)
            s.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return s;
    }

    [Fact]
    public void A_user_owned_folder_is_not_trusted_even_with_an_admin_only_dacl()
    {
        var d = TempDir();
        try
        {
            d.SetAccessControl(Protected((FolderTrust.LocalSystem, FileSystemRights.FullControl), (FolderTrust.Administrators, FileSystemRights.FullControl)));
            var problems = FolderTrust.Problems(d);
            Assert.Contains(problems, p => p.Contains("owner is " + Me.Value));
            Assert.Throws<InvalidOperationException>(() => FolderTrust.Require(d));
        }
        finally
        {
            Cleanup(d);
        }
    }

    [Fact]
    public void Dacl_check_flags_user_write_delete_and_permission_rights()
    {
        var users = new SecurityIdentifier("S-1-5-32-545");
        var d = TempDir();
        try
        {
            foreach (var bad in new[] { FileSystemRights.Modify, FileSystemRights.WriteData, FileSystemRights.AppendData, FileSystemRights.Delete,
                         FileSystemRights.DeleteSubdirectoriesAndFiles, FileSystemRights.ChangePermissions, FileSystemRights.TakeOwnership })
            {
                d.SetAccessControl(Protected((FolderTrust.LocalSystem, FileSystemRights.FullControl), (users, bad)));
                var sd = d.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
                Assert.NotEmpty(FolderTrust.DaclProblems(sd));
            }
            d.SetAccessControl(Protected((FolderTrust.LocalSystem, FileSystemRights.FullControl), (FolderTrust.Administrators, FileSystemRights.FullControl), (users, FileSystemRights.ReadAndExecute)));
            Assert.Empty(FolderTrust.DaclProblems(d.GetAccessControl(AccessControlSections.Access)));

            // %ProgramData%-style parent: Users may create, but not delete or re-permission.
            d.SetAccessControl(Protected((FolderTrust.LocalSystem, FileSystemRights.FullControl), (users, FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles)));
            Assert.NotEmpty(FolderTrust.DaclProblems(d.GetAccessControl(AccessControlSections.Access)));
            Assert.Empty(FolderTrust.DaclProblems(d.GetAccessControl(AccessControlSections.Access), allowUserCreate: true));
        }
        finally
        {
            Cleanup(d);
        }
    }

    [Fact]
    public void Owner_check_accepts_system_admins_and_trustedinstaller_only()
    {
        foreach (var ok in new[] { FolderTrust.LocalSystem, FolderTrust.Administrators, FolderTrust.TrustedInstaller })
        {
            var s = new DirectorySecurity();
            s.SetOwner(ok);
            Assert.Null(FolderTrust.OwnerProblem(s));
        }
        var user = new DirectorySecurity();
        user.SetOwner(new SecurityIdentifier(OtherUser));
        Assert.NotNull(FolderTrust.OwnerProblem(user));
    }

    [Fact]
    public void System_folders_are_trusted_and_programdata_only_for_creating()
    {
        Assert.Empty(FolderTrust.Problems(new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))));
        var programData = new DirectoryInfo(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        Assert.NotEmpty(FolderTrust.Problems(programData)); // Users may add files there
        Assert.Empty(FolderTrust.Problems(programData, allowUserCreate: true));
    }

    [Fact]
    public void A_junction_anywhere_on_the_path_is_rejected()
    {
        var d = TempDir();
        var target = d.CreateSubdirectory("target");
        target.CreateSubdirectory("inner");
        var link = Path.Combine(d.FullName, "link");
        try
        {
            var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target.FullName}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            p.WaitForExit(10000);
            Assert.True(Directory.Exists(link), "mklink /J failed");
            Assert.Equal(link, FolderTrust.ReparsePointOnPath(new DirectoryInfo(link)));
            Assert.Equal(link, FolderTrust.ReparsePointOnPath(new DirectoryInfo(Path.Combine(link, "inner"))));
            Assert.Contains(FolderTrust.Problems(new DirectoryInfo(Path.Combine(link, "inner"))), x => x.Contains("reparse point"));
            Assert.Null(FolderTrust.ReparsePointOnPath(target));
        }
        finally
        {
            try { Directory.Delete(link); } catch { }
            Cleanup(d);
        }
    }

    [Fact]
    public void Originals_store_refuses_to_write_into_an_untrusted_folder()
    {
        var d = TempDir();
        try
        {
            var store = new OriginalsFileStore(Path.Combine(d.FullName, "helper", "originals.json"), applyAcl: true);
            Assert.Throws<InvalidOperationException>(() =>
                store.Set("{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}", new OriginalName("Line 1", true, DateTime.UtcNow)));
            Assert.False(Directory.Exists(Path.Combine(d.FullName, "helper"))); // nothing created under a user-owned parent
        }
        finally
        {
            Cleanup(d);
        }
    }
}

