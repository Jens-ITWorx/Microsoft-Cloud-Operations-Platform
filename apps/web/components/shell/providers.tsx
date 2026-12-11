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
  return <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>;
}
