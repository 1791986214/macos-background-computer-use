using System.Text;
using System.Text.Json;
using Wbcu.Contract;
using Xunit;

namespace Wbcu.Tests;

public sealed class WorkflowTests
{
    private const string Bindings = """
        {"button":"PRIVATE-AUTOMATION-ID","display":"PRIVATE-STATUS","zero":"private 0","one":"private 1","two":"private 2"}
        """;
    private const string Steps = "button,display,zero,one;button,display,one,two";

    private static WorkflowTemplate Define(string steps = Steps) =>
        WorkflowTemplate.Define(AppExperience.HashKey("app"), AppExperience.HashKey("app build"), "1.0.0.0", steps);

    [Fact]
    public void Completion_persists_template_and_timing_only()
    {
        var template = Define();
        var values = template.Resolve(Bindings);
        Assert.Equal("PRIVATE-AUTOMATION-ID", values[0].Target);
        Assert.Equal("private 0", values[0].Before);
        Assert.Equal("private 2", values[1].After);

        var states = new List<string>();
        var progress = new WorkflowProgress();
        progress.Run(template, values, step => { states.Add(step.After); return states.Count / 2.0; }, () => { });
        Assert.Equal(new[] { "private 1", "private 2" }, states);

        var encoded = Json.Serialize(template);
        Assert.DoesNotContain("private", encoded, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hwnd", encoded, StringComparison.OrdinalIgnoreCase);
        var loaded = WorkflowTemplate.LoadVerified(encoded);
        Assert.Equal(1, loaded.VerifiedRuns);
        Assert.Equal(new[] { 0.5, 1.0 }, loaded.StepMs);
        Assert.Equal(2, progress.VerifiedSteps);
        Assert.Equal(2, progress.AttemptedStep);
    }

    [Fact]
    public void Partial_replay_keeps_previous_record_and_stops_before_later_steps()
    {
        var template = Define(Steps + ";button,display,two,zero");
        template.Complete(new[] { 1.0, 2.0, 3.0 });
        var original = Json.Serialize(template);
        var progress = new WorkflowProgress();
        var observed = new List<string>();

        Assert.Throws<InvalidOperationException>(() => progress.Run(template, template.Resolve(Bindings), step =>
        {
            observed.Add(step.After);
            if (observed.Count == 2) throw new InvalidOperationException();
            return 5;
        }, () => { }));

        Assert.Equal(2, progress.AttemptedStep);
        Assert.Equal(1, progress.VerifiedSteps);
        Assert.Equal(new[] { "private 1", "private 2" }, observed);
        Assert.Equal(original, Json.Serialize(template));
    }

    [Fact]
    public void Final_binding_change_prevents_publication_after_verified_steps()
    {
        var template = Define();
        var progress = new WorkflowProgress();
        var checks = 0;

        Assert.Throws<InvalidOperationException>(() => progress.Run(template, template.Resolve(Bindings), _ => 4, () =>
        {
            if (++checks == 3) throw new InvalidOperationException();
        }));

        Assert.Equal(2, progress.VerifiedSteps);
        Assert.False(template.IsVerified());
    }

    [Theory]
    [InlineData("../outside,display,zero,one")]
    [InlineData("button,display,one,one")]
    [InlineData("button,display,zero,one;")]
    [InlineData("powershell,button,display,zero,one")]
    public void Invalid_slot_templates_are_rejected(string spec) =>
        Assert.Throws<InvalidDataException>(() => Define(spec));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"button":"id","display":"output","zero":"0","one":"1","two":"2","command":"cmd.exe"}""")]
    [InlineData("""{"button":"id","display":"output","zero":"0","one":"1","one":"1","two":"2"}""")]
    [InlineData("""{"button":"id","display":"output","zero":"1","one":"1","two":"2"}""")]
    [InlineData("""{"button":false,"display":"output","zero":"0","one":"1","two":"2"}""")]
    [InlineData("""{"button":"id","display":"out","zero":"0","one":"\u0000","two":"2"}""")]
    public void Slot_payload_requires_exact_typed_fields(string payload) =>
        Assert.Throws<InvalidDataException>(() => Define().Resolve(payload));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reads_utf8_piped_json_with_optional_bom_and_windows_newline(bool bom)
    {
        var utf8 = new UTF8Encoding(bom, true);
        var text = Bindings.Replace("private 0", "结果: 按钮=0") + "\r\n";
        using var stream = new MemoryStream(utf8.GetPreamble().Concat(utf8.GetBytes(text)).ToArray());
        var steps = Define().Resolve(WorkflowTemplate.ReadUtf8Bindings(stream));
        Assert.Equal("结果: 按钮=0", steps[0].Before);
        Assert.Equal("private 1", steps[1].Before);
    }

    [Fact]
    public void Rejects_malformed_utf8_without_substituting_characters()
    {
        using var stream = new MemoryStream(new byte[] { 0xf0, 0x28, 0x8c, 0x28 });
        Assert.Throws<DecoderFallbackException>(() => WorkflowTemplate.ReadUtf8Bindings(stream));
    }

    [Fact]
    public void Transition_uses_unmodified_readouts_and_same_element()
    {
        var step = new ResolvedWorkflowStep("button", "status", " ready", "ready");
        var before = new ElementReadout { Found = true, Role = "Text", Path = [0, 3], Identifier = "status", Title = " ready" };
        var after = new ElementReadout { Found = true, Role = "Text", Path = [0, 3], Identifier = "status", Title = "ready" };
        Assert.True(WorkflowTemplate.IsExactTransition(before, after, step));
        after.Value = "ready ";
        Assert.False(WorkflowTemplate.IsExactTransition(before, after, step));
        after.Value = "ready";
        after.Path = [1, 3];
        Assert.False(WorkflowTemplate.IsExactTransition(before, after, step));
        after.Path = [0, 3];
        after.Identifier = "another";
        Assert.False(WorkflowTemplate.IsExactTransition(before, after, step));
    }

    [Fact]
    public void Unknown_or_duplicate_properties_are_rejected_as_stored_templates()
    {
        var template = Define();
        var unverified = Json.Serialize(template);
        Assert.Throws<InvalidDataException>(() => WorkflowTemplate.LoadVerified(unverified));
        template.Complete(new[] { 1.0, 2.0 });
        var stored = Json.Serialize(template);
        Assert.Throws<JsonException>(() => WorkflowTemplate.LoadVerified(stored.Insert(1, "\"userData\":\"secret\",")));
        Assert.Throws<JsonException>(() => WorkflowTemplate.LoadVerified(stored.Replace("\"operation\":", "\"command\":\"cmd.exe\",\"operation\":")));
        Assert.Throws<InvalidDataException>(() => WorkflowTemplate.LoadVerified(stored.Insert(1, "\"schema\":1,")));
        Assert.Throws<InvalidDataException>(() => WorkflowTemplate.LoadVerified(stored.Replace("\"operation\":\"UIA\"", "\"operation\":\"shell\"")));
    }
}
