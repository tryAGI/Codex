namespace tryAGI.Codex.Tests;

public sealed class RealtimePlaybackTests
{
    [Fact]
    public void LocalSpeechFlushesOnceAndFencesDelayedAudioAcrossResponseBoundaries()
    {
        var stops = 0;
        var playback = new CodexRealtimePlayback(() => stops++);
        var prior = Assert.IsType<CodexRealtimePlayback.Response>(playback.Current);
        var frame = new CodexRealtimeAudio(new byte[] { 1, 2, 3, 4 });
        Assert.True(prior.Write(frame));
        var data = new byte[2];
        Assert.Equal(2, playback.Read(data));
        Assert.Equal(new byte[] { 1, 2 }, data);
        playback.SpeechStarted();
        playback.SpeechStarted();
        Assert.Equal(1, stops);
        Assert.Null(playback.Current);
        Assert.False(prior.Write(frame));
        Assert.Equal(0, playback.Read(data));
        Assert.Equal(new byte[2], data);
        var next = playback.BeginResponse();
        Assert.False(prior.Write(frame));
        Assert.True(next.Write(new(new byte[] { 5, 6 })));
        var output = new byte[4];
        Assert.Equal(2, playback.Read(output));
        Assert.Equal(new byte[] { 5, 6, 0, 0 }, output);
    }

    [Fact]
    public void FlushFailureLeavesThePlaybackSilent()
    {
        var playback = new CodexRealtimePlayback(() => throw new IOException());
        var writer = playback.BeginResponse();
        Assert.True(writer.Write(new(new byte[64])));
        Assert.Throws<IOException>(playback.SpeechStarted);
        Assert.Null(playback.Current);
        Assert.Equal(0, playback.Read(new byte[16]));
    }

    [Fact]
    public void RingPreservesFramesAndRejectsOverflowAndFormatChanges()
    {
        var playback = new CodexRealtimePlayback(() => { }, 48000);
        var writer = playback.BeginResponse();
        Assert.Throws<ArgumentException>(() => writer.Write(new(new byte[2])));
        Assert.Throws<ArgumentException>(() => writer.Write(new(new byte[1], 48000)));
        Assert.True(writer.Write(new(new byte[95998], 48000)));
        var next = new CodexRealtimeAudio(new byte[] { 1, 2, 3, 4 }, 48000);
        Assert.Throws<InvalidOperationException>(() => writer.Write(next));
        Assert.Equal(95998, playback.Read(new byte[95998]));
        Assert.True(writer.Write(next));
        var output = new byte[4];
        Assert.Equal(4, playback.Read(output));
        Assert.Equal(next.Pcm16.ToArray(), output);
    }

    [Theory]
    [InlineData("cove")]
    [InlineData("marin")]
    [InlineData("juniper")]
    public void LiveDefaultPreservesVoiceOverrides(string voice)
    {
        var session = new CodexRealtimeSessionOptions("test") { Protocol = "v3", ConfiguredVoice = voice };
        var wire = CodexRealtimeProtocol.Session(session, true);
        Assert.Equal("gpt-live-1.2", wire["model"]?.GetValue<string>());
        Assert.Equal(voice, wire["audio"]?["output"]?["voice"]?.GetValue<string>());
    }
}
