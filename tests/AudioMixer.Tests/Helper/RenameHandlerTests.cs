using System.Text;
using AudioMixer.Helper;
using AudioMixer.Helper.Protocol;

namespace AudioMixer.Tests.Helper;

/// <summary>The helper's request handling against fake endpoints: VAC-only targets, names, originals, restore, rate limits, audit.</summary>
public class RenameHandlerTests
{
    private const string VacPath = @"{2}.\\?\root#{83ed7f0e-2028-4956-b0b4-39c76fdaef1d}#0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave";
    private const string Line1Render = "{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}";
    private const string Line1Capture = "{0.0.1.00000000}.{a06c3ef7-4ae5-43b0-8c98-ba45773aa9ef}";
    private const string Mic1 = "{0.0.1.00000000}.{7053952b-abc8-4ed6-8a9e-7abbd1b24ff5}";
    private const string Headphones = "{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}";
    private const string FakeVacByName = "{0.0.0.00000000}.{22222222-2222-3333-4444-555555555555}";

    private sealed class Rig
    {
        public readonly Dictionary<string, string> Desc = new()
        {
            [Line1Render] = "Line 1", [Line1Capture] = "Line 1", [Mic1] = "Mic 1", [Headphones] = "Headphones", [FakeVacByName] = "Line 9",
        };
        public readonly RecordingWriter Writer;
        public readonly MemoryOriginals Originals = new();
        public readonly ListAudit Audit = new();
        public readonly RenameHandler Handler;

        public Rig(Func<SlidingWindowLimiter>? mutations = null)
        {
            Writer = new RecordingWriter(descriptions: Desc);
            var store = new ListEndpointStore(() => new[]
            {
                new HelperEndpoint(Line1Render, Desc[Line1Render], VacPath + "1_r_rt", true),
                new HelperEndpoint(Line1Capture, Desc[Line1Capture], VacPath + "1_c_rt", false),
                new HelperEndpoint(Mic1, Desc[Mic1], VacPath + "1_c_rt", false),
                new HelperEndpoint(Headphones, Desc[Headphones], @"{2}.\\?\usb#vid_1038&pid_2202#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave", true),
                // Claims to be VAC by name only: the helper trusts the device path, not names.
                new HelperEndpoint(FakeVacByName, Desc[FakeVacByName], @"{2}.\\?\root#media#0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave1_r_rt", true),
            });
            Handler = new RenameHandler(store, Writer, Originals, Audit, mutations);
        }

        public HelperResponse Send(HelperRequest r, string sid = "S-1-5-21-1-2-3-1001") =>
            Handler.Handle(HelperProtocol.Encode(r).AsSpan(4), new ClientInfo(42, "PC\\brad", sid));
        public HelperResponse SendRaw(string json) => Handler.Handle(Encoding.UTF8.GetBytes(json), new ClientInfo(42, null));
    }

    [Fact]
    public void Ping_reports_version_and_method()
    {
        var r = new Rig().Send(HelperRequest.Ping());
        Assert.True(r.Ok);
        Assert.Equal("fake", r.Method);
        Assert.False(string.IsNullOrEmpty(r.HelperVersion));
    }

