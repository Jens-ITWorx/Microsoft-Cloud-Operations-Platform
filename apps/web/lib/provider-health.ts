type ProviderStatusLike = { status: string };

export type ProviderTone = "success" | "attention" | "danger" | "neutral";

const inactiveProviderStatuses = new Set(["disabled", "notConfigured"]);
const attentionProviderStatuses = new Set([
  "connecting",
  "degraded",
  "unavailable",
  "reauthenticationRequired",
  "incompatible",
]);

export function isActiveProvider(provider: ProviderStatusLike): boolean {
  return !inactiveProviderStatuses.has(provider.status);
}

export function providerNeedsAttention(provider: ProviderStatusLike): boolean {
  return attentionProviderStatuses.has(provider.status);
}

export function providerDisplayName(provider: string, demo = false): string {
  if (provider === "graph") return "Microsoft Graph";
  if (provider === "exchange") return "Exchange Online";
  if (provider === "azure") return "Azure";
  if (provider === "hybridad") return "Hybrid Active Directory";
  if (provider === "mock") return demo ? "Gesimuleerde provider" : "Mockprovider";
  return provider;
}

export function providerStatusLabel(status: string): string {
  return ({
    connected: "Verbonden",
    degraded: "Verminderd",
    reauthenticationRequired: "Opnieuw aanmelden vereist",
    connecting: "Verbinden",
    unavailable: "Niet beschikbaar",
    incompatible: "Niet compatibel",
    disabled: "Uitgeschakeld",
    notConfigured: "Niet gekoppeld",
  } as Record<string, string>)[status] ?? status;
}

export function providerStatusTone(status: string): ProviderTone {
  if (status === "connected") return "success";
  if (["connecting", "degraded", "reauthenticationRequired"].includes(status)) return "attention";
  if (["unavailable", "incompatible"].includes(status)) return "danger";
  return "neutral";
}

export function summarizeProviders<T extends ProviderStatusLike>(providers: T[] | undefined) {
  const items = providers ?? [];
  const active = items.filter(isActiveProvider);
  return {
    active,
    connected: active.filter((provider) => provider.status === "connected"),
    inactive: items.filter((provider) => !isActiveProvider(provider)),
    issues: active.filter(providerNeedsAttention),
    registered: items,
  };
}
