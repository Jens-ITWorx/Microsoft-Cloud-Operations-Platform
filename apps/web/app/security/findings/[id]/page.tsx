import { FindingDetail } from "@/features/governance/finding-detail";

export default async function FindingDetailPage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  return <FindingDetail findingId={id} />;
}