    [Fact]
    public void Renames_a_vac_line_endpoint_and_stores_the_original_first()
    {
        var rig = new Rig();
        var r = rig.Send(HelperRequest.Rename(Line1Render, "  Game  "));
        Assert.True(r.Ok, r.Message);
        Assert.Equal((Line1Render, "Game"), Assert.Single(rig.Writer.Writes));
        var c = Assert.Single(r.Changes);
        Assert.Equal(("Line 1", "Game", "Line 1"), (c.PreviousName, c.Name, c.OriginalName));
        Assert.Equal("Line 1", rig.Originals.Get(Line1Render)!.Name);
        Assert.Contains(rig.Audit.Entries, e => e.Kind == AuditKind.Renamed && e.Message.Contains(Line1Render) && e.Message.Contains("pid 42"));

        // A second rename keeps the first original.
        Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "Games")).Ok);
        Assert.Equal("Line 1", rig.Originals.Get(Line1Render)!.Name);
        Assert.Equal("Games", rig.Desc[Line1Render]);
    }

    [Theory]
    [InlineData(Headphones, HelperErrors.NotVac)]       // real device
    [InlineData(FakeVacByName, HelperErrors.NotVac)]    // "Line 9" description but not the VAC driver path
    [InlineData(Mic1, HelperErrors.NotVac)]             // VAC, but not a line endpoint
    [InlineData("{0.0.0.00000000}.{99999999-2222-3333-4444-555555555555}", HelperErrors.NotFound)]
    public void Non_vac_or_unknown_targets_are_rejected_without_writing(string id, string code)
    {
        var rig = new Rig();
        var r = rig.Send(HelperRequest.Rename(id, "Game"));
        Assert.False(r.Ok);
        Assert.Equal(code, r.Code);
        Assert.Empty(rig.Writer.Writes);
        Assert.Empty(rig.Originals.All());
        Assert.Contains(rig.Audit.Entries, e => e.Kind == AuditKind.Rejected && e.Message.Contains(code));
    }

    [Theory]
    [InlineData("""{"v":1,"op":"rename","endpointId":"HKLM\\SOFTWARE\\x","name":"Game"}""", HelperErrors.InvalidEndpoint)]
    [InlineData("""{"v":1,"op":"rename","endpointId":"{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}\\..","name":"Game"}""", HelperErrors.InvalidEndpoint)]
    [InlineData("""{"v":1,"op":"rename","endpointId":"{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}","name":"a\nb"}""", HelperErrors.InvalidName)]
    [InlineData("""{"v":1,"op":"rename","endpointId":"{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}"}""", HelperErrors.InvalidName)]
    [InlineData("""{"v":1,"op":"exec","endpointId":null,"name":"calc.exe"}""", HelperErrors.BadRequest)]
    [InlineData("""{"v":1,"op":"ping","path":"C:\\x"}""", HelperErrors.BadRequest)]   // unknown property
    [InlineData("""{"v":1,"op":"ping","name":"x"}""", HelperErrors.BadRequest)]
    [InlineData("""{"v":2,"op":"ping"}""", HelperErrors.BadVersion)]
    [InlineData("""not json""", HelperErrors.BadRequest)]
    [InlineData("""[1,2,3]""", HelperErrors.BadRequest)]
    public void Malformed_requests_are_rejected(string json, string code)
    {
        var rig = new Rig();
        var r = rig.SendRaw(json);
        Assert.False(r.Ok);
        Assert.Equal(code, r.Code);
        Assert.Empty(rig.Writer.Writes);
    }

    [Fact]
    public void Driver_labels_are_reserved_except_the_original()
    {
        var rig = new Rig();
        Assert.Equal(HelperErrors.InvalidName, rig.Send(HelperRequest.Rename(Line1Render, "Line 3")).Code);
        Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "Game")).Ok);
        Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "Line 1")).Ok); // back to its own original is fine
    }

    [Fact]
    public void Restore_writes_the_original_back_and_forgets_it()
    {
        var rig = new Rig();
        Assert.Equal(HelperErrors.NotRenamed, rig.Send(HelperRequest.Restore(Line1Render)).Code);
        rig.Send(HelperRequest.Rename(Line1Render, "Game"));
        var r = rig.Send(HelperRequest.Restore(Line1Render));
        Assert.True(r.Ok, r.Message);
        Assert.Equal(("Game", "Line 1"), (r.Changes[0].PreviousName, r.Changes[0].Name));
        Assert.Equal("Line 1", rig.Desc[Line1Render]);
        Assert.Null(rig.Originals.Get(Line1Render));
        Assert.Contains(rig.Audit.Entries, e => e.Kind == AuditKind.Restored);
    }

    [Fact]
    public void Renamed_endpoint_can_be_renamed_again_although_its_description_is_no_longer_line_n()
    {
        var rig = new Rig();
        rig.Send(HelperRequest.Rename(Line1Capture, "Game"));
        Assert.True(rig.Send(HelperRequest.Rename(Line1Capture, "Party")).Ok);
    }

    [Fact]
    public void Restore_all_restores_every_stored_endpoint()
    {
        var rig = new Rig();
        rig.Send(HelperRequest.Rename(Line1Render, "Game"));
        rig.Send(HelperRequest.Rename(Line1Capture, "Game"));
        rig.Originals.Set("{0.0.0.00000000}.{99999999-2222-3333-4444-555555555555}", new OriginalName("Line 4", true, DateTime.UtcNow)); // endpoint gone
        var r = rig.Send(HelperRequest.RestoreAll());
        Assert.True(r.Ok, r.Message);
        Assert.Equal(2, r.Changes.Count);
        Assert.Equal("Line 1", rig.Desc[Line1Render]);
        Assert.Equal("Line 1", rig.Desc[Line1Capture]);
        Assert.Empty(rig.Originals.All());
    }

    [Fact]
    public void Windows_failure_is_reported_and_audited()
    {
        var rig = new Rig();
        rig.Writer.Fail = true;
        var r = rig.Send(HelperRequest.Rename(Line1Render, "Game"));
        Assert.Equal(HelperErrors.Failed, r.Code);
        Assert.Contains(rig.Audit.Entries, e => e.Kind == AuditKind.Failed);
        Assert.Equal("Line 1", rig.Originals.Get(Line1Render)!.Name); // stored before the write, so a later restore still works
    }

    [Fact]
    public void Mutations_are_rate_limited_but_pings_are_not()
    {
        var now = new DateTime(2026, 10, 8, 12, 0, 0, DateTimeKind.Utc);
        var rig = new Rig(() => new SlidingWindowLimiter(3, TimeSpan.FromMinutes(1), () => now));
        for (var i = 0; i < 3; i++) Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "Game " + i)).Ok);
        var limited = rig.Send(HelperRequest.Rename(Line1Render, "Game 4"));
        Assert.Equal(HelperErrors.RateLimited, limited.Code);
        Assert.Contains(rig.Audit.Entries, e => e.Kind == AuditKind.RateLimited);
        Assert.True(rig.Send(HelperRequest.Ping()).Ok);
        now = now.AddMinutes(1);
        Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "Game 5")).Ok);
    }

    [Fact]
    public void Rate_limits_are_per_client()
    {
        var now = new DateTime(2026, 10, 8, 12, 0, 0, DateTimeKind.Utc);
        var rig = new Rig(() => new SlidingWindowLimiter(2, TimeSpan.FromMinutes(1), () => now));
        Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "A"), sid: "S-1-5-21-1-2-3-1001").Ok);
        Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "B"), sid: "S-1-5-21-1-2-3-1001").Ok);
        Assert.Equal(HelperErrors.RateLimited, rig.Send(HelperRequest.Rename(Line1Render, "C"), sid: "S-1-5-21-1-2-3-1001").Code);
        // Another client still has its own budget.
        Assert.True(rig.Send(HelperRequest.Rename(Line1Render, "D"), sid: "S-1-5-21-1-2-3-1002").Ok);
    }

    [Fact]
    public async Task Request_frames_over_the_cap_are_refused_before_reading_the_body()
    {
        var frame = new byte[4 + 10];
        BitConverter.GetBytes(HelperProtocol.MaxRequestBytes + 1).CopyTo(frame, 0);
        var ex = await Assert.ThrowsAsync<ProtocolException>(() => HelperProtocol.ReadFrameAsync(new MemoryStream(frame), HelperProtocol.MaxRequestBytes, default));
        Assert.Equal(HelperErrors.TooLarge, ex.Code);

        BitConverter.GetBytes(0).CopyTo(frame, 0);
        Assert.Equal(HelperErrors.BadRequest, (await Assert.ThrowsAsync<ProtocolException>(() =>
            HelperProtocol.ReadFrameAsync(new MemoryStream(frame), HelperProtocol.MaxRequestBytes, default))).Code);

        // Exactly at the cap is read.
        var ok = new byte[4 + HelperProtocol.MaxRequestBytes];
        BitConverter.GetBytes(HelperProtocol.MaxRequestBytes).CopyTo(ok, 0);
        Assert.Equal(HelperProtocol.MaxRequestBytes, (await HelperProtocol.ReadFrameAsync(new MemoryStream(ok), HelperProtocol.MaxRequestBytes, default)).Length);
    }

    [Theory]
    [InlineData("{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}", true)]
    [InlineData("{0.0.1.00000000}.{A06C3EF7-4AE5-43B0-8C98-BA45773AA9EF}", true)]
    [InlineData("{0.0.2.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}", false)]
    [InlineData("{0.0.0.00000000}.{f815fb5d5753410bae312814d1e0db72}", false)]
    [InlineData("{0.0.0.00000000}.{f815fb5d-5753-410b-ae31-2814d1e0db72}x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Endpoint_id_shape(string? id, bool ok) => Assert.Equal(ok, EndpointIdRules.IsWellFormed(id));
}
