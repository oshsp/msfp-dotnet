using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Msfp.Protocol;

namespace Msfp.Tests;

// OMLP's rules of 2026-12-26 (msfp-go's again_test.go): a play sent again
// with its requestId, a next that doesn't go on, extras in another library,
// the revisions of images and lyrics, and the names of libraries.
public sealed class AgainTests
{
    private const string Film = "movie/tmdb/949";

    // Makes A lose the next n answers to a call: a proxy in front of it
    // answers in its place, unsigned. Before runs at each one lost.
    private static void LoseAnswers(Sharing s, string call, int n, Action? before = null) => s.Hostile((path, h, _) =>
    {
        if (!path.EndsWith("/" + call, StringComparison.Ordinal) || Interlocked.Decrement(ref n) < 0)
        {
            return null;
        }

        before?.Invoke();
        h.Remove(Signing.HeaderSignature);
        h.Set("X-Test-Status", "502");
        return "bad gateway"u8.ToArray();
    });

    private static string RequestId(Seen x) => (string?)JsonNode.Parse(x.RequestBody)!["requestId"] ?? "";

    private static async Task<MsfpError> FailsAsync(Func<Task> f) => (await Assert.ThrowsAsync<MsfpException>(f)).Code;

    private static List<string> Keys(Dictionary<string, Title> titles) => [.. titles.Keys.Order(StringComparer.Ordinal)];

    // Counts what B sends A's play, and refuses the connections while Closed.
    private sealed class Counting : DelegatingHandler
    {
        public bool Closed { get; set; }

        public int Plays { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/play", StringComparison.Ordinal))
            {
                Plays++;
            }

            return Closed ? throw new HttpRequestException("connection refused") : base.SendAsync(request, cancellationToken);
        }
    }

    // A play whose answer is lost is sent once more with its requestId, and
    // starts one playback (OMLP playing 2.3): the limits count one, and what
    // it replaces ends once.
    [Fact]
    public async Task PlayAnswerLost()
    {
        var h = HostKit.FilmHost();
        var counting = new Counting();
        using var s = await Sharing.StartAsync(h, cfgB: c =>
        {
            counting.InnerHandler = c.Transport!;
            return c with { Transport = counting };
        });
        var play = new PlayRequest { Title = Film };
        var old = await s.B.Engine.PlayAsync(s.OnB, play);
        LoseAnswers(s, "play", 1);
        var pb = await s.B.Engine.PlayAsync(s.OnB, play with { Replaces = old.Id });
        await s.WaitAsync();
        var plays = s.Exchanges("play");
        Assert.Equal(3, plays.Count);
        Assert.Equal(plays[1].RequestBody, plays[2].RequestBody);
        Assert.NotEqual(plays[1].RequestSignature, plays[2].RequestSignature);
        Assert.Equal((22, 22), (RequestId(plays[0]).Length, RequestId(plays[1]).Length)); // 128 random bits
        Assert.NotEqual(RequestId(plays[0]), RequestId(plays[1]));
        Assert.Single(s.A.Engine.Playbacks());
        Assert.Equal(2, h.Starts().Count);
        Assert.Equal(("h1", EndReason.Replaced), Assert.Single(h.Stops().Select(x => (x.Key, x.Value))));
        await s.B.Engine.StopAsync(pb.Id, -1);
        await s.WaitAsync();
        Assert.Empty(s.A.Engine.Playbacks());

        // Lost twice: busy now, and no third request.
        LoseAnswers(s, "play", 2);
        Assert.Equal(MsfpError.ServerBusy, await FailsAsync(() => s.B.Engine.PlayAsync(s.OnB, play)));
        Assert.Equal(5, s.Exchanges("play").Count);

        // Its playback over before it is asked again: busy now, a new play
        // starts another.
        LoseAnswers(s, "play", 1, () =>
        {
            foreach (var v in s.A.Engine.Playbacks())
            {
                s.A.Engine.StopPlayback(v.Id, EndReason.Operator);
            }
        });
        Assert.Equal(MsfpError.ServerBusy, await FailsAsync(() => s.B.Engine.PlayAsync(s.OnB, play)));
        var last = s.Exchanges("play")[^1];
        Assert.Equal(410, last.Status);
        Assert.Contains("\"playback-stopped\"", last.ResponseBody, StringComparison.Ordinal);
        await s.B.Engine.PlayAsync(s.OnB, play);

        // No connection at all: asked once.
        (counting.Closed, counting.Plays) = (true, 0);
        Assert.Equal(MsfpError.ServerBusy, await FailsAsync(() => s.B.Engine.PlayAsync(s.OnB, play)));
        Assert.Equal(1, counting.Plays);
    }

