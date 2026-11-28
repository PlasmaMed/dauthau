using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DauThau;

public sealed partial class Matcher
{
    public static readonly string[] Scopes = ["TITLE", "SCOPE", "DESCRIPTION", "PDF_CONTENT"];
    public static readonly string[] Modes = ["EXACT_PHRASE", "ALL_TOKENS", "ANY_TOKEN"];

    public sealed record Rule(Keyword Keyword, string[] Terms, string[][] Required, string[][] Excluded);
    public sealed record Plan(KeywordGroup Group, Rule[] Rules, string[] Emails);
    sealed record Token(string Value, int Start, int End);
    sealed record Region(string Scope, string Content, PageText? Page, Token[] Tokens)
    {
        public ILookup<string, Token> ByValue { get; } = Tokens.ToLookup(token => token.Value);
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}][\p{L}\p{Nd}\p{M}]*", RegexOptions.CultureInvariant)]
    private static partial Regex Words();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    static string Normalize(string text)
    {
        var output = new StringBuilder();
        foreach (var character in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            output.Append(character is 'đ' or 'Đ' ? 'd' : char.ToLowerInvariant(character));
        }
        return output.ToString();
    }

    static Token[] Tokenize(string text) => Words().Matches(text)
        .Select(word => new Token(Normalize(word.Value), word.Index, word.Index + word.Length)).ToArray();

    public static string[] Terms(string text) => Tokenize(text).Select(token => token.Value).ToArray();

    public static Plan[] Compile(ConfigurationData data)
    {
        var recipients = data.Recipients.Where(r => r.IsActive).ToDictionary(r => r.Id, r => r.Email);
        var rules = data.Keywords.Where(k => k.IsActive).ToLookup(k => k.GroupId);
        return data.Groups.Where(g => g.IsActive).Select(g => new Plan(g,
            rules[g.Id].Select(k => new Rule(k, Terms(k.KeywordText), k.RequiredKeywords.Select(Terms).ToArray(),
                k.ExcludeKeywords.Select(Terms).ToArray())).ToArray(),
            g.RecipientIds.Where(recipients.ContainsKey).Select(id => recipients[id]).ToArray())).ToArray();
    }

    public static GroupMatch[] Match(Tender tender, IReadOnlyList<PageText> pages, Plan[] plans)
    {
        var regions = new List<Region>
        {
            new("TITLE", tender.Title, null, Tokenize(tender.Title)),
            new("SCOPE", tender.Scope, null, Tokenize(tender.Scope)),
            new("DESCRIPTION", tender.Description, null, Tokenize(tender.Description))
        };
        regions.AddRange(pages.Select(p => new Region("PDF_CONTENT", p.Text, p, Tokenize(p.Text))));

        var result = new List<GroupMatch>();
        foreach (var plan in plans)
        {
            var evidence = new List<Evidence>();
            foreach (var rule in plan.Rules)
            {
                // AND/NOT apply across the tender. The main expression must appear in a selected region.
                if (rule.Excluded.Any(term => regions.Any(r => Phrase(r, term) is not null)) ||
                    rule.Required.Any(term => !regions.Any(r => Phrase(r, term) is not null))) continue;

                var hits = new Dictionary<string, Evidence>();
                foreach (var region in regions)
                {
                    if (hits.ContainsKey(region.Scope) || !rule.Keyword.SearchScopes.Contains(region.Scope) ||
                        !plan.Group.Weights.TryGetValue(region.Scope, out var weight) || weight <= 0) continue;
                    var tokens = rule.Keyword.MatchMode == "EXACT_PHRASE"
                        ? Phrase(region, rule.Terms) : TokensFor(region, rule.Terms, rule.Keyword.MatchMode == "ALL_TOKENS");
                    if (tokens is null) continue;
                    hits.Add(region.Scope, new(rule.Keyword.KeywordText, region.Scope, region.Page?.AttachmentName,
                        region.Page?.Page, Snippet(region.Content, tokens), weight * rule.Keyword.WeightScore, region.Page?.Method));
                }
                evidence.AddRange(hits.Values);
            }

            // Each rule contributes at most once per region type, including all PDF pages combined.
            var score = evidence.Sum(e => e.Score);
            if (score >= plan.Group.MinScore)
                result.Add(new(plan.Group.Id, plan.Group.Name, score, evidence.OrderByDescending(e => e.Score).ToArray()));
        }
        return result.OrderByDescending(match => match.Score).ThenBy(match => match.GroupId).ToArray();
    }

    static Token[]? Phrase(Region region, string[] terms)
    {
        if (terms.Length == 0 || !region.ByValue.Contains(terms[0])) return null;
        var tokens = region.Tokens;
        for (var i = 0; i <= tokens.Length - terms.Length; i++)
        {
            var offset = 0;
            while (offset < terms.Length && tokens[i + offset].Value == terms[offset]) offset++;
            if (offset == terms.Length) return [tokens[i], tokens[i + terms.Length - 1]];
        }
        return null;
    }

    static Token[]? TokensFor(Region region, string[] terms, bool all)
    {
        var matches = new List<Token>();
        foreach (var term in terms.Distinct())
        {
            var token = region.ByValue[term].FirstOrDefault();
            if (token is null)
            {
                if (all) return null;
                continue;
            }
            matches.Add(token);
        }
        return matches.Count == 0 ? null : matches.OrderBy(t => t.Start).ToArray();
    }

    static string Snippet(string content, Token[] matches)
    {
        string Around(int first, int last)
        {
            var start = Math.Max(first - 55, 0);
            var end = Math.Min(last + 80, content.Length);
            return (start > 0 ? "…" : "") + Whitespace().Replace(content[start..end].Trim(), " ") +
                (end < content.Length ? "…" : "");
        }

        return matches[^1].End - matches[0].Start <= 180
            ? Around(matches[0].Start, matches[^1].End)
            : string.Join(" / ", matches.Take(3).Select(token => Around(token.Start, token.End)));
    }
}

