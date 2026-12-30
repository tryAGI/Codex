using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace tryAGI.Codex.Tests;

public sealed class AppServerRealtimeContractTests
{
    [Fact]
    public void RealtimeBindingsCoverThePinnedRequestAndNotificationUnions()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
            "specs", CodexAppServerProtocol.Version, "codex_app_server_protocol.schemas.json")));
        var definitions = document.RootElement.GetProperty("definitions");
        var requests = new Dictionary<string, JsonTypeInfo>();
        var notifications = new Dictionary<string, JsonTypeInfo>();
        Bind(CodexAppServerMethods.ThreadRealtimeStart);
        Bind(CodexAppServerMethods.ThreadRealtimeAppendAudio);
        Bind(CodexAppServerMethods.ThreadRealtimeAppendText);
        Bind(CodexAppServerMethods.ThreadRealtimeAppendSpeech);
        Bind(CodexAppServerMethods.ThreadRealtimeStop);
        Bind(CodexAppServerMethods.ThreadRealtimeList);
        Bind(CodexAppServerMethods.ThreadRealtimeListVoices);
        Notify(CodexAppServerNotifications.ThreadRealtimeStarted);
        Notify(CodexAppServerNotifications.ThreadRealtimeItemAdded);
        Notify(CodexAppServerNotifications.ThreadRealtimeItemStarted);
        Notify(CodexAppServerNotifications.ThreadRealtimeItemTranscriptDelta);
        Notify(CodexAppServerNotifications.ThreadRealtimeItemCompleted);
        Notify(CodexAppServerNotifications.ThreadRealtimeTranscriptDelta);
        Notify(CodexAppServerNotifications.ThreadRealtimeTranscriptDone);
        Notify(CodexAppServerNotifications.ThreadRealtimeOutputAudioDelta);
        Notify(CodexAppServerNotifications.ThreadRealtimeSdp);
        Notify(CodexAppServerNotifications.ThreadRealtimeError);
        Notify(CodexAppServerNotifications.ThreadRealtimeClosed);

        CheckUnion("ClientRequest", requests);
        CheckUnion("ServerNotification", notifications);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeAudioChunk);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeInitialItem);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeStartTransport);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeEntry);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeItem);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeFrameChannels);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeVoiceTranscript);
        CheckFields(CodexAppServerJson.Default.CodexAppServerThreadRealtimeBemItemPresentation);
        CheckFields(CodexAppServerJson.Default.CodexAppServerRealtimeVoicesList);

        void Bind<T, TResult>(CodexAppServerMethod<T, TResult> method)
        {
            requests.Add(method.Name, method.ParamsType);
            Assert.Equal(typeof(T).Name[..^"Params".Length] + "Response", typeof(TResult).Name);
            CheckFields(method.ResultType);
        }

        void Notify<T>(CodexAppServerNotificationType<T> notification) =>
            notifications.Add(notification.Method, notification.PayloadType);

        void CheckUnion(string schema, Dictionary<string, JsonTypeInfo> bindings)
        {
            foreach (var row in definitions.GetProperty(schema).GetProperty("oneOf").EnumerateArray())
            {
                var properties = row.GetProperty("properties");
                var name = properties.GetProperty("method").GetProperty("enum")[0].GetString();
                if (name is null || !name.StartsWith("thread/realtime/", StringComparison.Ordinal)) continue;
                Assert.True(bindings.Remove(name, out var type), name);
                Assert.NotNull(type);
                var path = properties.GetProperty("params").GetProperty("$ref").GetString();
                Assert.Equal("#/definitions/v2/" + type.Type.Name["CodexAppServer".Length..], path);
                CheckFields(type);
            }
            Assert.Empty(bindings);
        }

        void CheckFields(JsonTypeInfo info)
        {
            var schema = definitions.GetProperty("v2").GetProperty(info.Type.Name["CodexAppServer".Length..]);
            var names = new HashSet<string>();
            if (schema.TryGetProperty("properties", out var fields))
                foreach (var field in fields.EnumerateObject()) names.Add(field.Name);
            if (schema.TryGetProperty("oneOf", out var variants))
                foreach (var variant in variants.EnumerateArray())
                    foreach (var field in variant.GetProperty("properties").EnumerateObject()) names.Add(field.Name);
            Assert.Single(info.Properties, p => p.IsExtensionData);
            Assert.Equal(names.Order(), info.Properties.Where(p => !p.IsExtensionData).Select(p => p.Name).Order());
            if (schema.TryGetProperty("required", out var required))
                foreach (var name in required.EnumerateArray())
                    Assert.Contains(info.Properties, p => p.Name == name.GetString() && p.IsRequired);
        }
    }

    [Theory]
    [InlineData("""{"type":"websocket"}""")]
    [InlineData("""{"type":"webrtc","sdp":"v=0"}""")]
    [InlineData("""{"type":"existingCall","callId":"rtc_fixture"}""")]
    public void StartRoundTripsTransportAndHostOptions(string transport)
    {
        var type = CodexAppServerMethods.ThreadRealtimeStart.ParamsType;
        using var source = JsonDocument.Parse($$"""
            {"threadId":"t","outputModality":"audio","version":"v3","transport":{{transport}},
             "clientManagedHandoffs":false,"includeStartupContext":false,"model":"fixture",
             "codexResponseHandoffChannelPrefixes":{"final":["[FINAL]"]},
             "initialItems":[{"role":"developer","text":"private-text"}],"future":true}
            """);
        var start = source.RootElement.Deserialize(type);
        Assert.NotNull(start);
        Assert.False(start.ClientManagedHandoffs);
        Assert.DoesNotContain("private-text", start.ToString());
        Assert.True(JsonElement.DeepEquals(source.RootElement, JsonSerializer.SerializeToElement(start, type)));
    }

    [Theory]
    [InlineData("""{"type":"webrtc"}""")]
    [InlineData("""{"type":"existingCall","sdp":"v=0"}""")]
    [InlineData("""{"type":"websocket","callId":"rtc_fixture"}""")]
    public void MixedOrMissingTransportFieldsFailClosed(string json)
    {
        var type = CodexAppServerJson.Default.CodexAppServerThreadRealtimeStartTransport;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, type));
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(new CodexAppServerThreadRealtimeStartTransport("webrtc"), type));
    }

    [Fact]
    public void AppServerAudioAndVoiceCatalogRetainMetadata()
    {
        var method = CodexAppServerMethods.ThreadRealtimeAppendAudio;
        var audio = new CodexAppServerThreadRealtimeAudioChunk("AQI=", 1, 24000, "id", 1);
        var request = new CodexAppServerThreadRealtimeAppendAudioParams(audio, "t");
        var wire = JsonSerializer.SerializeToElement(request, method.ParamsType);
        var delta = CodexAppServerNotifications.ThreadRealtimeOutputAudioDelta;
        Assert.True(delta.TryRead(new(delta.Method, wire), out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(audio, parsed.Audio);
        Assert.Equal("t", parsed.ThreadId);
        Assert.False(delta.TryRead(new("thread/realtime/error", wire), out _));
        var voices = CodexAppServerMethods.ThreadRealtimeListVoices.ResultType;
        var catalog = JsonSerializer.Deserialize("""
            {"voices":{"defaultV1":"cove","defaultV2":"marin","v1":["cove"],"v2":["marin"],"v3":["newVoice"]}}
            """, voices);
        Assert.NotNull(catalog);
        Assert.Equal("newVoice", Assert.Single(catalog.Voices.V3 ?? []));
    }

    [Theory]
    [InlineData("""{"type":"realtimeSessionStarted"}""")]
    [InlineData("""{"type":"frame","channels":{"voice_transcript":{"role":"user","text":"hello"}}}""")]
    [InlineData("""{"type":"transcriptSegment","role":"user","text":"hello"}""")]
    [InlineData("""{"type":"bemItemPromoted","turn_id":"t","item_id":"i","presentation":{"type":"inlineVisualization","index":0}}""")]
    [InlineData("""{"type":"realtimeSessionClosed","outcome":"failed"}""")]
    [InlineData("""{"type":"turnInputAccepted","handoff_id":"h","input":"x","input_item_id":"i","mode":"steer","turn_id":"t","source_event_ids":[]}""")]
    [InlineData("""{"type":"sessionInputSaved","input":"x","input_item_id":"i","reason":"sessionEnd","source_event_ids":["e"]}""")]
    [InlineData("""{"type":"future","unrecognized":true}""")]
    public void CompletedItemsKeepVariantPayloads(string fields)
    {
        var json = """{"threadId":"t","item":{"id":"i","realtimeSessionId":"s","observedAtMs":1,""" + fields[1..] + "}";
        using var original = JsonDocument.Parse(json);
        var method = CodexAppServerNotifications.ThreadRealtimeItemCompleted;
        Assert.True(method.TryRead(new(method.Method, original.RootElement), out var parsed));
        Assert.NotNull(parsed);
        Assert.True(JsonElement.DeepEquals(original.RootElement, JsonSerializer.SerializeToElement(parsed, method.PayloadType)));
    }

    [Fact]
    public void RequiredVariantFieldsAreCheckedInHistoryPages()
    {
        const string json = """
            {"coverage":"ready","projectedThroughItemIndex":5,"snapshotEnd":6,
             "data":[{"position":2,"item":{"id":"i","realtimeSessionId":"s","type":"frame"}}]}
            """;
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(json, CodexAppServerMethods.ThreadRealtimeList.ResultType));
    }
}
