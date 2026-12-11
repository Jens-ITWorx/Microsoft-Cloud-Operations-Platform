using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mcop.Domain;

public sealed record IntelligenceSearchPlan(
    string IntentCode,
    string SearchText,
    IReadOnlyList<string> ObjectTypes,
    IReadOnlyList<string> Statuses,
    IReadOnlyList<string> Severities,
    int MaxResults,
    string Fingerprint);

public sealed record IntelligenceSearchPlanResult(
    IntelligenceSearchPlan? Plan,
    string? ErrorCode,
    string? ErrorMessage)
{
    public bool IsValid => Plan is not null;
}

public static partial class IntelligenceQueryPolicy
{
    private static readonly IReadOnlyDictionary<string, string> ObjectTypeTerms =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["user"] = "identity.user",
            ["users"] = "identity.user",
            ["gebruiker"] = "identity.user",
            ["gebruikers"] = "identity.user",
            ["guest"] = "identity.user",
            ["gast"] = "identity.user",
            ["group"] = "identity.group",
            ["groups"] = "identity.group",
            ["groep"] = "identity.group",
            ["groepen"] = "identity.group",
            ["mailbox"] = "exchange.mailbox",
            ["mailboxes"] = "exchange.mailbox",
            ["vm"] = "azure.virtualMachine",
            ["virtual machine"] = "azure.virtualMachine",
            ["resource"] = "azure.resource",
            ["resources"] = "azure.resource",
            ["azure"] = "azure.resource",
            ["device"] = "device.managed",
            ["devices"] = "device.managed",
            ["apparaat"] = "device.managed",
            ["apparaten"] = "device.managed"
        };

    private static readonly IReadOnlySet<string> StopWords =
        new HashSet<string>(
            [
                "zoek", "vind", "toon", "geef", "mij", "alle", "de", "het",
                "een", "met", "voor", "van", "in", "op", "find", "show",
                "list", "all", "the", "a", "with", "for", "of", "named",
                "naam", "status", "severity", "ernst", "finding", "findings",
                "bevinding", "bevindingen", "user", "users", "gebruiker",
                "gebruikers", "guest", "gast", "group", "groups", "groep",
                "groepen", "mailbox", "mailboxes", "vm", "virtual", "machine",
                "resource", "resources", "azure", "device", "devices",
                "apparaat", "apparaten", "disabled", "geblokkeerd", "uitgeschakeld",
                "uitgeschakelde", "active", "actief", "critical", "kritiek", "kritieke",
                "high", "hoog", "medium",
                "low", "laag", "open", "resolved", "opgelost"
            ],
            StringComparer.OrdinalIgnoreCase);

    public static IntelligenceSearchPlanResult Plan(string? input)
    {
        var normalized = Normalize(input);
        if (normalized.Length is < 3 or > 240)
        {
            return Invalid(
                "intelligence.queryLength",
                "Gebruik een vraag van 3 tot en met 240 tekens.");
        }
        if (ContainsForbiddenMaterial(normalized))
        {
            return Invalid(
                "intelligence.sensitiveInputRejected",
                "Voer geen token-, secret-, cookie-, private-key- of authorizationmateriaal in.");
        }

        var lower = normalized.ToLowerInvariant();
        var intent = ContainsAny(lower, "finding", "findings", "bevinding", "bevindingen")
            ? "findings"
            : "objects";
        var objectTypes = ObjectTypeTerms
            .Where(entry => ContainsTerm(lower, entry.Key))
            .Select(entry => entry.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var statuses = new List<string>();
        AddIfAny(
            statuses,
            lower,
            "disabled",
            "disabled",
            "geblokkeerd",
            "uitgeschakeld",
            "uitgeschakelde");
        AddIfAny(statuses, lower, "active", "active", "actief");
        AddIfAny(statuses, lower, "open", "open");
        AddIfAny(statuses, lower, "resolved", "resolved", "opgelost");
        var severities = new List<string>();
        AddIfAny(severities, lower, "critical", "critical", "kritiek", "kritieke");
        AddIfAny(severities, lower, "high", "high", "hoog");
        AddIfAny(severities, lower, "medium", "medium");
        AddIfAny(severities, lower, "low", "low", "laag");

        var searchText = ExtractSearchText(normalized);
        var canonical = string.Join(
            '\n',
            intent,
            searchText,
            string.Join("|", objectTypes),
            string.Join("|", statuses),
            string.Join("|", severities),
            "25");
        return new(
            new IntelligenceSearchPlan(
                intent,
                searchText,
                objectTypes,
                statuses,
                severities,
                25,
                Hash(canonical)),
            null,
            null);
    }

    public static bool ContainsForbiddenMaterial(string value) =>
        SecretLikeInput().IsMatch(value);

    public static string Normalize(string? value) =>
        Whitespace().Replace(value?.Trim() ?? string.Empty, " ");

    private static string ExtractSearchText(string value)
    {
        var email = Email().Match(value);
        if (email.Success)
        {
            return email.Value.ToLowerInvariant();
        }

        var quoted = Quoted().Match(value);
        if (quoted.Success)
        {
            return quoted.Groups["value"].Value.Trim();
        }

        var words = Token().Matches(value)
            .Select(match => match.Value.Trim('\'', '"'))
            .Where(word => word.Length > 1 && !StopWords.Contains(word))
            .Take(8)
            .ToArray();
        return string.Join(' ', words);
    }

    private static bool ContainsTerm(string value, string term) =>
        Regex.IsMatch(
            value,
            $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(term)}(?![\p{{L}}\p{{N}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => ContainsTerm(value, term));

    private static void AddIfAny(
        ICollection<string> target,
        string value,
        string result,
        params string[] terms)
    {
        if (ContainsAny(value, terms))
        {
            target.Add(result);
        }
    }

    private static IntelligenceSearchPlanResult Invalid(string code, string message) =>
        new(null, code, message);

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(
        @"(?i)(access[_-]?token\s*[:=]|refresh[_-]?token\s*[:=]|client[_-]?secret\s*[:=]|authorization\s*:\s*bearer|cookie\s*[:=]|-----BEGIN [A-Z ]*PRIVATE KEY-----)")]
    private static partial Regex SecretLikeInput();

    [GeneratedRegex(
        @"\b[A-Z0-9._%+\-]+@[A-Z0-9.\-]+\.[A-Z]{2,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"[""'](?<value>[^""']{2,120})[""']")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"[\p{L}\p{N}@._+\-]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
