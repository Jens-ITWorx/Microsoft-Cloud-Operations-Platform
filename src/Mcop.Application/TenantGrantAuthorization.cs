using System.Text.Json;
using Mcop.Domain;

namespace Mcop.Application;

public static class TenantGrantAuthorization
{
    public const string TenantResource = "tenant";

    public static TenantGrantScope Parse(TenantAccessGrant grant) =>
        new(
            ParseRequiredScope(grant.DomainScopesJson, "domain"),
            ParseRequiredScope(grant.ActionScopesJson, "action"),
            ParseRequiredScope(grant.ResourceScopesJson, "resource"));

    public static bool Allows(
        SessionData session,
        string domain,
        string action,
        string resource = TenantResource) =>
        AllowsDomain(session, domain)
        && session.GrantScope.ActionScopes.Contains(action)
        && session.GrantScope.ResourceScopes.Contains(resource);

    public static bool AllowsDomain(SessionData session, string domain) =>
        session.GrantScope.DomainScopes.Contains(TenantResource)
        || session.GrantScope.DomainScopes.Contains(domain);

    public static bool AllowsObject(
        SessionData session,
        string objectType,
        string action = "read") =>
        TryGetObjectDomain(objectType, out var domain)
        && Allows(session, domain, action);

    public static bool AllowsProvider(
        SessionData session,
        string providerCode,
        string action = "read") =>
        TryGetProviderDomain(providerCode, out var domain)
        && Allows(session, domain, action);

    public static void Require(
        SessionData session,
        string domain,
        string action,
        string resource = TenantResource)
    {
        if (!session.GrantScope.ActionScopes.Contains(action))
        {
            throw Problem(
                action == "execute"
                    ? "tenancy.executeScopeRequired"
                    : "tenancy.actionScopeRequired",
                "Tenantactie niet toegestaan",
                $"De actieve tenantgrant bevat geen '{action}'-scope.");
        }

        if (!AllowsDomain(session, domain))
        {
            throw Problem(
                "tenancy.domainScopeRequired",
                "Tenantdomein niet toegestaan",
                $"De actieve tenantgrant bevat geen scope voor het domein '{domain}'.");
        }

        if (!session.GrantScope.ResourceScopes.Contains(resource))
        {
            throw Problem(
                "tenancy.resourceScopeRequired",
                "Tenantresource niet toegestaan",
                $"De actieve tenantgrant bevat geen resourcescope voor '{resource}'.");
        }
    }

    public static void RequireObject(
        SessionData session,
        string objectType,
        string action)
    {
        if (!TryGetObjectDomain(objectType, out var domain))
        {
            throw Problem(
                "tenancy.domainScopeRequired",
                "Objectdomein niet toegestaan",
                "Het objecttype heeft geen expliciet allowlisted tenantdomein.");
        }

        Require(session, domain, action);
    }

    public static void RequireProvider(
        SessionData session,
        string providerCode,
        string action)
    {
        if (!TryGetProviderDomain(providerCode, out var domain))
        {
            throw Problem(
                "tenancy.domainScopeRequired",
                "Providerdomein niet toegestaan",
                "De provider heeft geen expliciet allowlisted tenantdomein.");
        }

        Require(session, domain, action);
    }

    public static bool TryGetObjectDomain(string objectType, out string domain)
    {
        var separator = objectType.IndexOf('.');
        var prefix = separator > 0 ? objectType[..separator] : string.Empty;
        domain = prefix switch
        {
            "identity" => "identity",
            "licensing" => "licensing",
            "exchange" => "exchange",
            "azure" => "azure",
            "hybrid" => "hybrid",
            "collaboration" => "collaboration",
            "device" => "device",
            "security" => "security",
            "configuration" => "configuration",
            "intelligence" => "intelligence",
            "service" => "configuration",
            _ => string.Empty
        };
        return domain.Length > 0;
    }

    public static bool TryGetProviderDomain(string providerCode, out string domain)
    {
        domain = providerCode switch
        {
            McopConstants.GraphProviderCode => "identity",
            McopConstants.MockProviderCode => "identity",
            McopConstants.ExchangeProviderCode => "exchange",
            McopConstants.AzureProviderCode => "azure",
            McopConstants.HybridAdProviderCode => "hybrid",
            "platform" => "configuration",
            _ => string.Empty
        };
        return domain.Length > 0;
    }

    private static IReadOnlySet<string> ParseRequiredScope(string json, string scopeType)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw InvalidScope(scopeType);
            }

            var values = new HashSet<string>(StringComparer.Ordinal);
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String
                    || element.GetString() is not { } value
                    || string.IsNullOrWhiteSpace(value)
                    || !string.Equals(value, value.Trim(), StringComparison.Ordinal)
                    || !values.Add(value))
                {
                    throw InvalidScope(scopeType);
                }
            }

            return values.Count > 0 ? values : throw InvalidScope(scopeType);
        }
        catch (JsonException)
        {
            throw InvalidScope(scopeType);
        }
    }

    private static McopProblemException InvalidScope(string scopeType) =>
        Problem(
            "tenancy.grantScopesInvalid",
            "Tenantgrant ongeldig",
            $"De {scopeType}scopes van de actieve tenantgrant zijn ongeldig; toegang is fail-closed geblokkeerd.");

    private static McopProblemException Problem(string code, string title, string detail) =>
        new(403, code, title, detail);
}
