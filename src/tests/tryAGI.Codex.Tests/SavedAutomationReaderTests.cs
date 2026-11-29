using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class SavedAutomationReaderTests
{
    [Fact]
    public void ReturnsPortableFieldsOnly()
    {
        var result = CodexSavedAutomationReader.Read("""
            version = 1
            id = "monitor"
            kind = "heartbeat"
            name = "Monitor"
            status = "PAUSED"
            rrule = "FREQ=HOURLY"
            prompt = "Read \"quoted\" evidence.\nKeep quiet."
            target_thread_id = "private-local-binding"
            [target]
            id = "not-the-automation-id"
            """);
        Assert.Equal("monitor", result.Id);
        Assert.Equal("heartbeat", result.Kind);
        Assert.Equal("PAUSED", result.Status);
        Assert.Equal("Read \"quoted\" evidence.\nKeep quiet.", result.Prompt);
        Assert.DoesNotContain("private-local-binding", JsonSerializer.Serialize(result));
        Assert.Null(result.Model);
    }

    [Fact]
    public void RejectsMalformedOrWronglyTypedDefinitions()
    {
        Assert.Throws<FormatException>(() => CodexSavedAutomationReader.Read("id = ["));
        Assert.Throws<InvalidDataException>(() => CodexSavedAutomationReader.Read("id = 7"));
        Assert.Throws<InvalidDataException>(() => CodexSavedAutomationReader.Read(new string('x', 1_048_577)));
    }
}
