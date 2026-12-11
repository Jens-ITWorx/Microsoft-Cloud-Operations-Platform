import { Suspense } from "react";
import { MailboxList } from "@/features/mailboxes/mailbox-list";
import { PanelLoading } from "@/components/ui/loading-indicators";

export default function MailboxesPage() {
  return <Suspense fallback={<PanelLoading label="Mailboxes laden…" />}><MailboxList /></Suspense>;
}
