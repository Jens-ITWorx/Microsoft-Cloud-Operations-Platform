import type { LucideIcon } from "lucide-react";
import {
  BarChart3,
  Cloud,
  LayoutDashboard,
  MessagesSquare,
  MonitorSmartphone,
  ShieldCheck,
  UsersRound,
  Workflow,
} from "lucide-react";

export interface NavigationItem {
  label: string;
  href: string;
  aliases?: string[];
  roles?: string[];
}
export interface NavigationGroup extends NavigationItem {
  icon: LucideIcon;
  items: NavigationItem[];
}

const allRoles = ["Helpdesk Operator", "Cloud Administrator", "Security Administrator", "Auditor", "Platform Administrator"];
const privilegedReadRoles = ["Cloud Administrator", "Security Administrator", "Auditor", "Platform Administrator"];
const operationsRoles = ["Helpdesk Operator", "Cloud Administrator", "Security Administrator", "Auditor", "Platform Administrator"];

export const primaryNavigation: NavigationGroup[] = [
  { label: "Command Center", href: "/", icon: LayoutDashboard, roles: allRoles, items: [] },
  {
    label: "People & Access",
    href: "/people/users",
    icon: UsersRound,
    roles: allRoles,
    items: [
      { label: "Gebruikers", href: "/people/users", aliases: ["/search"] },
      { label: "Groepen", href: "/people/groups" },
      { label: "Licenties", href: "/licensing" },
    ],
  },
  {
    label: "Collaboration & Messaging",
    href: "/collaboration",
    icon: MessagesSquare,
    roles: allRoles,
    items: [
      { label: "Samenwerking", href: "/collaboration" },
      { label: "Mailboxen", href: "/mailboxes" },
    ],
  },
  { label: "Devices", href: "/devices", icon: MonitorSmartphone, roles: allRoles, items: [] },
  {
    label: "Azure",
    href: "/azure",
    icon: Cloud,
    roles: privilegedReadRoles,
    items: [
      { label: "Resources", href: "/azure" },
      { label: "Governance & FinOps", href: "/azure/governance" },
    ],
  },
  {
    label: "Security & Governance",
    href: "/security/governance",
    icon: ShieldCheck,
    roles: allRoles,
    items: [
      { label: "Identity governance", href: "/security/governance", roles: privilegedReadRoles },
      { label: "Findings", href: "/security/findings", roles: allRoles },
      { label: "Security operations", href: "/security/operations", roles: privilegedReadRoles },
    ],
  },
  {
    label: "Automation & Operations",
    href: "/operations/workflows",
    icon: Workflow,
    roles: operationsRoles,
    items: [
      { label: "Workflows", href: "/operations/workflows", aliases: ["/operations/onboarding", "/operations/offboarding"] },
      { label: "Taken & planning", href: "/operations" },
      { label: "Jobs", href: "/operations/jobs", roles: ["Cloud Administrator", "Auditor", "Platform Administrator"] },
      { label: "Configuration & recovery", href: "/configuration/recovery", roles: ["Cloud Administrator", "Auditor", "Platform Administrator"] },
      { label: "Intelligence", href: "/intelligence" },
    ],
  },
  {
    label: "Reports",
    href: "/audit",
    icon: BarChart3,
    roles: allRoles,
    items: [{ label: "Audit & wijzigingen", href: "/audit" }],
  },
];

export const administrationNavigation: NavigationItem[] = [
  { label: "Platformbeheer", href: "/settings", roles: ["Platform Administrator"] },
  { label: "Providers", href: "/settings/providers", roles: ["Platform Administrator"] },
  { label: "Tenants & hybrid", href: "/settings/tenants", roles: ["Platform Administrator"] },
  { label: "Beschermde objecten", href: "/settings/protected-objects", roles: ["Platform Administrator"] },
];

export function canAccessNavigationItem(item: NavigationItem, roles: readonly string[]) {
  return !item.roles?.length || item.roles.some((role) => roles.includes(role));
}

export function navigationForRoles(roles: readonly string[]) {
  return {
    primary: primaryNavigation
      .filter((group) => canAccessNavigationItem(group, roles))
      .map((group) => {
        const items = group.items.filter((item) => canAccessNavigationItem(item, roles));
        const landingPage = items.find((item) => item.href === group.href)?.href ?? items[0]?.href ?? group.href;
        return { ...group, href: landingPage, items };
      }),
    administration: administrationNavigation.filter((item) => canAccessNavigationItem(item, roles)),
  };
}

function itemMatches(pathname: string, item: NavigationItem) {
  if (item.href === "/") return pathname === "/";
  if (item.href === "/settings" || item.href === "/operations") return pathname === item.href;
  return pathname === item.href
    || pathname.startsWith(`${item.href}/`)
    || item.aliases?.some((alias) => pathname === alias || pathname.startsWith(`${alias}/`));
}

export function activeGroup(pathname: string) {
  return primaryNavigation.find((group) => itemMatches(pathname, group) || group.items.some((item) => itemMatches(pathname, item)));
}

export function isItemActive(pathname: string, item: NavigationItem) {
  return itemMatches(pathname, item);
}
