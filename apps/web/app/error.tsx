"use client";

import { Button } from "@/components/ui/button";
import { ErrorRecoveryState } from "@/components/ui/system-states";

export default function ErrorBoundary({ reset }: { error: Error & { digest?: string }; reset: () => void }) {
  return <ErrorRecoveryState action={<Button onClick={reset} type="button" variant="secondary">Opnieuw proberen</Button>} />;
}
