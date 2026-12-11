import { GenericObjectDetail } from "@/features/search/generic-object-detail";

export default async function GenericSearchObjectPage({ params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  return <GenericObjectDetail id={id} />;
}
