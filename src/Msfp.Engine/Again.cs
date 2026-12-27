using Msfp.Protocol;

namespace Msfp;

/// <summary>
/// A play that came with a requestId (OMLP playing 2.3): what is remembered
/// of it, the playback it started and its 200, ticket included, while that
/// playback is live. Done completes once it is answered. All but Done under
/// the plays' lock.
/// </summary>
internal sealed class AskedPlay(string digest)
{
    public RememberedPlay Kept { get; private set; } = new(digest);

    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public LivePlayback? Playback { get; set; }

    public Answer? Answer { get; set; }

    /// <summary>Its playback ended: its answer is worth nothing now.</summary>
    public void End(DateTimeOffset now) => (Kept, Playback, Answer) = (Kept with { EndedAt = now }, null, null);
}

// A play sent again, on the owning side (OMLP playing 2.3, MSFP core 8.3):
// a peer that got no answer sends its request again with the same requestId,
// signed anew, and gets the answer of the playback it started, never a
// second one. Requests are remembered in memory, as playbacks are.
public sealed partial class MsfpEngine
{
    // Answers a peer's play with start's answer, or, when it comes with the
    // requestId of an earlier one, as RememberedPlay.Again says: the same
    // answer, with nothing started, counted, replaced or kept alive; or a
    // refusal. Of two that come together, the second waits for the first's
    // answer. The peer is the pairing: its requests are remembered across a
    // change of its key. A play that started nothing is forgotten.
    private async Task<Answer> PlayOnceAsync(string peer, string requestId, byte[] body, Func<AskedPlay?, Task<Answer>> start, CancellationToken ct)
    {
        if (requestId.Length == 0)
        {
            return await start(null).ConfigureAwait(false);
        }

        var key = (peer, requestId);
        var digest = Playback.PlayDigest(body);
        var mine = new AskedPlay(digest);
        while (true)
        {
            AskedPlay? first;
            lock (_plays)
            {
                if (!_plays.Asked.TryGetValue(key, out first) || first.Kept.Forgotten(Now()))
                {
                    _plays.Asked[key] = mine;
                    break;
                }
            }

            await first.Done.Task.WaitAsync(ct).ConfigureAwait(false);
            LivePlayback? pb;
            lock (_plays)
            {
                if (_plays.Asked.GetValueOrDefault(key) != first)
                {
                    continue; // refused, so not remembered: this one is new
                }

                pb = first.Playback;
            }

            if (pb is not null)
            {
                EndIfDue(pb); // an ending due, not noticed yet
            }

            lock (_plays)
            {
                return first.Kept.Again(digest) is { } refusal ? RefusalOf(refusal) : first.Answer!;
            }
        }

        Answer? output = null;
        try
        {
            return output = await start(mine).ConfigureAwait(false);
        }
        finally
        {
            lock (_plays)
            {
                if (output is not { Status: 200 })
                {
                    _plays.Asked.Remove(key);
                }
                else if (mine.Kept.EndedAt is null) // it may have ended already
                {
                    mine.Answer = output;
                }
            }

            mine.Done.SetResult();
        }
    }
}
