namespace OneOSAssistant.Agent.Knowledge;

public sealed class SupportKnowledgeCatalog
{
    private readonly IReadOnlyList<SupportArticle> _articles =
    [
        new(
            Id: "fd-1024",
            Source: "Freshdesk",
            Title: "Zusatzkilometer in der Monatsrechnung erklaeren",
            ModuleKey: "invoice",
            Language: "de",
            Url: "https://support.example.invalid/articles/fd-1024",
            Snippet: "Zusatzkilometer entstehen, wenn die gefahrenen Kilometer den im Tarif enthaltenen Monatswert ueberschreiten."),

        new(
            Id: "md-vehicle-availability",
            Source: "Markdown",
            Title: "Fahrzeug nicht buchbar: Pruefschritte",
            ModuleKey: "vehicle",
            Language: "de",
            Url: "docs/manuals/vehicle-availability.md",
            Snippet: "Ein Fahrzeug ist nicht buchbar, wenn Status, Standort, Sperrzeit, Schaden, fehlende Dokumente oder Inspektion dagegen sprechen."),

        new(
            Id: "fd-2042",
            Source: "Freshdesk",
            Title: "Abo kuendigen oder Fahrzeug wechseln",
            ModuleKey: "contract",
            Language: "de",
            Url: "https://support.example.invalid/articles/fd-2042",
            Snippet: "Aenderungen am Abo muessen anhand Vertragsstatus, Fristen, offenen Zahlungen und Fahrzeugzuordnung geprueft werden."),

        new(
            Id: "md-payments-sepa",
            Source: "Markdown",
            Title: "SEPA- und Zahlungsstatus verstehen",
            ModuleKey: "payment",
            Language: "de",
            Url: "docs/manuals/payment-status.md",
            Snippet: "Fehlgeschlagene Zahlungen werden ueber Mandat, Providerstatus, Ruecklastschriftgrund und offene Posten bewertet.")
    ];

    public IReadOnlyList<SupportArticle> Search(string query, IReadOnlyCollection<string> moduleKeys, string language)
    {
        var normalized = query.ToLowerInvariant();
        var lang = language.StartsWith("de", StringComparison.OrdinalIgnoreCase) ? "de" : "en";
        var candidates = _articles
            .Where(a => a.Language == lang || a.Language == "de")
            .Where(a => moduleKeys.Count == 0 || moduleKeys.Contains(a.ModuleKey))
            .Select(a => new
            {
                Article = a,
                Score = Score(a, normalized, moduleKeys)
            })
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Article.Title)
            .Take(3)
            .Select(x => x.Article with { Score = x.Score })
            .ToList();

        return candidates.Count > 0 ? candidates : _articles.Take(2).ToList();
    }

    private static double Score(SupportArticle article, string query, IReadOnlyCollection<string> moduleKeys)
    {
        var score = moduleKeys.Contains(article.ModuleKey) ? 0.45 : 0.1;
        if (query.Contains("rechnung") || query.Contains("invoice") || query.Contains("gebuehr") || query.Contains("gebühr"))
            score += article.ModuleKey == "invoice" ? 0.4 : 0;
        if (query.Contains("fahrzeug") || query.Contains("vehicle") || query.Contains("buchbar"))
            score += article.ModuleKey == "vehicle" ? 0.4 : 0;
        if (query.Contains("kuendig") || query.Contains("kündig") || query.Contains("subscription") || query.Contains("abo"))
            score += article.ModuleKey == "contract" ? 0.4 : 0;
        if (query.Contains("zahlung") || query.Contains("payment") || query.Contains("sepa"))
            score += article.ModuleKey == "payment" ? 0.4 : 0;
        return Math.Round(score, 2);
    }
}

public sealed record SupportArticle(
    string Id,
    string Source,
    string Title,
    string ModuleKey,
    string Language,
    string Url,
    string Snippet,
    double Score = 0.75);
