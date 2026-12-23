using System.Text.Json;

namespace tryAGI.Codex.Tests;

public sealed class RealtimeVideoTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1000;
    }

    private static CodexRealtimeEvent Question()
    {
        using var doc = JsonDocument.Parse("""
            {"type":"delegation.created","item":{"type":"delegation","target":"client","id":"d1",
             "content":[{"type":"input_text","text":"Which way?"}]}}
            """);
        return new("delegation.created", doc.RootElement.Clone(), 0) { Protocol = "v3" };
    }

    [Fact]
    public void VoiceHandoffUsesThreeNewestFramesOnceInCaptureOrder()
    {
        using var video = new CodexRealtimeVideoHandoff("one");
        var data = new byte[1];
        for (byte i = 1; i <= 4; i++)
        {
            data[0] = i;
            video.Capture("one", data, "image/png");
        }
        var question = Question();
        Assert.Throws<InvalidOperationException>(() => video.Prepare("two", question, "thread"));
        Assert.Throws<ArgumentException>(() => video.Prepare("one", question with { StaleForFeedback = true }, "thread"));
        var turn = video.Prepare("one", question, "thread");
        Assert.Equal("gpt-6.3-astra", turn.Model);
        Assert.Equal("d1", turn.ClientUserMessageId);
        Assert.Equal(4, turn.Input.Count);
        Assert.Equal("Which way?", turn.Input[0]?["text"]?.GetValue<string>());
        Assert.Equal("data:image/png;base64,Ag==", turn.Input[1]?["url"]?.GetValue<string>());
        Assert.Equal("data:image/png;base64,Aw==", turn.Input[2]?["url"]?.GetValue<string>());
        Assert.Equal("data:image/png;base64,BA==", turn.Input[3]?["url"]?.GetValue<string>());
        video.Capture("one", data, "image/jpeg");
        Assert.Throws<InvalidOperationException>(() => video.Prepare("one", question, "thread"));
    }

    [Fact]
    public void StaleOrRevokedFramesCannotBeSent()
    {
        var clock = new Clock();
        using var video = new CodexRealtimeVideoHandoff("one", clock);
        video.Capture("one", new byte[1], "image/jpeg");
        clock.Now = 10000;
        Assert.Throws<InvalidOperationException>(() => video.Prepare("one", Question(), "thread"));
        Assert.Throws<ArgumentException>(() => video.Capture("one", new byte[196609], "image/png"));
        video.Dispose();
        Assert.Throws<ObjectDisposedException>(() => video.Capture("one", new byte[1], "image/png"));
    }

    [Fact]
    public void RemoteReportsDistinguishSequenceProgressFromDecoding()
    {
        var rx = new CodexRealtimeVideoReception(12);
        rx.ObserveReport(11, 10, 1, 10);
        Assert.Null(rx.Read().CumulativePacketsLost);
        rx.ObserveReport(12, 0, 0, 5);
        rx.ObserveReport(12, 22223, 0, 40);
        rx.ObserveReport(12, 22255, 0, 69);
        rx.ObserveReport(12, 22255, 0, 69);
        Assert.Equal(new CodexRealtimeVideoReception.Snapshot(4, 32, 1, 0, null), rx.Read());
        rx.ObserveRemoteDecodedFrames(13, 14);
        Assert.Null(rx.Read().RemoteFramesDecoded);
        rx.ObserveRemoteDecodedFrames(12, 0);
        Assert.Equal(0L, rx.Read().RemoteFramesDecoded);
        rx.ObserveRemoteDecodedFrames(12, 10);
        Assert.Equal(10L, rx.Read().RemoteFramesDecoded);
    }
}
