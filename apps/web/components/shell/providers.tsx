"use client";

import { MutationCache, QueryCache, QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { usePathname, useRouter } from "next/navigation";
import { useEffect, useState } from "react";
import { ApiError, isTransportProblem } from "@/lib/api/client";

/** Routes die zonder platformsessie bereikbaar zijn; daar mag 401 geen redirect uitlokken. */
const PUBLIC_ROUTE_PREFIXES = ["/login", "/setup", "/offline", "/maintenance", "/forbidden"];

function isUnauthorized(error: unknown): boolean {
  return error instanceof ApiError && error.problem.status === 401;
}

/**
 * Alleen transportfouten en serverfouten zijn tijdelijk. Een 401, 403, 404 of
 * 409 is een definitief antwoord en werd voorheen nodeloos herhaald.
 */
function shouldRetry(failureCount: number, error: unknown): boolean {
  if (failureCount >= 2 || !(error instanceof ApiError)) return false;
  return isTransportProblem(error.problem) || error.problem.status >= 500;
}

/**
 * De cachehandlers van de QueryClient draaien buiten de React-renderfase en
 * mogen daarom geen render-state of ref lezen. Deze module-scope hook wordt
 * vanuit een effect gezet en blijft daarmee altijd op de actuele route staan.
 */
let unauthorizedHandler: () => void = () => {};

// Only completed runs can change inventory and evidence. Do not start a
// second polling loop or refresh access/session state on a status event.
const trackedRuns = new Set([
  "action-run", "identity-action-run", "device-action-run", "license-action-run",
  "mailbox-action-run", "azure-action-run", "workflow-run", "bulk-license-run",
  "health-scan", "sync-run", "hybrid-run",
]);
const finished = new Set([
  "succeeded", "partiallySucceeded", "cancelled", "failed", "needsManualIntervention", "pendingExternal",
]);
const affectedViews = new Set([
  "operations", "operations-platform", "audit", "audit-console", "audit-integrity",
  "change-console", "object", "identity-object", "identity-list", "findings",
  "azure-resource", "azure-resources", "mailbox", "mailboxes", "licenses", "search",
  "devices", "providers", "workflows", "user-licenses",
]);

function followCompletedRuns(client: QueryClient) {
  return client.getQueryCache().subscribe(event => {
    if (event.type !== "updated" || event.action.type !== "success") return;
    if (!trackedRuns.has(String(event.query.queryKey[0]))) return;
    const run = event.query.state.data as { status?: string } | undefined;
    if (!run?.status || !finished.has(run.status)) return;
    void client.invalidateQueries({
      predicate: query => affectedViews.has(String(query.queryKey[0])),
    }, { cancelRefetch: false });
  });
}

export function Providers({ children }: { children: React.ReactNode }) {
  const router = useRouter();
  const pathname = usePathname();

  useEffect(() => {
    unauthorizedHandler = () => {
      if (PUBLIC_ROUTE_PREFIXES.some((prefix) => pathname.startsWith(prefix))) return;
      router.replace("/login");
    };
    return () => {
      unauthorizedHandler = () => {};
    };
  }, [pathname, router]);

  const [queryClient] = useState(
    () =>
      new QueryClient({
        queryCache: new QueryCache({
          onError: (error) => {
            if (isUnauthorized(error)) unauthorizedHandler();
          },
        }),
        mutationCache: new MutationCache({
          onError: (error) => {
            if (isUnauthorized(error)) unauthorizedHandler();
          },
        }),
        defaultOptions: {
          queries: { staleTime: 15_000, retry: shouldRetry, refetchOnWindowFocus: false },
          mutations: { retry: false },
        },
      }),
  );
  useEffect(() => followCompletedRuns(queryClient), [queryClient]);
  return <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>;
}
