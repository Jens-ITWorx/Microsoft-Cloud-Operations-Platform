"use client";

import { useQuery } from "@tanstack/react-query";
import { apiFetch, type SessionContext } from "@/lib/api/client";

export function useSessionAccess() {
  const session = useQuery({
    queryKey: ["session"],
    queryFn: () => apiFetch<SessionContext>("/api/v1/session"),
    staleTime: 30_000,
  });
  return {
    session,
    isDemo: session.data?.demo === true,
  };
}
