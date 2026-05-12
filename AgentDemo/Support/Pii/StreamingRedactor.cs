using System.Text;

namespace AgentDemo.Support.Pii;

// Applies a redaction function to a sliding view of a streamed text so
// multi-character entities split across chunks are matched as a whole.
//
// The idea: hold back the last `tailBuffer` characters of each chunk until
// a later chunk arrives (or the stream ends). The redaction function only
// sees text where any partial entity has been completed.
public sealed class StreamingRedactor
{
    private readonly Func<string, string> _redact;
    private readonly int _tail;
    private readonly StringBuilder _pending = new();

    public StreamingRedactor(Func<string, string> redact, int tailBuffer)
    {
        _redact = redact;
        _tail = tailBuffer;
    }

    public string Push(string chunk)
    {
        _pending.Append(chunk);
        if (_pending.Length <= _tail) return string.Empty;

        // Redact the WHOLE pending buffer first — this ensures any entity
        // straddling the head/tail boundary is matched as a whole. Only
        // then split into "release head" and "keep tail". The kept tail
        // may already contain redaction tokens ([STEUER_ID_1] etc.) — those
        // don't re-match PII patterns, so re-running the redactor on the
        // next chunk is safe.
        var redactedFull = _redact(_pending.ToString());

        // Need at least `_tail` characters of headroom after redaction
        // before we can safely release anything; otherwise an entity could
        // still be partially in the tail of the redacted output.
        if (redactedFull.Length <= _tail)
        {
            _pending.Clear();
            _pending.Append(redactedFull);
            return string.Empty;
        }

        var releaseLength = redactedFull.Length - _tail;
        var releasable = redactedFull.Substring(0, releaseLength);
        var kept = redactedFull.Substring(releaseLength);
        _pending.Clear();
        _pending.Append(kept);

        return releasable;
    }

    public string Flush()
    {
        if (_pending.Length == 0) return string.Empty;
        var remaining = _pending.ToString();
        _pending.Clear();
        return _redact(remaining);
    }
}
