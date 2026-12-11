import type { ManagedObjectSummary } from "@/lib/api/client";

export interface ManagedObjectPresentation {
  domain: string;
  typeLabel: string;
  href: string;
}

const directDetailRoutes: Record<string, (id: string) => string> = {
  "identity.user": (id) => `/people/users/${id}`,
  "identity.group": (id) => `/people/groups/${id}`,
  "exchange.mailbox": (id) => `/mailboxes/${id}`,
  "azure.resource": (id) => `/azure/${id}`,
  "azure.virtualMachine": (id) => `/azure/${id}`,
};

const exactTypeLabels: Record<string, string> = {
  "identity.user": "Gebruiker",
  "identity.group": "Groep",
  "identity.guest": "Gastgebruiker",
  "identity.directoryRole": "Directoryrol",
  "identity.roleAssignment": "Roltoewijzing",
  "identity.roleEligibility": "PIM-eligibility",
  "identity.authenticationRegistration": "Authenticatiemethode",
  "identity.conditionalAccessPolicy": "Conditional Access-policy",
  "identity.accessReview": "Access review",
  "identity.application": "Applicatie",
  "identity.servicePrincipal": "Service principal",
  "exchange.mailbox": "Mailbox",
  "exchange.acceptedDomain": "Accepted domain",
  "exchange.transportRule": "Transportregel",
  "exchange.inboundConnector": "Inbound connector",
  "exchange.outboundConnector": "Outbound connector",
  "azure.subscription": "Azure-subscription",
  "azure.resourceGroup": "Resourcegroep",
  "azure.resource": "Azure-resource",
  "azure.virtualMachine": "Virtuele machine",
  "device.managed": "Beheerd toestel",
  "device.directory": "Directorytoestel",
  "device.autopilotIdentity": "Autopilot-toestel",
  "collaboration.team": "Team",
  "collaboration.channel": "Kanaal",
  "collaboration.sharePointSite": "SharePoint-site",
  "collaboration.oneDriveAccount": "OneDrive-account",
  "security.defenderIncident": "Defender-incident",
  "security.defenderAlert": "Defender-alert",
  "security.sentinelIncident": "Sentinel-incident",
  "security.purviewCase": "Purview-case",
  "service.m365Health": "Microsoft 365-servicestatus",
  "service.azureHealth": "Azure-servicestatus",
  "hybrid.user": "Hybride gebruiker",
  "hybrid.group": "Hybride groep",
  "hybrid.computer": "Hybride computer",
};

const domainLabels: Array<[prefix: string, label: string]> = [
  ["identity.", "Identity & Access"],
  ["exchange.", "Exchange"],
  ["azure.", "Azure"],
  ["device.", "Devices"],
  ["collaboration.", "Collaboration"],
  ["security.", "Security"],
  ["configuration.", "Configuration"],
  ["service.", "Service health"],
  ["hybrid.", "Hybrid"],
];

function humanizeType(objectType: string) {
  const leaf = objectType.split(".").at(-1) ?? objectType;
  return leaf
    .replace(/([a-z0-9])([A-Z])/g, "$1 $2")
    .replaceAll("_", " ")
    .replace(/^./, (value) => value.toLocaleUpperCase("nl-BE"));
}

export function managedObjectPresentation(
  item: Pick<ManagedObjectSummary, "id" | "objectType">,
): ManagedObjectPresentation {
  const domain = domainLabels.find(([prefix]) => item.objectType.startsWith(prefix))?.[1]
    ?? "Overig";
  return {
    domain,
    typeLabel: exactTypeLabels[item.objectType] ?? humanizeType(item.objectType),
    href: directDetailRoutes[item.objectType]?.(item.id) ?? `/search/${item.id}`,
  };
}