    private static async Task<(int Status, string Body)> AskAsync(Sharing s, string body)
    {
        var (status, answer) = await s.B.Engine.CallForTestAsync(s.OnB, "play", Encoding.UTF8.GetBytes(body));
        return (status, Encoding.UTF8.GetString(answer));
    }

    // The owning side's memory of a requestId (OMLP playing 2.3): the same
    // answer while its playback lives, without keeping it alive; 410 for an
    // hour after; 400 for another request; a refused play isn't remembered.
    [Fact]
    public async Task RequestIdRemembered()
    {
        var h = HostKit.FilmHost();
        var clock = new FakeTime(1800000000);
        using var s = await Sharing.StartAsync(h, clock: clock);
        await s.A.Engine.SetLimitsAsync(s.OnA, new Limits { Streams = 1, Transcodes = 1 });
        async Task Want(string body, int status, string problem)
        {
            var (got, answer) = await AskAsync(s, body);
            Assert.True(got == status && answer.Contains($"\"type\":\"{problem}\"", StringComparison.Ordinal), $"{body}: {got} {answer}, want {status} {problem}");
        }

        const string Body = """{"title":"movie/tmdb/949","requestId":"R1"}""";
        var first = await AskAsync(s, Body);
        Assert.Equal(200, first.Status);
        Assert.Equal(first, await AskAsync(s, """{"later":true, "requestId":"R1", "title":"movie/tmdb/949"}"""));
        var seen = s.Exchanges("play");
        Assert.NotEqual(seen[0].ResponseSignature, seen[1].ResponseSignature);
        await Want("""{"title":"movie/tmdb/949","purpose":"play","requestId":"R1"}""", 400, "invalid-request");
        await Want("""{"title":"movie/tmdb/949","requestId":"R2"}""", 409, "stream-limit-reached");
        await Want("""{"title":"movie/tmdb/949","requestId":"a.b"}""", 400, "invalid-request");

        // Sent again is no use: the playback idles out all the same (120
        // seconds by default), noticed at the next request.
        clock.Advance(TimeSpan.FromSeconds(100));
        Assert.Equal(first, await AskAsync(s, Body));
        clock.Advance(TimeSpan.FromSeconds(30));
        await Want(Body, 410, "playback-stopped");
        await Want("""{"title":"movie/tmdb/949","startPositionMs":1,"requestId":"R1"}""", 400, "invalid-request");
        Assert.Equal(200, (await AskAsync(s, """{"title":"movie/tmdb/949","requestId":"R2"}""")).Status);
        clock.Advance(TimeSpan.FromMinutes(59));
        await s.A.Engine.RunOnceAsync();
        await Want(Body, 410, "playback-stopped");
        clock.Advance(TimeSpan.FromMinutes(2));
        var anew = await AskAsync(s, Body);
        Assert.Equal(200, anew.Status);
        Assert.NotEqual(first.Body, anew.Body);
    }

