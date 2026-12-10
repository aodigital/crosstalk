using System.Text;
using System.Text.Json;
using Crosstalk.Platforms.YouTube;
using Crosstalk.Relay;

namespace Crosstalk.Tests;

public class YouTubeStreamParsingTests
{
    static async Task<List<string>> Split(string body, int chunkSize = 7)
    {
        // Feed the parser in small chunks so object boundaries land mid-buffer, like a real network stream.
        var bytes = Encoding.UTF8.GetBytes(body);
        var stream = new ChunkedStream(bytes, chunkSize);
        var result = new List<string>();
        await foreach (var obj in YouTubeChatSource.ReadJsonObjectsAsync(stream, CancellationToken.None))
            result.Add(obj);
        return result;
    }

    [Fact]
    public async Task Splits_newline_separated_objects()
    {
        var objs = await Split("{\"a\":1}\n{\"b\":2}\n");
        Assert.Equal(2, objs.Count);
        Assert.Equal(1, JsonDocument.Parse(objs[0]).RootElement.GetProperty("a").GetInt32());
        Assert.Equal(2, JsonDocument.Parse(objs[1]).RootElement.GetProperty("b").GetInt32());
    }

    [Fact]
    public async Task Splits_concatenated_and_array_wrapped_objects()
    {
        var objs = await Split("[{\"a\":1},{\"b\":{\"nested\":[1,2,{\"c\":3}]}}]{\"d\":4}");
        Assert.Equal(3, objs.Count);
        Assert.Equal(3, JsonDocument.Parse(objs[1]).RootElement.GetProperty("b").GetProperty("nested")[2].GetProperty("c").GetInt32());
        Assert.Equal(4, JsonDocument.Parse(objs[2]).RootElement.GetProperty("d").GetInt32());
    }

    [Fact]
    public async Task Braces_and_quotes_inside_strings_do_not_confuse_it()
    {
        var text = "look at this } { \\\" }} 😂 \\\\";
        var body = "{\"items\":[{\"snippet\":{\"displayMessage\":\"" + text + "\"}}]}{\"x\":1}";
        var objs = await Split(body, chunkSize: 3);
        Assert.Equal(2, objs.Count);
        var parsed = JsonDocument.Parse(objs[0]).RootElement.GetProperty("items")[0].GetProperty("snippet").GetProperty("displayMessage").GetString();
        Assert.Equal("look at this } { \" }} 😂 \\", parsed);
    }

    [Fact]
    public void Maps_a_text_message_item()
    {
        var json = """
        {
          "id": "abc123",
          "snippet": {
            "type": "textMessageEvent",
            "liveChatId": "chat1",
            "authorChannelId": "UC_author",
            "publishedAt": "2026-12-08T10:00:00.000Z",
            "hasDisplayContent": true,
            "displayMessage": "hello :wave: there",
            "textMessageDetails": { "messageText": "hello :wave: there" }
          },
          "authorDetails": { "channelId": "UC_author", "displayName": "Dave", "isChatModerator": true, "isChatOwner": false }
        }
        """;
        var msg = YouTubeChatSource.ToMessage(JsonDocument.Parse(json).RootElement);
        Assert.NotNull(msg);
        Assert.Equal(Platform.YouTube, msg!.Platform);
        Assert.Equal("abc123", msg.Id);
        Assert.Equal("UC_author", msg.AuthorId);
        Assert.Equal("Dave", msg.AuthorName);
        Assert.Equal("hello :wave: there", msg.Text);
        Assert.True(msg.AuthorIsModerator);
        Assert.False(msg.EmoteOnly);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero), msg.Timestamp);
    }

    [Fact]
    public void Custom_emoji_only_is_flagged_and_unknown_events_are_skipped()
    {
        var emoji = YouTubeChatSource.ToMessage(JsonDocument.Parse("""{"id":"1","snippet":{"type":"textMessageEvent","displayMessage":":fire: :fire:","publishedAt":"2026-12-08T10:00:00Z"},"authorDetails":{"channelId":"c","displayName":"n"}}""").RootElement);
        Assert.NotNull(emoji);
        Assert.True(emoji!.EmoteOnly);

        var member = YouTubeChatSource.ToMessage(JsonDocument.Parse("""{"id":"2","snippet":{"type":"newSponsorEvent","displayMessage":"x joined"}}""").RootElement);
        Assert.Equal(MessageKind.Membership, member!.Kind);

        var tombstone = YouTubeChatSource.ToMessage(JsonDocument.Parse("""{"id":"3","snippet":{"type":"tombstone"}}""").RootElement);
        Assert.Null(tombstone);
    }

    sealed class ChunkedStream(byte[] data, int chunk) : Stream
    {
        int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(Math.Min(chunk, count), data.Length - _pos);
            Array.Copy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(0, QuotaMeter.Mode.Normal, 0)]      // messages flowed: resume at once
    [InlineData(1, QuotaMeter.Mode.Normal, 1)]
    [InlineData(2, QuotaMeter.Mode.Normal, 2)]
    [InlineData(3, QuotaMeter.Mode.Normal, 4)]
    [InlineData(4, QuotaMeter.Mode.Normal, 6)]      // capped
    [InlineData(10, QuotaMeter.Mode.Normal, 6)]
    [InlineData(10, QuotaMeter.Mode.Conserve, 20)]
    [InlineData(10, QuotaMeter.Mode.Exhausted, 60)]
    public void Quiet_chat_resumes_with_a_growing_pause(int idle, QuotaMeter.Mode mode, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), YouTubeChatSource.ResumePause(idle, mode));
    }
}
