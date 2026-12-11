using Mcop.Application;

namespace Mcop.Infrastructure;

public sealed class ProviderRegistry(IEnumerable<IProviderAdapter> adapters) : IProviderRegistry
{
    private readonly IReadOnlyDictionary<string, IProviderAdapter> registered = adapters.ToDictionary(
        item => item.Definition.Code,
        StringComparer.Ordinal);

    public IReadOnlyList<ProviderDefinition> Definitions => registered.Values
        .Select(item => item.Definition)
        .OrderBy(item => ProviderOrder(item.Code))
        .ToArray();

    public IProviderAdapter GetRequired(string providerCode)
    {
        if (!registered.TryGetValue(providerCode, out var adapter))
        {
            throw new McopProblemException(
                404,
                "provider.unknown",
                "Onbekende provider",
                "Gebruik mock, graph, exchange, azure of hybridad.");
        }

        return adapter;
    }

    private static int ProviderOrder(string code) => code switch
    {
        "mock" => 0,
        "graph" => 1,
        "exchange" => 2,
        "azure" => 3,
        "hybridad" => 4,
        _ => 10
    };
}