    // Two plays with one requestId that come together start one playback; the
    // second is answered as the first, or judged anew when the first is
    // refused.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestIdTogether(bool refused)
    {
        var h = HostKit.FilmHost();
        using var s = await Sharing.StartAsync(h);
        var hold = new TaskCompletionSource();
        using var entered = new SemaphoreSlim(0);
        (h.Hold, h.Entered, h.StartError) = (hold.Task, entered, refused ? new MsfpException(MsfpError.NotPlayable) : null);
        const string Body = """{"title":"movie/tmdb/949","requestId":"R1"}""";
        var a = AskAsync(s, Body);
        await entered.WaitAsync();
        var b = AskAsync(s, Body);
        Assert.False(await entered.WaitAsync(300), "the second started while the first was being answered");
        hold.SetResult();
        var (first, second) = (await a, await b);
        Assert.Equal(first, second);
        Assert.Equal(refused ? 409 : 200, first.Status);
        Assert.Equal(refused ? 0 : 1, h.Starts().Count);
        Assert.Equal(refused, await entered.WaitAsync(0)); // judged after the first
    }

    // A peer that hangs up while its play starts loses nothing: the stream
    // admitted is freed, and the same request starts it anew.
    [Fact]
    public async Task HungUpWhileStarting()
    {
        var h = HostKit.FilmHost();
        using var s = await Sharing.StartAsync(h, a => a with { Playback = new HangsOnce(h) });
        await s.A.Engine.SetLimitsAsync(s.OnA, new Limits { Streams = 1, Transcodes = 1 });
        const string Body = """{"title":"movie/tmdb/949","requestId":"R1"}""";
        var key = await Kit.KeyAsync(s.B, r => r.Current, "msfp current key");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Kit.SendAsync(s.A, key, "play", Encoding.UTF8.GetBytes(Body)));
        Assert.Equal(200, (await AskAsync(s, Body)).Status);
        Assert.Single(s.A.Engine.Playbacks());
    }

    // A host whose first start is admitted, then cancelled.
    private sealed class HangsOnce(IPlayback host) : IPlayback
    {
        private bool _hung;

        public ValueTask<CopyInfo> DescribeAsync(PeerRef peer, string copy, CancellationToken ct) => host.DescribeAsync(peer, copy, ct);

        public ValueTask<Started> StartAsync(StartRequest request, CancellationToken ct)
        {
            if (_hung)
            {
                return host.StartAsync(request, ct);
            }

            _hung = true;
            request.Admit!("direct");
            throw new OperationCanceledException();
        }

        public ValueTask ProgressAsync(Report report, CancellationToken ct) => host.ProgressAsync(report, ct);

        public ValueTask StopAsync(string handle, EndReason reason, CancellationToken ct) => host.StopAsync(handle, reason, ct);
    }

    // Only an absent next ends a reading (OMLP listing 3.1): an empty one, or
    // one that doesn't go on, fails it, whole or of changes, and the list and
    // the seq kept stay as they were.
    [Fact]
    public async Task NextThatDoesNotGoOn()
    {
        var h = new FakeHost();
        h.Film("films", "movie/tmdb/1", "en");
        h.Film("films", "movie/tmdb/2", "en");
        using var s = await Sharing.StartAsync(h);
        var seq = (await s.B.RecordAsync(s.OnB)).CatalogRead.Seq;
        var keys = Keys(await s.PeerTitlesAsync());
        Assert.Equal(2, keys.Count);
        Assert.NotEqual(0, seq);
        h.Remove("movie/tmdb/1");
        h.Film("films", "movie/tmdb/3", "en");
        s.A.Engine.CatalogChanged();
        foreach (var whole in new[] { false, true })
        {
            if (whole)
            {
                await s.B.Store.UpdateAsync(async tx =>
                {
                    var rec = (await tx.PeerAsync(s.OnB))!;
                    rec.CatalogRead = rec.CatalogRead with { Seq = 0 };
                    await tx.PutPeerAsync(rec);
                }, CancellationToken.None);
                seq = 0;
            }

            // "a" goes on from "", and not from itself.
            foreach (var (next, want) in new[] { ("", 1), ("a", 2) })
            {
                var (pages, changes) = (0, false);
                s.Hostile((path, _, body) =>
                {
                    if (!path.EndsWith("/titles", StringComparison.Ordinal))
                    {
                        return null;
                    }

                    var o = JsonNode.Parse(body)!.AsObject();
                    pages++;
                    changes = (bool?)o["changes"] ?? false;
                    o["next"] = next;
                    return Encoding.UTF8.GetBytes(o.ToJsonString());
                });
                Assert.Equal(MsfpError.Unreachable, await FailsAsync(() => s.B.Engine.ReadNowAsync(s.OnB)));
                Assert.Equal((want, !whole), (pages, changes));
                Assert.Equal(keys, Keys(await s.PeerTitlesAsync())); // a failed reading changes nothing
                Assert.Equal(seq, (await s.B.RecordAsync(s.OnB)).CatalogRead.Seq);
            }
        }

        s.Hostile(null);
        await s.B.Engine.ReadNowAsync(s.OnB);
        Assert.Equal(["movie/tmdb/2", "movie/tmdb/3"], Keys(await s.PeerTitlesAsync()));
    }

    // A reading of more changes than are worth holding until its last page
    // becomes one of the whole list.
    [Fact]
    public async Task ManyChangesReadWhole()
    {
        var h = new FakeHost();
        h.Film("films", "movie/tmdb/1", "en");
        using var s = await Sharing.StartAsync(h);
        h.Film("films", "movie/tmdb/2", "en");
        s.A.Engine.CatalogChanged();
        var pages = 0;
        s.Hostile((path, _, _) =>
        {
            if (!path.EndsWith("/titles", StringComparison.Ordinal) || pages > 10)
            {
                return null;
            }

            pages++;
            var gone = Enumerable.Range(0, 5000).Select(i => string.Create(CultureInfo.InvariantCulture, $"movie/tmdb/{pages + 100}{i:D4}")).ToList();
            return JsonOut.Object(o => o.Objects("titles", Array.Empty<int>(), (_, _) => { }).Bool("changes", true).Strings("gone", gone)
                .Integer("seq", 9).String("next", gone[^1]));
        });
        await s.B.Engine.ReadNowAsync(s.OnB);
        Assert.Equal(11, pages);
        var last = JsonNode.Parse(s.Exchanges("titles")[^1].RequestBody)!;
        Assert.True(last["after"] is null && last["since"] is null, last.ToJsonString());
        Assert.Equal(["movie/tmdb/1", "movie/tmdb/2"], Keys(await s.PeerTitlesAsync()));
    }

    // An extra is sent in a library that holds its title too, the first of
    // them, whichever library its title is sent in (OMLP listing 3.5); and
    // follows its title when the title's libraries change.
    [Fact]
    public async Task ExtraInAnotherLibrary()
    {
        const string Key = "movie/tmdb/1";
        var h = new FakeHost
        {
            Libs = [new Library { Id = "one", Name = "one" }, new Library { Id = "two", Name = "two" }, new Library { Id = "three", Name = "three" }],
        };
        h.Film("one", Key, "en");
        h.Titles[Key].Libraries = ["one", "two"];
        foreach (var (x, lib) in new[] { ("a", "one"), ("b", "two"), ("c", "three") })
        {
            var k = Key + "/x/" + x;
            h.Titles[k] = new VideoTitle { Key = k, Kind = "extra", Libraries = [lib], ExtraType = "trailer", Copies = FakeHost.OneCopy(k) };
        }

        using var s = await Sharing.StartAsync(h);
        var pub = (await s.B.Engine.TheirLibrariesAsync(s.OnB)).ToDictionary(l => l.Name, l => l.Id);
        string First(string x, string y) => string.CompareOrdinal(pub[x], pub[y]) < 0 ? x : y;
        async Task Check(params (string Key, string Library)[] want) => Assert.Equal(
            want.Select(w => (w.Key, pub[w.Library])),
            (await s.PeerTitlesAsync()).OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (t.Key, Assert.Single(t.Value.Libraries!))));
        await Check((Key, First("one", "two")), (Key + "/x/a", "one"), (Key + "/x/b", "two"));
        await s.B.Engine.PlayAsync(s.OnB, new PlayRequest { Title = Key + "/x/b" });
        Assert.Equal(MsfpError.NotPlayable, await FailsAsync(() => s.B.Engine.PlayAsync(s.OnB, new PlayRequest { Title = Key + "/x/c" })));

        // Its film moves: a reading of changes tells of the extras too.
        h.Titles[Key].Libraries = ["two", "three"];
        s.A.Engine.CatalogChanged();
        await s.B.Engine.ReadNowAsync(s.OnB);
        Assert.Contains("\"changes\":true", s.Exchanges("titles")[^1].ResponseBody, StringComparison.Ordinal);
        await Check((Key, First("two", "three")), (Key + "/x/b", "two"), (Key + "/x/c", "three"));

        // The library it plays from withdrawn, though its film stays offered.
        Assert.Equal(Key + "/x/b", Assert.Single(s.A.Engine.Playbacks()).Title);
        await s.A.Engine.SetOffersAsync(s.OnA, ["one", "three"]);
        await s.WaitAsync();
        Assert.Empty(s.A.Engine.Playbacks());
    }

    // The revisions of a local title's image and of a copy's lyrics travel,
    // and a new one alone is a change of the title (OMLP listing 4.3, music
    // 3.3).
    [Fact]
    public async Task Revisions()
    {
        const string Track = "track/mb/0c000000-0000-4000-8000-000000000003";
        const string Artist = "artist/local/Ar7";
        var (h, local, _) = TitlesTests.LocalHost();
        h.Libs = [new Library { Id = "films", Name = "Films" }, new Library { Id = "music", Name = "Music" }];
        h.Titles[Track] = HostKit.MusicTrack(Track, "t");
        h.Titles[Artist] = new MusicTitle { Key = Artist, Kind = "artist", Libraries = ["music"], Name = "The Garage Band", Image = true };
        void Set(string rev)
        {
            ((VideoTitle)h.Titles[local]).ImageRevision = rev;
            ((MusicTitle)h.Titles[Artist]).ImageRevision = rev;
            var copies = ((MusicTitle)h.Titles[Track]).Copies!;
            copies[0] = copies[0] with { Lyrics = "synced", LyricsRevision = rev };
        }

        Set("r1");
        using var s = await Sharing.StartAsync(h);
        await s.A.Engine.SetLocalAsync(s.OnA, true);
        foreach (var (rev, want) in new[] { ("r1", "r1"), ("r2", "r2"), ("", ""), ("not one", ""), ("r3", "r3") })
        {
            Set(rev);
            s.A.Engine.CatalogChanged();
            await s.B.Engine.ReadNowAsync(s.OnB);
            Assert.Equal(rev != "r1", s.Exchanges("titles")[^1].ResponseBody.Contains("\"changes\":true", StringComparison.Ordinal));
            var got = await s.PeerTitlesAsync();
            Assert.Equal((want, want, want), (((VideoTitle)got[local]).ImageRevision ?? "", ((MusicTitle)got[Artist]).ImageRevision ?? "",
                ((MusicTitle)got[Track]).Copies![0].LyricsRevision));
        }
    }

    // A library's name keeps the joiners and the flags of OMLP base 2.1; a
    // server's keeps none (MSFP core 9.1).
    [Fact]
    public async Task NamesOfLibrariesAndServers()
    {
        const string Name = "می\u200cخواهم \U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F";
        var h = new FakeHost { Libs = [new Library { Id = "films", Name = Name + "\u202e" }, new Library { Id = "none", Name = "\u200d\u202e" }] };
        using var s = await Sharing.StartAsync(h, a => a with { Name = () => Name });
        Assert.Equal(["?", Name], (await s.B.Engine.TheirLibrariesAsync(s.OnB)).Select(l => l.Name).Order(StringComparer.Ordinal));
        Assert.Equal("میخواهم \U0001F3F4", Assert.Single(await s.B.Engine.PeersAsync()).Name);
    }
}
