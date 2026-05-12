using System.Text.RegularExpressions;

namespace AgentDemo.Support.Pii;

// PII detection contract + regex implementation extracted from Scenario19
// so the scenario can focus on the policy story instead of being buried by
// helper types.
//
// • IPiiDetector is the swap point. Replace RegexPiiDetector with a
//   Presidio- or Azure-AI-Language-backed implementation; the rest of the
//   pipeline (vault, gateway, streaming redactor, audit) is unchanged.
// • PiiHit is the detector's output shape (offset + label + raw value).

public interface IPiiDetector
{
    IReadOnlyList<PiiHit> Detect(string text);
}

public sealed record PiiHit(int Start, int Length, string Label, string Value);

// Regex source generation produces a state machine at compile time — faster
// than RegexOptions.Compiled and AOT-friendly.
public sealed partial class RegexPiiDetector : IPiiDetector
{
    [GeneratedRegex(@"\b\d{11}\b")]
    private static partial Regex SteuerIdRegex();

    [GeneratedRegex(@"\b\d{2}\d{6}[A-Z]\d{3}\b")]
    private static partial Regex SozialIdRegex();

    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{8}\b")]
    private static partial Regex PersonalAusweisRegex();

    [GeneratedRegex(@"\b[A-ZÄÖÜ]{1,3}-[A-ZÄÖÜ]{1,2}\s?\d{1,4}[EH]?\b")]
    private static partial Regex KfzRegex();

    [GeneratedRegex(@"\bDE\d{2}\d{18}\b")]
    private static partial Regex DeIbanRegex();

    [GeneratedRegex(@"\b[A-Z]{2}\d{2}[A-Z0-9]{1,30}\b")]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b\d{3}-\d{2}-\d{4}\b")]
    private static partial Regex SsnRegex();

    [GeneratedRegex(@"\+?\d[\d \-\(\)]{7,}\d")]
    private static partial Regex PhoneRegex();

    // Order matters: more specific (longer/anchored) patterns first so they
    // win against broader ones. EU and German entities first to bias toward
    // the project's deployment context.
    private static readonly (string Label, Regex Pattern)[] Patterns =
    {
        ("STEUER_ID",        SteuerIdRegex()),
        ("SOZIAL_ID",        SozialIdRegex()),
        ("PERSONAL_AUSWEIS", PersonalAusweisRegex()),
        ("KFZ",              KfzRegex()),
        ("DE_IBAN",          DeIbanRegex()),
        ("IBAN",             IbanRegex()),
        ("EMAIL",            EmailRegex()),
        ("SSN_US",           SsnRegex()),
        ("PHONE",            PhoneRegex()),
    };

    public IReadOnlyList<PiiHit> Detect(string text)
    {
        var hits = new List<PiiHit>();
        var claimed = new bool[text.Length];

        foreach (var (label, regex) in Patterns)
        {
            foreach (Match m in regex.Matches(text))
            {
                // Skip overlaps with already-matched ranges so we don't double-tokenize.
                var overlaps = false;
                for (var i = m.Index; i < m.Index + m.Length; i++)
                {
                    if (claimed[i]) { overlaps = true; break; }
                }
                if (overlaps) continue;

                for (var i = m.Index; i < m.Index + m.Length; i++) claimed[i] = true;
                hits.Add(new PiiHit(m.Index, m.Length, label, m.Value));
            }
        }

        return hits.OrderBy(h => h.Start).ToList();
    }
}
