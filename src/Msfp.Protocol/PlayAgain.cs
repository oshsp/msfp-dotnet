using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Msfp.Protocol;

// A play sent again (OMLP playing 2.3): a caller that got no answer sends
// the same request again, with the same requestId, and never gets a second
// playback. The owning server remembers the requestId of each playback it
// starts, per caller.
public static partial class Playback
{
    /// <summary>How long a requestId is remembered after its playback ended (OMLP playing 2.3).</summary>
    public static readonly TimeSpan RequestKept = TimeSpan.FromHours(1);

    // The members of play's request OMLP knows, and those of the objects and
    // arrays of objects they hold; null for a value with none.
    private sealed class Known : Dictionary<string, Known?>
    {
        public Known(params IEnumerable<string> members)
            : base(StringComparer.Ordinal)
        {
            foreach (var m in members)
            {
                this[m] = null;
            }
        }
    }

    // Apart, so that PlayMembers, of another file of Playback, is made before.
    private static class PlayObject
    {
        private static readonly Known Targets =
            new("videoCodec", "maxHeight", "maxBitrateKbps", "audioCodec", "audioChannels", "range", "burnSubtitle");

        public static readonly Known Known = new(PlayMembers)
        {
            ["transcode"] = Targets,
            ["queue"] = new("title", "versionId", "delivery", "mediaType") { ["transcode"] = Targets },
            ["capabilities"] = new("files", "segments", "subtitles")
            {
                ["video"] = new("codec", "codecs", "maxWidth", "maxHeight", "maxFps", "maxBitDepth", "transfers", "hdr", "dv",
                    "interlaced", "maxRefFrames", "threeD"),
                ["audio"] = new("codec", "codecs", "maxChannels", "objects", "maxSampleRate", "maxBitDepth"),
            },
        };
    }

    // Writes a JSON value with only the members known at every level, those
    // of each object in one order; a number by its value.
    private static void WriteKnown(StringBuilder b, JsonNode? v, Known? known)
    {
        switch (v)
        {
            case JsonObject o:
                b.Append('{');
                foreach (var (name, value) in o.Where(m => known is null || known.ContainsKey(m.Key)).OrderBy(m => m.Key, StringComparer.Ordinal))
                {
                    b.Append(JsonValue.Create(name).ToJsonString()).Append(':');
                    WriteKnown(b, value, known?[name]);
                    b.Append(',');
                }

                b.Append('}');
                break;
            case JsonArray a:
                b.Append('[');
                foreach (var e in a)
                {
                    WriteKnown(b, e, known);
                    b.Append(',');
                }

                b.Append(']');
                break;
            case null:
                b.Append("null");
                break;
            default:
                b.Append(JsonMembers.AsString(v) is { } s ? JsonValue.Create(s).ToJsonString()
                    : JsonMembers.AsInteger(v) is { } n ? n.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : v.ToJsonString());
                break;
        }
    }

    /// <summary>
    /// Tells two requests of play apart: the same text for two that have the
    /// same known members with the same values, whatever their order, white
    /// space and unknown members (OMLP playing 2.3). A member written with
    /// its default isn't one left out. "" for a body that isn't a JSON
    /// object.
    /// </summary>
    public static string PlayDigest(ReadOnlySpan<byte> body)
    {
        JsonObject o;
        try
        {
            o = StrictJson.ParseObject(body, nulls: true);
        }
        catch (ProtocolException)
        {
            return "";
        }

        var b = new StringBuilder();
        WriteKnown(b, o, PlayObject.Known);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(b.ToString())));
    }
}

/// <summary>
/// What an owning server keeps of a playback it started under a requestId
/// (OMLP playing 2.3): its request's <see cref="Playback.PlayDigest"/>, and
/// when it ended, if it did.
/// </summary>
/// <param name="Digest">The request's digest.</param>
/// <param name="EndedAt">When its playback ended; null while it is live.</param>
public sealed record RememberedPlay(string Digest, DateTimeOffset? EndedAt = null)
{
    /// <summary>Whether the requestId is remembered no more: its playback ended <see cref="Playback.RequestKept"/> ago.</summary>
    public bool Forgotten(DateTimeOffset now) => EndedAt is { } at && now - at >= Playback.RequestKept;

    /// <summary>
    /// The refusal of a request of the same caller with this requestId, not
    /// <see cref="Forgotten"/>: null, the answer its playback was started
    /// with, for the same request while it is live; 410 playback-stopped once
    /// it has ended; 400 for another request, live or not.
    /// </summary>
    /// <param name="digest">The request's <see cref="Playback.PlayDigest"/>.</param>
    public PlayRefusal? Again(string digest) =>
        digest != Digest ? Playback.BadPlay("another request with the requestId of an earlier one")
        : EndedAt is not null ? new PlayRefusal(410, Playback.ProblemStopped, "the playback of this requestId has ended")
        : null;
}
