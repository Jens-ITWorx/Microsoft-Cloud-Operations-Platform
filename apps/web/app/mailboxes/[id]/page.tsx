import { Suspense } from "react";
import { MailboxDetailView } from "@/features/mailboxes/mailbox-detail";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default async function MailboxPage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  return <Suspense fallback={<PanelLoading label="Mailbox laden…" />}><MailboxDetailView id={id} /></Suspense>;
}
