import { SearchExperience } from "@/features/search/search-experience";

export default async function SearchPage({ searchParams }: { searchParams: Promise<{ q?: string }> }) {
  const { q } = await searchParams;
  return <SearchExperience key={q ?? ""} initialQuery={q ?? ""} />;
}
